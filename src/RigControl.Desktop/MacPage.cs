using System.Text.Json;

namespace RigControl.Desktop;

/// <summary>
/// How a message reaches the page on a Mac. The window library runs its script in whatever page the window shows,
/// so another page (a file dropped on the window) could read along until <see cref="DesktopSession.PageQuietLimit"/>
/// has passed. This script asks the page it lands in for its address first, in the same step, and hands the message
/// over only on RigControl's own. A page cannot change what "window.location" says about it, nor see the script.
/// </summary>
internal static class MacPage
{
    public static string Script(string json)
        => $"if(window.location.protocol==='{UiSite.Scheme}:'&&window.location.host==='{UiSite.Host}')" +
           // The library's own function for incoming messages; as a string, with everything unusual escaped.
           $"window.__dispatchMessageCallback({JsonSerializer.Serialize(json)});";
}
