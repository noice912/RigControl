using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RigControl.Core.Logging;

namespace RigControl.Desktop;

/// <summary>
/// The Mac things the window library does not offer: the menu bar, an orderly end when macOS asks the app to quit
/// (Cmd+Q, the Dock, signing out), the remembered window position, and the "choose a file" window.
/// Everything here talks to AppKit through the Objective-C runtime and must be called on the main thread.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacShell
{
    private const int TerminateNow = 1;

    private delegate void Action3(IntPtr self, IntPtr command, IntPtr sender);
    private delegate nint Answer3(IntPtr self, IntPtr command, IntPtr sender);

    // Kept for the life of the app: the Objective-C side holds plain pointers to them.
    private static Action3? _picked;
    private static Answer3? _shouldTerminate;
    private static IntPtr _target;
    private static IntPtr _webView;
    private static readonly List<MacMenuItem> Tagged = new();

    /// <param name="finish">Closes everything in order and returns the program's exit code.</param>
    public static void Install(DesktopSession session, ILog log, Func<int> finish)
    {
        var app = Send(Class("NSApplication"), "sharedApplication");
        MakeMenus(app, session, log);
        EndInOrder(app, session, log, finish);
        RememberFrame(app);
    }

    // ----- menus -----

    private static void MakeMenus(IntPtr app, DesktopSession session, ILog log)
    {
        if (_target == IntPtr.Zero)
        {
            _picked = (_, _, sender) =>
            {
                // An exception must never travel back into AppKit.
                try
                {
                    var tag = (int)SendNint(sender, "tag");
                    if (tag < 1 || tag > Tagged.Count) return;
                    var item = Tagged[tag - 1];
                    if (item.Route is { } route) session.GoTo(route);
                    else if (item.Link is { } link) session.OpenLink(link);
                }
                catch (Exception ex) { log.Warn("A menu entry failed.", ex); }
            };
            var cls = objc_allocateClassPair(Class("NSObject"), "RigControlMenuTarget", 0);
            class_addMethod(cls, Sel("rigControlPick:"), Marshal.GetFunctionPointerForDelegate(_picked), "v@:@");
            objc_registerClassPair(cls);
            _target = Send(Send(cls, "alloc"), "init");
        }

        Tagged.Clear();
        var bar = NewMenu("");
        foreach (var group in MacMenu.Build())
        {
            var menu = NewMenu(group.Title);
            foreach (var item in group.Items)
            {
                if (item.Title is null)
                {
                    Send(menu, "addItem:", Send(Class("NSMenuItem"), "separatorItem"));
                    continue;
                }
                var entry = Send(menu, "addItemWithTitle:action:keyEquivalent:", Text(item.Title),
                    Sel(item.Selector ?? "rigControlPick:"), Text(item.Key));
                if (item.Key.Length > 0) SendVoid(entry, "setKeyEquivalentModifierMask:", (nuint)(ulong)item.Keys);
                if (item.Selector is not null) continue;
                Tagged.Add(item);
                SendVoid(entry, "setTag:", (nuint)Tagged.Count);
                Send(entry, "setTarget:", _target);
            }
            var holder = Send(Send(Class("NSMenuItem"), "alloc"), "init");
            Send(holder, "setSubmenu:", menu);
            Send(bar, "addItem:", holder);
            if (group.Title == "Window") Send(app, "setWindowsMenu:", menu);
            if (group.Title == "Help") Send(app, "setHelpMenu:", menu);
        }
        Send(app, "setMainMenu:", bar);
    }

    private static IntPtr NewMenu(string title) => Send(Send(Class("NSMenu"), "alloc"), "initWithTitle:", Text(title));

    // ----- quitting -----

    /// <summary>
    /// macOS ends an app that agrees to quit at once and with exit code 0, without returning to Main. That is also how
    /// closing the window ends it. So everything is closed here (which is where the lights are handed back), and the
    /// process ends itself with its own exit code.
    /// </summary>
    private static void EndInOrder(IntPtr app, DesktopSession session, ILog log, Func<int> finish)
    {
        var owner = Send(app, "delegate");
        if (owner == IntPtr.Zero)
        {
            var own = objc_allocateClassPair(Class("NSObject"), "RigControlAppDelegate", 0);
            objc_registerClassPair(own);
            owner = Send(Send(own, "alloc"), "init");
            Send(app, "setDelegate:", owner);
        }
        _shouldTerminate = (_, _, _) =>
        {
            try
            {
                log.Info("macOS asked RigControl to quit.");
                session.WindowClosing();
                Environment.Exit(finish());
            }
            catch (Exception ex) { log.Error("Stopping failed.", ex); }
            return TerminateNow;
        };
        class_replaceMethod(object_getClass(owner), Sel("applicationShouldTerminate:"),
            Marshal.GetFunctionPointerForDelegate(_shouldTerminate), "q@:@");
        // AppKit notes at setDelegate: which of these methods there are, so it is told again.
        Send(app, "setDelegate:", IntPtr.Zero);
        Send(app, "setDelegate:", owner);
    }

    // ----- window -----

    /// <summary>macOS keeps the window's place and size in the app's preferences and puts it back at the next start.</summary>
    private static void RememberFrame(IntPtr app)
    {
        var windows = Send(app, "windows");
        if (SendNint(windows, "count") < 1) return;
        Send(Send(windows, "firstObject"), "setFrameAutosaveName:", Text("RigControlMain"));
    }

    /// <summary>Runs a script in the page the window shows. Throws when there is no web view: then nothing is sent.</summary>
    public static void RunInPage(string script)
    {
        if (_webView == IntPtr.Zero)
        {
            var windows = Send(Send(Class("NSApplication"), "sharedApplication"), "windows");
            for (nint i = 0; i < SendNint(windows, "count") && _webView == IntPtr.Zero; i++)
                _webView = FindWebView(Send(Send(windows, "objectAtIndex:", i), "contentView"));
            if (_webView == IntPtr.Zero) throw new InvalidOperationException("The window has no web view.");
            Send(_webView, "retain");
        }
        Send(_webView, "evaluateJavaScript:completionHandler:", Text(script), IntPtr.Zero);
    }

    private static IntPtr FindWebView(IntPtr view)
    {
        if (view == IntPtr.Zero) return IntPtr.Zero;
        if ((byte)Send(view, "isKindOfClass:", Class("WKWebView")) != 0) return view;
        var inside = Send(view, "subviews");
        for (nint i = 0; i < SendNint(inside, "count"); i++)
            if (FindWebView(Send(inside, "objectAtIndex:", i)) is var found && found != IntPtr.Zero) return found;
        return IntPtr.Zero;
    }

    /// <summary>The system's "choose a file" window. Null when it was closed without a choice.</summary>
    public static string? ChooseFile(string title, FileFilter filter)
    {
        var panel = Send(Class("NSOpenPanel"), "openPanel");
        SendVoid(panel, "setCanChooseFiles:", 1);
        SendVoid(panel, "setCanChooseDirectories:", 0);
        SendVoid(panel, "setAllowsMultipleSelection:", 0);
        // An open panel has no title bar on current macOS; its message line is what the user reads.
        Send(panel, "setMessage:", Text(title));
        if (filter.Extensions.Count > 0)
        {
            var kinds = Send(Class("NSMutableArray"), "array");
            foreach (var ending in filter.Extensions) Send(kinds, "addObject:", Text(ending));
            Send(panel, "setAllowedFileTypes:", kinds);
        }
        const int ok = 1;
        if (SendNint(panel, "runModal") != ok) return null;
        var path = Send(Send(panel, "URL"), "path");
        return path == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(path, "UTF8String"));
    }

    // ----- the Objective-C runtime -----

    private const string Runtime = "/usr/lib/libobjc.A.dylib";

    private static IntPtr Class(string name)
        => objc_getClass(name) is var c && c != IntPtr.Zero ? c : throw new EntryPointNotFoundException("macOS has no " + name + ".");

    private static IntPtr Sel(string name) => sel_registerName(name);
    private static IntPtr Text(string text) => MsgText(Class("NSString"), Sel("stringWithUTF8String:"), text);
    private static IntPtr Send(IntPtr to, string what) => Msg(to, Sel(what));
    private static IntPtr Send(IntPtr to, string what, IntPtr a) => Msg(to, Sel(what), a);
    private static IntPtr Send(IntPtr to, string what, IntPtr a, IntPtr b) => Msg(to, Sel(what), a, b);
    private static IntPtr Send(IntPtr to, string what, IntPtr a, IntPtr b, IntPtr c) => Msg(to, Sel(what), a, b, c);
    private static nint SendNint(IntPtr to, string what) => Msg(to, Sel(what));
    private static void SendVoid(IntPtr to, string what, nuint a) => MsgNumber(to, Sel(what), a);

    [DllImport(Runtime)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Runtime)] private static extern IntPtr object_getClass(IntPtr obj);
    [DllImport(Runtime)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Runtime)] private static extern IntPtr objc_allocateClassPair(IntPtr super, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extra);
    [DllImport(Runtime)] private static extern void objc_registerClassPair(IntPtr cls);
    [DllImport(Runtime)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool class_addMethod(IntPtr cls, IntPtr sel, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);
    [DllImport(Runtime)] private static extern IntPtr class_replaceMethod(IntPtr cls, IntPtr sel, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr to, IntPtr sel);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr to, IntPtr sel, IntPtr a);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr to, IntPtr sel, IntPtr a, IntPtr b, IntPtr c);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr to, IntPtr sel, IntPtr a, IntPtr b);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern void MsgNumber(IntPtr to, IntPtr sel, nuint a);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgText(IntPtr to, IntPtr sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
}
