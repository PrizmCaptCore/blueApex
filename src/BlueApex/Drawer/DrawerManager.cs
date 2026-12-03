using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using System.Net.Http;
using BlueApex.Desktop;
using BlueApex.Games;
using BlueApex.Zones;

namespace BlueApex.Drawer;

/// <summary>
/// The home-screen / drawer model. The desktop shows only pinned icons; every
/// other file on the desktop gets the Hidden attribute, which makes explorer leave
/// it off the desktop without any icon being moved. The drawer lists everything,
/// hidden or not, with zones as categories.
///
/// Safety: hiding is a file attribute, so it survives anything and is undone the
/// same way. The ids this app hid are saved, every clean exit unhides them, and
/// the tray offers to unhide them at any time.
/// </summary>
internal sealed class DrawerManager : IDisposable
{
    private const string RecycleBinId = "::{645FF040-5081-101B-9F08-00AA002F954E}";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1000);

    private DesktopIconView _icons; // replaced when explorer restarts (see ShellItems)
    private readonly DispatcherTimer _poll;
    private readonly LayoutFile _file;
    private readonly HashSet<string> _cannotHide = new(); // files whose attributes we may not change
    private Dictionary<string, DesktopIcon> _current = new();

    /// <summary>Raised after anything the drawer shows has changed.</summary>
    public event Action? Changed;

    /// <summary>Something worth a tray balloon: (title, message).</summary>
    public event Action<string, string>? Notice;

    /// <summary>The drawer wants a widget put on the home screen: (widget type, its settings). The widget host listens.</summary>
    public event Action<string, string>? WidgetRequested;

    public void RequestWidget(string type, string settings) => WidgetRequested?.Invoke(type, settings);

    public DrawerManager()
    {
        _icons = DesktopIconView.Connect();
        BackupStore.Save(_icons.GetIcons()); // the desktop as found

        _file = LayoutStore.Load();
        if (_file.Version < 4)
        {
            // Since 0.4.2 the Recycle Bin lives in the drawer like everything else (it used to be pinned).
            // Pinning its tile brings it back to the desktop.
            _file.Version = 4;
            _file.Pinned.Remove(RecycleBinId);
        }

        IconLoader.CustomImage = CustomImageOf;
        Refresh();
        EnsureDefaultZone();
        Reconcile();
        Save();
        _ = RescanGamesAsync();

        _poll = new DispatcherTimer(DispatcherPriority.Background) { Interval = PollInterval };
        _poll.Tick += (_, _) => Poll();
        _poll.Start();
    }

    public IReadOnlyList<Zone> Zones => _file.Zones;
    public IReadOnlyCollection<DesktopIcon> Icons => _current.Values;
    public string Hotkey => _file.Hotkey;

    /// <summary>Public-desktop files we could not hide for lack of rights. Empty once access is granted.</summary>
    public IReadOnlyCollection<string> CannotHide => _cannotHide;

    /// <summary>A zone's tiles: its member desktop icons, or for a portal the folder's live contents.</summary>
    public IEnumerable<DesktopIcon> IconsOf(Zone zone) => zone.IsPortal
        ? DesktopCatalog.EnumerateFolder(zone.PortalPath!)
        : MembersOf(zone);

    /// <summary>Whether an id is a desktop item this app manages (as opposed to a file shown through a portal).</summary>
    public bool IsDesktopItem(string id) => _current.ContainsKey(id);

    // Members are desktop items, or games ("game:" ids) dragged in from the games card;
    // those resolve against the game list and need no file on the desktop.
    private IEnumerable<DesktopIcon> MembersOf(Zone zone) =>
        zone.Members.Select(id => _current.GetValueOrDefault(id) ?? _gamesById.GetValueOrDefault(id)).OfType<DesktopIcon>();

    /// <summary>Whether an id can be put in a zone: a desktop item or a game.</summary>
    public bool CanBeMember(string id) => _current.ContainsKey(id) || GameCatalog.IsGameId(id);

    /// <summary>
    /// Puts a shortcut to the game on the desktop (visible, pinned) and lets it take the
    /// game's place in its zone, so the zone shows the shortcut from now on.
    /// </summary>
    public DesktopIcon PinGame(string gameId)
    {
        var game = GameCatalog.Find(gameId) ?? throw new InvalidOperationException("unknown game " + gameId);
        var (url, iconFile) = GameCatalog.ShortcutTarget(game);
        var path = ShortcutWriter.CreateUrlShortcut(game.Name, url, iconFile, DesktopCatalog.UserDesktop);
        var appId = gameId;
        Refresh(); // the poll must not see the new file as "new" and hide it
        var zone = ZoneOf(appId);
        foreach (var z in _file.Zones) z.Members.Remove(appId);
        (zone ?? DefaultZone).Members.Add(path);
        if (!_file.Pinned.Contains(path)) _file.Pinned.Add(path);
        Save();
        Changed?.Invoke();
        Log.Write($"game shortcut {path} pinned");
        return _current[path];
    }

    /// <summary>Pinned, or a shell item (which cannot be hidden), or a file we lack the rights to hide.</summary>
    public bool IsOnDesktop(string id) =>
        _file.Pinned.Contains(id) || _cannotHide.Contains(id);

    public bool IsPinned(string id) => _file.Pinned.Contains(id);
    public bool CanToggle(string id) => _current.ContainsKey(id);

    public Zone? ZoneOf(string id) => _file.Zones.FirstOrDefault(z => z.Members.Contains(id));

    // --- pin / hide ---

    /// <summary>Shows the icon on the desktop; explorer puts it back where it used to be.</summary>
    public void Pin(string id)
    {
        if (IsPinned(id) || !_current.ContainsKey(id)) return;
        _file.Pinned.Add(id);
        Unhide(id);
        Save();
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>Takes the icon off the desktop; it stays reachable in the drawer.</summary>
    public void Unpin(string id)
    {
        if (!_file.Pinned.Remove(id)) return;
        Hide(id);
        Save();
        Refresh();
        Changed?.Invoke();
    }

    private void Hide(string id)
    {
        if (!_current.TryGetValue(id, out var icon) || icon.Hidden) return;
        if (DesktopCatalog.SetHidden(id, true))
        {
            if (!_file.HiddenByApp.Contains(id)) _file.HiddenByApp.Add(id);
            _cannotHide.Remove(id);
        }
        else
        {
            _cannotHide.Add(id);
        }
    }

    private void Unhide(string id)
    {
        if (!_file.HiddenByApp.Remove(id)) return; // never clear a Hidden attribute the user set themselves
        DesktopCatalog.SetHidden(id, false);
    }

    /// <summary>Hides every unpinned file and shows every pinned one.</summary>
    private void Reconcile()
    {
        var before = _file.HiddenByApp.Count;
        foreach (var icon in _current.Values.ToList())
        {
            if (IsPinned(icon.Id)) Unhide(icon.Id);
            else Hide(icon.Id);
        }
        if (_file.HiddenByApp.Count != before)
            Log.Write($"hidden by app: {_file.HiddenByApp.Count} file(s), cannot hide: {_cannotHide.Count}");
    }

    /// <summary>Clears the Hidden attribute from every file this app hid. Used on exit and from the tray.</summary>
    public void UnhideAll()
    {
        var count = 0;
        foreach (var id in _file.HiddenByApp.ToList())
            if (DesktopCatalog.SetHidden(id, false)) count++;
        _file.HiddenByApp.Clear();
        if (count > 0) Log.Write($"unhid {count} file(s)");
        Save();
    }

    /// <summary>Asks for elevation once to make public-desktop files hideable, then hides what was pending.</summary>
    public bool GrantPublicDesktopAccess()
    {
        if (!DesktopCatalog.GrantPublicDesktopAccess()) return false;
        _cannotHide.Clear();
        Refresh();
        Reconcile();
        Save();
        Changed?.Invoke();
        return true;
    }

    /// <summary>Puts icons back as a backup has them and pins them all, so the drawer leaves them alone.</summary>
    public void Restore(DesktopBackup backup)
    {
        foreach (var icon in backup.Icons)
            if (!_file.Pinned.Contains(icon.Id)) _file.Pinned.Add(icon.Id);
        Refresh();
        Reconcile();
        _icons.MoveIcons(backup.Icons.ToDictionary(i => i.Id, i => new NativeMethods.POINT { X = i.X, Y = i.Y }));
        Log.Write($"restored {backup.Icons.Count} icon(s) from backup {backup.Time:yyyy-MM-dd HH:mm:ss}");
        Refresh();
        Save();
        Changed?.Invoke();
    }

    public string BackupNow() => BackupStore.Save(_icons.GetIcons());

    /// <summary>Name order: A→Z first, then 가나다 (layout.json AppSort = "hangul" flips it).</summary>
    public bool LatinFirst => _file.AppSort != "hangul";

    /// <summary>Sets how a zone's card is laid out: "manual", "name", "date" or "type".</summary>
    public void SetSortMode(Zone zone, string mode)
    {
        zone.SortMode = mode;
        Save();
        Changed?.Invoke();
    }

    /// <summary>Reorders a zone's members by name, once (drag order is kept otherwise).</summary>
    public void SortZone(Zone zone)
    {
        var icons = MembersOf(zone).ToList();
        var sorted = NameOrder.Sort(icons, LatinFirst).Select(i => i.Id).ToList();
        var missing = zone.Members.Where(id => !sorted.Contains(id)); // members not on the desktop right now keep their place at the end
        zone.Members = sorted.Concat(missing).ToList();
        Save();
        Changed?.Invoke();
    }

    // --- games (Steam / Epic / GOG) ---

    private static readonly TimeSpan GameRescanInterval = TimeSpan.FromMinutes(10);
    private List<DesktopIcon> _games = new();
    private Dictionary<string, DesktopIcon> _gamesById = new();
    private DateTime _gamesScanned = DateTime.MinValue;
    private bool _gamesScanning;

    /// <summary>Every known game, by name; installed ones first when uninstalled games are hidden. Empty until the first scan.</summary>
    public IReadOnlyList<DesktopIcon> Games
    {
        get
        {
            if (!_gamesScanning && DateTime.UtcNow - _gamesScanned > GameRescanInterval)
                _ = RescanGamesAsync();
            return ShowUninstalledGames ? _games : _games.Where(g => GameOf(g.Id)?.Installed == true).ToList();
        }
    }

    /// <summary>The launcher's record for a game id (source, installed or not...), or null.</summary>
    public GameInfo? GameOf(string id) => GameCatalog.Find(id);

    public bool ShowGames
    {
        get => _file.ShowGames;
        set { _file.ShowGames = value; Save(); Changed?.Invoke(); }
    }

    public bool CheckUpdates
    {
        get => _file.CheckUpdates;
        set { _file.CheckUpdates = value; Save(); }
    }

    public string? StartupMovie
    {
        get => _file.StartupMovie;
        set { _file.StartupMovie = value; Save(); }
    }

    // --- pictures the user picked for tiles ---

    private static readonly string CoversDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BlueApex", "covers");

    /// <summary>The user's own picture for an item, or null for the launcher's / shell's.</summary>
    public string? CustomImageOf(string id) => _file.CustomImages.GetValueOrDefault(id);

    /// <summary>
    /// Copies the picture into the app's folder and uses it for the item's tiles from now on;
    /// null puts the default picture back. Throws IOException if the file cannot be copied.
    /// </summary>
    public void SetCustomImage(string id, string? sourcePath)
    {
        if (_file.CustomImages.TryGetValue(id, out var old))
        {
            _file.CustomImages.Remove(id);
            try { File.Delete(old); } catch (IOException) { }
        }
        if (sourcePath != null)
        {
            Directory.CreateDirectory(CoversDir);
            var name = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(id)))[..16]
                       + Path.GetExtension(sourcePath).ToLowerInvariant();
            var target = Path.Combine(CoversDir, name);
            File.Copy(sourcePath, target, overwrite: true);
            _file.CustomImages[id] = target;
        }
        Save();
        IconLoader.Forget(id);
        Changed?.Invoke();
    }

    // --- folded cards (the window applies the fold itself; this only remembers it) ---

    public void SetRolled(Zone zone, bool rolled)
    {
        zone.Rolled = rolled;
        Save();
    }

    public bool GamesFolded
    {
        get => _file.GamesFolded;
        set { _file.GamesFolded = value; Save(); }
    }

    /// <summary>"flat", "source" or "letters".</summary>
    public string GameLayout
    {
        get => _file.GameLayout;
        set { _file.GameLayout = value; Save(); Changed?.Invoke(); }
    }

    public bool ShowUninstalledGames
    {
        get => _file.ShowUninstalledGames;
        set { _file.ShowUninstalledGames = value; Save(); Changed?.Invoke(); }
    }

    public bool SteamLinked => _file.SteamLinked;

    /// <summary>
    /// Shows the Steam sign-in window, then fetches the owned-games list with the session.
    /// Returns the number of games; null if the user closed the window without signing in.
    /// Throws with a user-readable message when Steam refuses (private game details...).
    /// </summary>
    public async Task<int?> LinkSteamAsync()
    {
        var session = await SteamSession.GetAsync(interactive: true);
        if (session == null) return null;
        var count = await SteamLibrary.FetchOwnedAsync(session);
        _steamExpiredSaid = false;
        _file.SteamLinked = true;
        Save();
        _ = RescanGamesAsync();
        return count;
    }

    /// <summary>Forgets the owned list and signs the embedded browser out of everything.</summary>
    public void UnlinkSteam()
    {
        _file.SteamLinked = false;
        SteamLibrary.ForgetOwned();
        Save();
        _ = RescanGamesAsync();
        _ = BrowserSession.ClearAsync();
    }

    /// <summary>
    /// "라이브러리 다시 읽기" / a widget's ⟳: reads the launchers again and checks downloaded pictures
    /// older than a day, without blocking the UI.
    /// </summary>
    public void RescanGames() => _ = RescanGamesAsync(manual: true);

    // Downloaded game pictures are checked against the server once they are this old; sooner when the user asks.
    private static readonly TimeSpan PictureMaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan PictureMaxAgeManual = TimeSpan.FromDays(1);
    private static readonly TimeSpan PictureUnusedFor = TimeSpan.FromDays(60);

    private async Task RescanGamesAsync(bool manual = false)
    {
        if (_gamesScanning) return;
        _gamesScanning = true;
        try
        {
            if (_file.SteamLinked && SteamLibrary.OwnedCacheAge > TimeSpan.FromHours(24))
                await RefreshSteamOwnedAsync();
            var linked = _file.SteamLinked;
            var (games, artChanged) = await Task.Run(() =>
            {
                var before = GameCatalog.All.ToDictionary(kv => kv.Key, kv => GameCatalog.ArtStamp(kv.Value));
                var scanned = GameCatalog.Scan(linked);
                // A game whose pictures come from somewhere new, or from a file the launcher rewrote.
                var art = scanned.Where(g => before.TryGetValue(g.Id, out var old) && old != GameCatalog.ArtStamp(g)).Select(g => g.Id).ToList();
                return (scanned.Select(g => new DesktopIcon(g.Id, g.Name, 0, 0, false)).ToList(), art);
            });
            var changed = !games.Select(g => g.Id).ToHashSet().SetEquals(_games.Select(g => g.Id)); // added or removed, not just a different count
            _games = NameOrder.Sort(games, LatinFirst);
            _gamesById = games.ToDictionary(g => g.Id);
            _gamesScanned = DateTime.UtcNow;
            ForgetPictures(artChanged);
            if (changed || artChanged.Count > 0) Changed?.Invoke();

            // Then, more slowly: downloaded pictures whose URL stayed the same but whose image may not have.
            var urls = GameCatalog.All.Values.SelectMany(g => GameCatalog.ArtUrls(g).Select(url => (g.Id, Url: url))).ToList();
            var refreshed = await Task.Run(() =>
            {
                var fresh = ImageCache.RefreshStale(urls.Select(u => u.Url), manual ? PictureMaxAgeManual : PictureMaxAge);
                ImageCache.Prune(urls.Select(u => u.Url), PictureUnusedFor);
                return fresh;
            });
            var refreshedIds = urls.Where(u => refreshed.Contains(u.Url)).Select(u => u.Id).Distinct().ToList();
            ForgetPictures(refreshedIds);
            if (refreshedIds.Count > 0) Changed?.Invoke();
        }
        finally
        {
            _gamesScanning = false;
        }
    }

    // The drawer and widgets remember each game's picture by id; drop it so the next build loads the new one.
    private static void ForgetPictures(IEnumerable<string> ids)
    {
        foreach (var id in ids) IconLoader.Forget(id);
    }

    private bool _steamExpiredSaid;

    // The saved browser session gives a fresh token silently; when Steam wants a new sign-in, say so once.
    private async Task RefreshSteamOwnedAsync()
    {
        try
        {
            var session = await SteamSession.GetAsync(interactive: false);
            if (session == null)
            {
                // Said once per run: this is retried at every rescan (10 minutes), and it used to notify each time.
                if (!_steamExpiredSaid)
                    Notice?.Invoke("Steam", "Steam 로그인이 풀렸습니다. 게임 위젯이나 서랍의 게임 카드를 우클릭해 \"Steam 다시 로그인\"을 누르면 보유 게임이 갱신됩니다.");
                _steamExpiredSaid = true;
                return;
            }
            _steamExpiredSaid = false;
            await SteamLibrary.FetchOwnedAsync(session);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException
                                   or System.Text.Json.JsonException or Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException
                                   or System.Runtime.InteropServices.COMException)
        {
            Log.Write($"steam owned-games refresh failed: {ex.Message}");
        }
    }

    /// <summary>Rows of a portal folder shown per page in the drawer (1..50).</summary>
    public int PortalRows
    {
        get => Math.Clamp(_file.PortalRows, 1, 50);
        set
        {
            _file.PortalRows = Math.Clamp(value, 1, 50);
            Save();
            Changed?.Invoke();
        }
    }

    /// <summary>Home-screen widgets; the host edits this list and calls <see cref="SaveLayout"/>.</summary>
    public List<Widgets.WidgetSpec> Widgets => _file.Widgets;

    public void SaveLayout() => Save();

    /// <summary>Saved dock position (horizontal centre, top), or null for bottom centre.</summary>
    public (int CenterX, int Y)? DockPosition
    {
        get => _file.DockCenterX is { } x && _file.DockY is { } y ? (x, y) : null;
        set
        {
            _file.DockCenterX = value?.CenterX;
            _file.DockY = value?.Y;
            Save();
        }
    }

    // --- Discord (the user's own application; see Desktop/DiscordVoice.cs) ---

    /// <summary>The saved Discord application, or null when not set up (or saved under another Windows account).</summary>
    public DiscordCredentials? DiscordCredentials
    {
        get
        {
            var secret = Secret.Unprotect(_file.DiscordSecret);
            return string.IsNullOrWhiteSpace(_file.DiscordClientId) || secret == null
                ? null
                : new DiscordCredentials(_file.DiscordClientId, secret, Secret.Unprotect(_file.DiscordRefreshToken));
        }
    }

    public string? DiscordClientId => _file.DiscordClientId;

    /// <summary>Stores a new application (clearing any old authorization); null for both removes it.</summary>
    public void SetDiscordApp(string? clientId, string? secret)
    {
        _file.DiscordClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        _file.DiscordSecret = string.IsNullOrWhiteSpace(secret) ? null : Secret.Protect(secret.Trim());
        _file.DiscordRefreshToken = null;
        Save();
    }

    public void SetDiscordRefreshToken(string? token)
    {
        _file.DiscordRefreshToken = token == null ? null : Secret.Protect(token);
        Save();
    }

    // --- Spotify (the user's own developer app; see Desktop/Spotify.cs) ---

    /// <summary>The saved Spotify Client ID, or null when not set up (the dock then shows no Spotify menu).</summary>
    public string? SpotifyClientId => string.IsNullOrWhiteSpace(_file.SpotifyClientId) ? null : _file.SpotifyClientId;

    /// <summary>The sign-in Spotify issued, or null when not connected (or saved under another Windows account).</summary>
    public string? SpotifyRefreshToken => Secret.Unprotect(_file.SpotifyRefreshToken);

    /// <summary>Stores a new Client ID (forgetting the old sign-in, which belonged to the old app); null removes it.</summary>
    public void SetSpotifyApp(string? clientId)
    {
        _file.SpotifyClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        _file.SpotifyRefreshToken = null;
        _file.SpotifyLinkedAt = null;
        Save();
    }

    /// <param name="token">The refresh token to keep; null forgets the sign-in.</param>
    /// <param name="newSignIn">True when the user just pressed "연결" (starts the 6 months); false for the hourly renewals.</param>
    public void SetSpotifyRefreshToken(string? token, bool newSignIn)
    {
        // The field is set before saving: if writing the file fails, this run still has the new token.
        _file.SpotifyRefreshToken = token == null ? null : Secret.Protect(token);
        if (token == null) _file.SpotifyLinkedAt = null;
        else if (newSignIn) _file.SpotifyLinkedAt = DateTime.UtcNow;
        Save();
    }

    /// <summary>The day Spotify will end the current sign-in (6 months after "연결"), or null when unknown.</summary>
    public DateTime? SpotifyLinkEnds => _file.SpotifyLinkedAt?.AddMonths(6);

    /// <summary>Volume of the built-in player (0 to 1), remembered across restarts.</summary>
    public double PlayerVolume
    {
        get => Math.Clamp(_file.PlayerVolume, 0, 1);
        set
        {
            _file.PlayerVolume = Math.Clamp(value, 0, 1);
            Save();
        }
    }

    // --- dock favourites ---

    /// <summary>Raised when the dock's favourites change (the dock redraws).</summary>
    public event Action? DockChanged;

    public IReadOnlyList<string> Dock => _file.Dock;

    public bool IsInDock(string id) => _file.Dock.Contains(id, StringComparer.OrdinalIgnoreCase);

    public void AddToDock(string id)
    {
        if (IsInDock(id)) return;
        _file.Dock.Add(id);
        Save();
        DockChanged?.Invoke();
    }

    public void RemoveFromDock(string id)
    {
        if (_file.Dock.RemoveAll(d => string.Equals(d, id, StringComparison.OrdinalIgnoreCase)) == 0) return;
        Save();
        DockChanged?.Invoke();
    }

    /// <summary>A drawer item or game by id, when the drawer knows it (for the dock's names and launching).</summary>
    public DesktopIcon? Find(string id) => _current.GetValueOrDefault(id) ?? _gamesById.GetValueOrDefault(id);

    // --- zones ---

    /// <summary>The catch-all zone: where icons go when no rule claims them. Always exists.</summary>
    public Zone DefaultZone => _file.Zones.First(z => z.Id == _file.DefaultZoneId);

    public bool IsDefault(Zone zone) => zone.Id == _file.DefaultZoneId;

    public void SetDefaultZone(Zone zone)
    {
        _file.DefaultZoneId = zone.Id;
        Save();
        Changed?.Invoke();
    }

    // Makes sure a default zone exists and that every icon belongs to some zone.
    private void EnsureDefaultZone()
    {
        if (_file.DefaultZoneId == null || _file.Zones.All(z => z.Id != _file.DefaultZoneId && !z.IsPortal))
        {
            var zone = new Zone { Title = "기본" };
            _file.Zones.Insert(0, zone);
            _file.DefaultZoneId = zone.Id;
        }
        // Icons once dropped on a portal card ended up in its member list, which nothing shows; release them.
        foreach (var portal in _file.Zones.Where(z => z.IsPortal && z.Members.Count > 0))
        {
            Log.Write($"portal '{portal.Title}' held {portal.Members.Count} member(s); returned to the default zone");
            portal.Members.Clear();
        }
        // An icon belongs to one zone, once. Repairs layouts where it got listed twice (see Poll); the first
        // place it appears wins. HashSet.Add answers false for an id it already holds, which filters the repeats.
        var kept = new HashSet<string>();
        var repeats = 0;
        foreach (var zone in _file.Zones)
        {
            var once = zone.Members.Where(kept.Add).ToList();
            repeats += zone.Members.Count - once.Count;
            zone.Members = once;
        }
        if (repeats > 0) Log.Write($"removed {repeats} repeated zone member(s)");

        var owned = _file.Zones.SelectMany(z => z.Members).ToHashSet();
        foreach (var icon in _current.Values.Where(i => !owned.Contains(i.Id)).OrderBy(i => i.Name))
            DefaultZone.Members.Add(icon.Id);
    }

    /// <summary>Zones other than the default and portals: the ones whose rules can claim an icon.</summary>
    private IEnumerable<Zone> RuleZones => _file.Zones.Where(z => !IsDefault(z) && !z.IsPortal);

    public Zone AddZone(string title)
    {
        var zone = new Zone { Title = title };
        _file.Zones.Add(zone);
        Save();
        Changed?.Invoke();
        return zone;
    }

    /// <summary>Adds a portal zone showing the given folder; titled after the folder.</summary>
    public Zone AddPortal(string folder)
    {
        var zone = new Zone { Title = DesktopCatalog.DisplayName(folder), PortalPath = folder };
        _file.Zones.Add(zone);
        Save();
        Changed?.Invoke();
        return zone;
    }

    /// <summary>Points a portal zone at another folder, or (null) turns it back into a normal, empty zone.</summary>
    public void SetPortal(Zone zone, string? folder)
    {
        if (IsDefault(zone)) return;
        zone.PortalPath = folder;
        if (folder != null)
        {
            DefaultZone.Members.AddRange(zone.Members); // a portal holds no members of its own
            zone.Members.Clear();
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>Creates a folder on the desktop and files it straight into the zone (hidden, like any drawer item).</summary>
    public DesktopIcon CreateFolder(Zone zone, string name)
    {
        var path = DesktopCatalog.CreateDesktopFolder(name);
        Refresh(); // so the poll sees it as already known rather than new
        var target = zone.IsPortal ? DefaultZone : zone;
        target.Members.Add(path);
        Hide(path);
        Save();
        Changed?.Invoke();
        Log.Write($"created folder {path} in {target.Title}");
        return _current[path];
    }

    public void RenameZone(Zone zone, string title)
    {
        zone.Title = title;
        Save();
        Changed?.Invoke();
    }

    /// <summary>Removes the category; its icons go to the default zone. The default zone cannot be removed.</summary>
    public void RemoveZone(Zone zone)
    {
        if (IsDefault(zone) || !_file.Zones.Remove(zone)) return;
        DefaultZone.Members.AddRange(zone.Members);
        Save();
        Changed?.Invoke();
    }

    public void SetPatterns(Zone zone, IEnumerable<string> patterns)
    {
        zone.Patterns = patterns.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        Save();
    }

    /// <summary>Puts the icon in a zone (null = the default zone), keeping its pinned state.</summary>
    /// <summary>Takes an app out of whatever zone holds it (apps have no default zone to fall back to).</summary>
    public void RemoveMember(string id)
    {
        var removed = false;
        foreach (var z in _file.Zones) removed |= z.Members.Remove(id);
        if (!removed) return;
        Save();
        Changed?.Invoke();
    }

    public void MoveToZone(string id, Zone? zone)
    {
        // Portals list a folder, not members; moving an icon "into" one would lose it from every card.
        if (zone is { IsPortal: true }) return;
        foreach (var z in _file.Zones) z.Members.Remove(id);
        (zone ?? DefaultZone).Members.Add(id);
        Save();
        Changed?.Invoke();
    }

    /// <summary>One step of "규칙대로 지금 정리": an icon going to another zone, or, when <see cref="IntoFolder"/>, a file moving into a portal's folder.</summary>
    public sealed record RuleMove(DesktopIcon Icon, Zone From, Zone To)
    {
        public bool IntoFolder => To.IsPortal;
    }

    /// <summary>
    /// What "규칙대로 지금 정리" would do, for every zone (not only the default): each desktop icon goes to the
    /// first zone whose rules match it, unless the zone it is in already matches it. A portal zone's rules move
    /// the file itself into that folder. Nothing changes until <see cref="ApplyRules"/>.
    /// </summary>
    public List<RuleMove> PlanRules()
    {
        var withRules = _file.Zones.Where(z => !IsDefault(z) && z.Patterns.Count > 0).ToList();
        var moves = new List<RuleMove>();
        foreach (var zone in _file.Zones.Where(z => !z.IsPortal))
            foreach (var icon in MembersOf(zone).Where(i => !i.IsGame).ToList())
            {
                if (ZoneRules.Target(new[] { zone }, icon) != null) continue; // already where its rules put it
                var target = ZoneRules.Target(withRules, icon);
                if (target == null || target == zone) continue;
                if (target.IsPortal && !CanMoveInto(icon, target.PortalPath!)) continue;
                moves.Add(new RuleMove(icon, zone, target));
            }
        return moves;
    }

    // A real file or folder on the desktop, going somewhere it is not already, and not into itself.
    private static bool CanMoveInto(DesktopIcon icon, string folder)
    {
        if (icon.IsShellItem || !Directory.Exists(folder)) return false;
        var isFolder = Directory.Exists(icon.Id);
        if (!isFolder && !File.Exists(icon.Id)) return false;
        var target = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        if (string.Equals(Path.GetDirectoryName(icon.Id) + "\\", target, StringComparison.OrdinalIgnoreCase)) return false;
        return !(isFolder && target.StartsWith(Path.GetFullPath(icon.Id).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Carries out a plan from <see cref="PlanRules"/>. Zone moves only change the layout. Folder moves go through
    /// the Windows file copier, one batch per folder: undoable with Ctrl+Z in Explorer, and a name already in the
    /// folder gets a number added instead of being overwritten. Every file move is logged.
    /// </summary>
    public (int Zoned, int Moved, int Failed) ApplyRules(IReadOnlyCollection<RuleMove> moves)
    {
        var zoned = 0;
        foreach (var move in moves.Where(m => !m.IntoFolder))
        {
            move.From.Members.Remove(move.Icon.Id);
            move.To.Members.Add(move.Icon.Id);
            zoned++;
        }
        var moved = 0;
        var failed = 0;
        foreach (var batch in moves.Where(m => m.IntoFolder).GroupBy(m => m.To.PortalPath!))
        {
            var items = batch.ToList();
            // The app hid these files; a hidden file would stay hidden in its new folder too.
            var hiddenByUs = items.Where(m => _file.HiddenByApp.Contains(m.Icon.Id)).Select(m => m.Icon.Id).ToHashSet();
            foreach (var id in hiddenByUs) Unhide(id);
            var operation = new SHFILEOPSTRUCT
            {
                wFunc = FO_MOVE,
                pFrom = string.Join('\0', items.Select(m => m.Icon.Id)) + "\0\0", // double-null-terminated list
                pTo = batch.Key + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_RENAMEONCOLLISION | FOF_NOCONFIRMMKDIR,
            };
            var result = SHFileOperation(ref operation);
            foreach (var move in items)
            {
                var gone = !File.Exists(move.Icon.Id) && !Directory.Exists(move.Icon.Id);
                if (gone)
                {
                    move.From.Members.Remove(move.Icon.Id);
                    moved++;
                    Log.Write($"rules: moved {move.Icon.Id} -> {batch.Key}");
                }
                else
                {
                    failed++;
                    // Still on the desktop (cancelled, in use...): back to how it was.
                    if (hiddenByUs.Contains(move.Icon.Id) && DesktopCatalog.SetHidden(move.Icon.Id, true))
                        _file.HiddenByApp.Add(move.Icon.Id);
                }
            }
            if (result != 0 || operation.fAnyOperationsAborted) Log.Write($"rules: move into {batch.Key} ended with {result:X} (aborted: {operation.fAnyOperationsAborted})");
        }
        if (zoned + moved + failed > 0)
        {
            Save();
            Poll(); // moved files leave the desktop list right away
            Changed?.Invoke();
        }
        return (zoned, moved, failed);
    }

    // --- actions ---

    public static void Launch(DesktopIcon icon)
    {
        if (icon.IsGame)
        {
            if (GameCatalog.Find(icon.Id) is { } game) GameCatalog.Launch(game);
            return;
        }
        var file = icon.IsShellItem ? "shell:" + icon.Id : icon.Id;
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    /// <summary>Sends the file or folder to the Recycle Bin (undoable there). Returns false if the shell refused.</summary>
    public bool Delete(DesktopIcon icon)
    {
        if (icon.IsShellItem) return false;
        var operation = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = icon.Id + "\0\0", // double-null-terminated list
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT,
        };
        var result = SHFileOperation(ref operation);
        var ok = result == 0 && !operation.fAnyOperationsAborted;
        Log.Write($"delete {icon.Name}: {(ok ? "sent to recycle bin" : $"failed ({result})")}");
        if (ok) Poll(); // drop it from the drawer right away
        return ok;
    }

    private const uint FO_MOVE = 1, FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x4, FOF_RENAMEONCOLLISION = 0x8, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMMKDIR = 0x200;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT operation);

    public static void OpenLocation(DesktopIcon icon)
    {
        if (icon.IsShellItem) return;
        Process.Start("explorer.exe", $"/select,\"{icon.Id}\"");
    }

    // --- polling ---

    private void Refresh()
    {
        var icons = DesktopCatalog.ScanFiles();
        icons.AddRange(ShellItems());
        _current = icons.ToDictionary(i => i.Id);
    }

    /// <summary>Runs the poll right away.</summary>
    public void PollNow() => Poll();

    private const int RetryHideEvery = 5; // polls (~5 s)
    private int _pollCount;

    // Explorer's view of the desktop, for shell items; on failure reconnect once, and if explorer is
    // not back yet keep the shell items we already know so they are not mistaken for "removed".
    private IEnumerable<DesktopIcon> ShellItems()
    {
        var visible = VisibleShellItems();
        // A hidden shell item is gone from explorer's view, but it still belongs in the drawer:
        // the Recycle Bin always, and anything else this app hid.
        var hidden = _file.HiddenByApp.Where(id => id.StartsWith("::", StringComparison.Ordinal)).Append(RecycleBinId).Distinct()
            .Where(id => visible.All(v => v.Id != id) && DesktopCatalog.IsShellItemHidden(id))
            .Select(id => new DesktopIcon(id, _current.GetValueOrDefault(id)?.Name ?? ShellItemName(id), 0, 0, false, Hidden: true));
        return visible.Concat(hidden).ToList();
    }

    private static string ShellItemName(string id) => id == RecycleBinId ? "휴지통" : DesktopCatalog.DisplayName("shell:" + id);

    private List<DesktopIcon> VisibleShellItems()
    {
        try
        {
            return _icons.GetIcons().Where(i => i.IsShellItem).ToList();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            try
            {
                _icons = DesktopIconView.Connect();
                Log.Write("explorer's desktop view reconnected");
                return _icons.GetIcons().Where(i => i.IsShellItem).ToList();
            }
            catch (Exception again) when (again is COMException or InvalidCastException or InvalidOperationException)
            {
                return _current.Values.Where(i => i.IsShellItem).ToList();
            }
        }
    }

    private void Poll()
    {
        // The game list (and its pictures) also stays current while only a desktop widget shows it.
        if (!_gamesScanning && DateTime.UtcNow - _gamesScanned > GameRescanInterval)
            _ = RescanGamesAsync();
        List<DesktopIcon> icons;
        try
        {
            icons = DesktopCatalog.ScanFiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // the desktop folder itself is unreadable for a moment; try again next tick
        }
        // Shell items (Recycle Bin...) come from explorer's view. Installers often restart explorer,
        // which kills that view; the files above are still sorted meanwhile, and the view is reconnected.
        icons.AddRange(ShellItems());

        // Files that could not be hidden are retried every few seconds: an installer may still have
        // been writing the shortcut, or the public-desktop rights were granted since.
        if (++_pollCount % RetryHideEvery == 0 && _cannotHide.Count > 0)
            _cannotHide.Clear();

        var changed = false;
        var seen = icons.Select(i => i.Id).ToHashSet();
        var previous = _current;
        _current = icons.ToDictionary(i => i.Id);

        foreach (var icon in icons)
        {
            if (!previous.ContainsKey(icon.Id))
            {
                // New on the desktop: file it by rule (else the default zone), then into the drawer unless pinned.
                // "New" only means "not in the scan a second ago". The Recycle Bin can be missing from explorer's
                // view for a moment at startup and then appear: it already has its zone, and adding it again
                // made it show twice. So an icon some zone already holds stays where it is.
                var target = ZoneOf(icon.Id);
                if (target == null)
                {
                    target = ZoneRules.Target(RuleZones, icon) ?? DefaultZone;
                    target.Members.Add(icon.Id);
                    Log.Write($"new {icon.Name} -> {target.Title}");
                }
                else Log.Write($"back on the desktop: {icon.Name} (already in {target.Title})");
                if (!IsPinned(icon.Id))
                {
                    Hide(icon.Id);
                    // If hiding failed (installer still writing it), the retry a few seconds later puts it away.
                    if (!_cannotHide.Contains(icon.Id))
                        Notice?.Invoke("서랍에 넣었습니다", $"{icon.Name} → {target.Title}");
                    else
                        Log.Write($"could not hide {icon.Name} yet; will retry");
                }
                changed = true;
            }
            else if (!IsPinned(icon.Id) && !icon.Hidden && !_cannotHide.Contains(icon.Id))
            {
                Hide(icon.Id); // something unhid it (the user, an installer): back into the drawer
            }
            else if (IsPinned(icon.Id) && icon.Hidden && _file.HiddenByApp.Contains(icon.Id))
            {
                Unhide(icon.Id);
            }
        }

        foreach (var id in previous.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            // Gone from the desktop (deleted, moved away).
            foreach (var z in _file.Zones) z.Members.Remove(id);
            _file.Pinned.Remove(id);
            _file.HiddenByApp.Remove(id);
            _cannotHide.Remove(id);
            if (_file.Dock.Remove(id)) DockChanged?.Invoke();
            changed = true;
        }

        if (changed)
        {
            Save();
            Changed?.Invoke();
        }
    }

    private void Save() => LayoutStore.Save(_file);

    public void Dispose()
    {
        _poll.Stop();
        UnhideAll(); // never leave the desktop empty behind us
    }
}
