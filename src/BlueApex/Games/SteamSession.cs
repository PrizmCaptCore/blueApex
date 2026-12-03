using System.Text;
using System.Text.Json;

namespace BlueApex.Games;

/// <summary>
/// Steam sign-in through <see cref="BrowserSession"/>. After the user logs in on Steam's own page, the
/// session cookie ("steamLoginSecure") holds both the SteamID and a short-lived access token, which lets
/// the official Web API list the account's games without a developer key. The token lasts about a day;
/// Steam renews the cookie by itself whenever a signed-in page is visited, for months, until it finally
/// asks to sign in again.
///
/// Until 0.8.3 the token was asked from a store address (pointssummary/ajaxgetasyncconfig). In late
/// November 2026 Steam turned that address into an ordinary web page, so no token came back although the
/// sign-in was fine, and the app kept announcing "login expired". The cookie's own token is the same kind
/// of token and needs no extra request.
/// </summary>
internal static class SteamSession
{
    private const string LoginUrl = "https://steamcommunity.com/login/home/?goto=";
    private const string CommunityUrl = "https://steamcommunity.com";
    private const string RenewUrl = "https://steamcommunity.com/my/"; // any page that needs the sign-in makes Steam renew the cookie

    public sealed record Credentials(long SteamId, string Token);

    // What the cookie says: who, the token, and when the token stops working.
    private sealed record CookieSession(long SteamId, string Token, DateTime Expires)
    {
        public bool Usable => Expires > DateTime.UtcNow.AddMinutes(5); // not about to run out mid-request
    }

    /// <summary>
    /// With <paramref name="interactive"/>, shows the login window and waits (up to ten minutes)
    /// for the user to sign in; otherwise reuses the saved session off-screen.
    /// Null when there is no signed-in session (or the user closed the window).
    /// </summary>
    public static async Task<Credentials?> GetAsync(bool interactive)
    {
        using var browser = await BrowserSession.OpenAsync("Steam 로그인", interactive);
        if (interactive)
        {
            await browser.NavigateAsync(LoginUrl);
            // A cookie left over from an ended sign-in is still there; only a token that still works counts as signed in.
            var signedIn = await browser.WaitUntilAsync(async () => await ReadAsync(browser) is { Usable: true }, TimeSpan.FromMinutes(10));
            if (!signedIn) return null;
        }
        var session = await ReadAsync(browser);
        if (session == null) return null;
        if (!session.Usable)
        {
            // The token ran out (it lasts a day). Visiting a signed-in page makes Steam hand out a new cookie,
            // as long as the sign-in itself is still good; give the redirects a few seconds to finish.
            await browser.NavigateAsync(RenewUrl);
            await browser.WaitUntilAsync(async () => await ReadAsync(browser) is { Usable: true }, TimeSpan.FromSeconds(6));
            session = await ReadAsync(browser);
            if (session is not { Usable: true })
            {
                Log.Write("steam: the sign-in has ended (Steam did not renew the session)");
                return null;
            }
        }
        return new Credentials(session.SteamId, session.Token);
    }

    // steamLoginSecure = "<steamid64>||<token>" (URL-encoded); the token is a JWT whose middle part says when it expires.
    private static async Task<CookieSession?> ReadAsync(BrowserSession browser)
    {
        var cookie = await browser.CookieAsync(CommunityUrl, "steamLoginSecure");
        if (cookie == null) return null;
        var parts = Uri.UnescapeDataString(cookie).Split("||");
        if (parts.Length < 2 || !long.TryParse(parts[0], out var steamId) || parts[1].Length == 0) return null;
        return new CookieSession(steamId, parts[1], ExpiryOf(parts[1]));
    }

    // A JWT is "header.payload.signature", each base64url; the payload is JSON with "exp" in seconds since 1970.
    // If it cannot be read, assume the token is fine and let Steam's answer decide.
    private static DateTime ExpiryOf(string jwt)
    {
        try
        {
            var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : DateTime.MaxValue;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or IndexOutOfRangeException or ArgumentException)
        {
            return DateTime.MaxValue;
        }
    }
}
