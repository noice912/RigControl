namespace RigControl.Desktop;

/// <summary>One line of a menu. No title = a separating line.</summary>
/// <param name="Selector">An action macOS already knows ("copy:"), sent to whatever has the focus.</param>
/// <param name="Route">Instead: the section of RigControl's page to show.</param>
/// <param name="Link">Instead: an https page to open in the browser.</param>
internal sealed record MacMenuItem(string? Title, string Key = "", MacKeys Keys = MacKeys.Command,
    string? Selector = null, string? Route = null, string? Link = null)
{
    public static readonly MacMenuItem Line = new((string?)null);
}

[Flags]
internal enum MacKeys : ulong
{
    Shift = 1 << 17,
    Control = 1 << 18,
    Option = 1 << 19,
    Command = 1 << 20,
}

internal sealed record MacMenuGroup(string Title, IReadOnlyList<MacMenuItem> Items);

/// <summary>What is in the Mac's menu bar. Only the list: <see cref="MacShell"/> makes the real menus from it.</summary>
internal static class MacMenu
{
    public const string HelpAddress = "https://github.com/noice912/RigControl#readme";

    /// <summary>The first group is the app's own menu; "Window" is handed to macOS, which adds the open windows to it.</summary>
    public static IReadOnlyList<MacMenuGroup> Build() => new MacMenuGroup[]
    {
        new("RigControl", new MacMenuItem[]
        {
            new("About RigControl", Selector: "orderFrontStandardAboutPanel:"),
            MacMenuItem.Line,
            new("Settings…", ",", Route: "settings"),
            MacMenuItem.Line,
            new("Hide RigControl", "h", Selector: "hide:"),
            new("Hide Others", "h", MacKeys.Command | MacKeys.Option, "hideOtherApplications:"),
            new("Show All", Selector: "unhideAllApplications:"),
            MacMenuItem.Line,
            new("Quit RigControl", "q", Selector: "terminate:"),
        }),
        // Without these entries Cmd+C and Cmd+V do nothing in the page's text fields.
        new("Edit", new MacMenuItem[]
        {
            new("Undo", "z", Selector: "undo:"),
            new("Redo", "z", MacKeys.Command | MacKeys.Shift, "redo:"),
            MacMenuItem.Line,
            new("Cut", "x", Selector: "cut:"),
            new("Copy", "c", Selector: "copy:"),
            new("Paste", "v", Selector: "paste:"),
            new("Select All", "a", Selector: "selectAll:"),
        }),
        new("View", new MacMenuItem[]
        {
            new("Games", "1", Route: "games"),
            new("Lighting", "2", Route: "lighting"),
            new("3D Printer", "3", Route: "printer"),
            MacMenuItem.Line,
            new("Enter Full Screen", "f", MacKeys.Command | MacKeys.Control, "toggleFullScreen:"),
        }),
        new("Window", new MacMenuItem[]
        {
            new("Minimize", "m", Selector: "performMiniaturize:"),
            new("Zoom", Selector: "performZoom:"),
            MacMenuItem.Line,
            new("Close", "w", Selector: "performClose:"),
        }),
        new("Help", new MacMenuItem[] { new("RigControl Help", "?", Link: HelpAddress) }),
    };
}
