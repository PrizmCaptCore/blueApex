using System.Windows;

namespace BlueApex.Drawer;

/// <summary>
/// The Steam sign-in as the user meets it: Steam's own login page in an embedded browser window, then the
/// owned-games list is read with that session, and a message says how it went. One place, because it is
/// offered from two menus (the drawer's games card and the games widget on the home screen), both for the
/// first sign-in and for signing in again after Steam ended the session.
/// </summary>
internal static class SteamLogin
{
    // "async void": started from a menu click, nobody waits for it, so every failure ends in a message here.
    public static async void Run(DrawerManager drawer)
    {
        try
        {
            var count = await drawer.LinkSteamAsync();
            if (count != null) // null = the window was closed without signing in: nothing to say
                MessageBox.Show($"Steam 게임 {count}개를 불러왔습니다.", "BlueApex", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException)
        {
            MessageBox.Show("로그인 창을 띄우려면 Microsoft Edge WebView2 런타임이 필요합니다.\nWindows 11에는 들어 있고, 없으면 Microsoft 사이트에서 'WebView2 Runtime'을 설치하면 됩니다.",
                "BlueApex", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or InvalidOperationException
                                   or System.Text.Json.JsonException or System.Runtime.InteropServices.COMException)
        {
            MessageBox.Show("Steam 로그인에 실패했습니다.\n" + ex.Message, "BlueApex", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
