using System;
using System.Globalization;
using System.Threading;
using static Screenbox.Borderless.NativeMethods;

namespace Screenbox.Borderless;

/// <summary>
/// Makes the app window borderless, or restores it, then exits.
/// </summary>
/// <remarks>
/// Windows hides system full screen UWP windows when an app that owns a zero-size window on the same
/// monitor is activated (Windows Terminal, for example). A borderless window is a regular window, so it
/// stays visible. The outer frame belongs to ApplicationFrameHost and cannot be changed from inside the
/// app container, hence this full trust process.
/// </remarks>
internal static class Program
{
    // The original window state is saved on the window because this process exits before it is restored.
    // The app reads the style property to tell whether the window is borderless, so it is set last.
    private const string StyleProperty = "Screenbox.Borderless.Style";
    private const string ShowCommandProperty = "Screenbox.Borderless.ShowCommand";
    private const string LeftProperty = "Screenbox.Borderless.Left";
    private const string TopProperty = "Screenbox.Borderless.Top";
    private const string RightProperty = "Screenbox.Borderless.Right";
    private const string BottomProperty = "Screenbox.Borderless.Bottom";

    private static void Main(string[] args)
    {
        // The launcher puts its own arguments before ours: /InvokerPRAID: App <command> <window handle>
        if (args.Length < 2 ||
            !long.TryParse(args[args.Length - 1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long handle))
        {
            return;
        }

        IntPtr content = new(handle);
        IntPtr frame = GetAncestor(content, GaRoot);
        if (GetWindowClassName(frame) != "ApplicationFrameWindow") return;

        SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);

        bool isBorderless = GetProp(frame, StyleProperty) != IntPtr.Zero;
        switch (args[args.Length - 2])
        {
            case "enter" when !isBorderless:
                Enter(frame, content);
                break;
            case "exit" when isBorderless:
                Exit(frame);
                break;
        }
    }

    private static void Enter(IntPtr frame, IntPtr content)
    {
        MonitorInfo monitor = MonitorInfo.Create();
        WindowPlacement placement = WindowPlacement.Create();
        if (!GetMonitorInfo(MonitorFromWindow(frame, MonitorDefaultToNearest), ref monitor) ||
            !GetWindowPlacement(frame, ref placement))
        {
            return;
        }

        // A maximized frame reserves space above the content, which would leave a gap at the top.
        if (IsZoomed(frame))
        {
            ShowWindow(frame, SwRestore);
            WaitUntil(() => !IsZoomed(frame));
        }

        int style = GetWindowLong(frame, GwlStyle);
        SetWindowLong(frame, GwlStyle, style & ~WsOverlappedWindow);

        // Topmost is required to cover the taskbar.
        Rect bounds = monitor.Monitor;
        SetWindowPos(frame, HwndTopmost, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            SwpNoActivate | SwpFrameChanged);

        // The title bar stays above the content. Push it off the screen once the content is laid out.
        Rect contentRect = default;
        if (WaitUntil(() => GetWindowRect(content, out contentRect) && contentRect.Bottom == bounds.Bottom))
        {
            int titleBarHeight = contentRect.Top - bounds.Top;
            SetWindowPos(frame, HwndTopmost, bounds.Left, bounds.Top - titleBarHeight, bounds.Width,
                bounds.Height + titleBarHeight, SwpNoActivate);
        }

        SetProp(frame, ShowCommandProperty, new IntPtr(placement.ShowCommand));
        SetProp(frame, LeftProperty, new IntPtr(placement.NormalPosition.Left));
        SetProp(frame, TopProperty, new IntPtr(placement.NormalPosition.Top));
        SetProp(frame, RightProperty, new IntPtr(placement.NormalPosition.Right));
        SetProp(frame, BottomProperty, new IntPtr(placement.NormalPosition.Bottom));
        SetProp(frame, StyleProperty, new IntPtr(style));
    }

    private static void Exit(IntPtr frame)
    {
        WindowPlacement placement = WindowPlacement.Create();
        placement.ShowCommand = TakeProp(frame, ShowCommandProperty);
        placement.NormalPosition = new Rect
        {
            Left = TakeProp(frame, LeftProperty),
            Top = TakeProp(frame, TopProperty),
            Right = TakeProp(frame, RightProperty),
            Bottom = TakeProp(frame, BottomProperty),
        };

        SetWindowLong(frame, GwlStyle, (int)GetProp(frame, StyleProperty));
        SetWindowPos(frame, HwndNoTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged);
        SetWindowPlacement(frame, ref placement);
        RemoveProp(frame, StyleProperty);
    }

    private static int TakeProp(IntPtr window, string name) => (int)RemoveProp(window, name);

    private static bool WaitUntil(Func<bool> condition) => SpinWait.SpinUntil(condition, TimeSpan.FromMilliseconds(500));
}
