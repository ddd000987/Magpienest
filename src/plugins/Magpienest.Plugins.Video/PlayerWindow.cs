using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Magpienest.Sdk.Library;
using Magpienest.Sdk.Shell;

namespace Magpienest.Plugins.Video;

/// <summary>
/// A frameless window that plays one video (and its playlist); the controls appear while the mouse is over it.
/// Drag the picture to move it, drag an edge to resize; closing the window stops playback.
/// </summary>
internal sealed class PlayerWindow : Window, IPlayerHost
{
    /// <summary>Black edge around the picture where the window can be resized (the video surface covers the rest).</summary>
    internal const double ResizeFrame = 5;

    /// <summary>The first size takes at most this share of the work area.</summary>
    internal const double MaxScreenShare = 0.75;

    internal const double MinVideoWidth = 360;
    internal const double MinVideoHeight = 200;

    private readonly PlayerView _view;
    private readonly FrameworkElement _video;
    private readonly Func<LibraryItem, Task<(int Width, int Height)?>> _sizeOf;
    private WindowState _restoreState = WindowState.Normal;
    private Rect _restoreBounds = Rect.Empty;
    private FullScreen.Rect32 _fullScreenBounds;
    private IntPtr _fullScreenOverlayHwnd;
    private bool _fullScreen;

    /// <param name="session">What to play.</param>
    /// <param name="videoSize">The first video's size in pixels, when known.</param>
    /// <param name="sizeOf">Finds a video's size (for the next videos of the playlist).</param>
    /// <param name="settings">Player settings.</param>
    /// <param name="shell">Shell (icon, notifications).</param>
    public PlayerWindow(PlayerSession session, (int Width, int Height)? videoSize,
                        Func<LibraryItem, Task<(int Width, int Height)?>> sizeOf, VideoSettings settings, IShellService shell)
    {
        Session = session;
        _sizeOf = sizeOf;
        var size = InitialSize(videoSize?.Width ?? 0, videoSize?.Height ?? 0, SystemParameters.WorkArea.Size);
        Width = size.Width;
        Height = size.Height;
        MinWidth = MinVideoWidth + 2 * ResizeFrame;
        MinHeight = MinVideoHeight + 2 * ResizeFrame;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(ResizeFrame),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });
        Background = Brushes.Black;   // video letterbox; same in light and dark themes
        Icon = shell.MainWindow.Icon;
        Title = session.Current.Title;

        // The app theme gives windows a see-through backdrop (Mica). On it, the pure black LibVLC paints beside
        // the picture counts as transparent and the backdrop showed through as grey patches. Keep it opaque.
        SourceInitialized += (_, _) =>
        {
            Opaque.Apply(this);
            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(WndProc);
            }
        };
        Loaded += (_, _) => Opaque.Apply(this);
        Activated += (_, _) => Opaque.Apply(this);   // the theme may switch while the window is open

        _view = new PlayerView(session, settings, shell, this);
        _video = session.Player.CreateView(_view);
        _video.Margin = new Thickness(ResizeFrame);
        Content = new System.Windows.Controls.Grid { Children = { _video } };
        _view.CloseRequested += (_, _) => Close();
        session.CurrentChanged += (_, _) =>
        {
            Title = session.Current.Title;
            _ = FitToAsync(session.Current);
        };
        Closed += (_, _) =>
        {
            if (_fullScreen)
            {
                UnmarkFullScreen();
            }

            _view.Shutdown();
            Session.Dispose();
        };
    }

    /// <summary>What this window plays.</summary>
    public PlayerSession Session { get; }

    /// <inheritdoc />
    public bool IsFullScreen
    {
        get => _fullScreen;
        set
        {
            if (value == _fullScreen)
            {
                return;
            }

            _fullScreen = value;
            if (value)
            {
                _restoreState = WindowState;
                _restoreBounds = WindowState == WindowState.Normal
                    ? new Rect(
                        Left,
                        Top,
                        double.IsNaN(Width) ? ActualWidth : Width,
                        double.IsNaN(Height) ? ActualHeight : Height)
                    : RestoreBounds;

                ResizeMode = ResizeMode.NoResize;
                _video.Margin = new Thickness(0);
                WindowState = WindowState.Normal;

                var hwnd = new WindowInteropHelper(this).Handle;
                if (FullScreen.TryGetMonitorBounds(hwnd, out var monitor))
                {
                    _fullScreenBounds = monitor;
                    FullScreen.SetBounds(hwnd, monitor);
                }

                // Mark both the player window and LibVLCSharp's owned overlay window so the shell drops the taskbar.
                var overlayHwnd = OverlayHandle();
                _fullScreenOverlayHwnd = overlayHwnd;
                FullScreen.MarkFullScreen(hwnd, true);
                FullScreen.MarkFullScreen(overlayHwnd, true);
            }
            else
            {
                UnmarkFullScreen();
                _fullScreenBounds = default;

                ResizeMode = ResizeMode.CanResize;
                _video.Margin = new Thickness(ResizeFrame);
                if (!_restoreBounds.IsEmpty)
                {
                    Left = _restoreBounds.Left;
                    Top = _restoreBounds.Top;
                    Width = _restoreBounds.Width;
                    Height = _restoreBounds.Height;
                }

                WindowState = _restoreState;
            }

            _view.OnHostChanged();
        }
    }

    /// <inheritdoc />
    public void BeginMove()
    {
        if (_fullScreen)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The button was already released.
        }
    }

    /// <summary>
    /// The first window size: the video's own size, made smaller to fit the screen or larger to fit the controls,
    /// keeping its shape (16:9 while the size is unknown), plus the resize edge.
    /// </summary>
    internal static Size InitialSize(int videoWidth, int videoHeight, Size workArea)
    {
        double width = videoWidth > 0 && videoHeight > 0 ? videoWidth : 1280;
        double height = videoWidth > 0 && videoHeight > 0 ? videoHeight : 720;
        var shrink = Math.Min(1, Math.Min(workArea.Width * MaxScreenShare / width, workArea.Height * MaxScreenShare / height));
        width *= shrink;
        height *= shrink;
        var grow = Math.Max(1, Math.Max(MinVideoWidth / width, MinVideoHeight / height));
        width *= grow;
        height *= grow;
        return new Size(Math.Round(width + 2 * ResizeFrame), Math.Round(height + 2 * ResizeFrame));
    }

    /// <summary>The next video of the playlist has another shape: resize around the window's centre.</summary>
    private async Task FitToAsync(LibraryItem item)
    {
        var size = await _sizeOf(item);
        if (size is not { } video || _fullScreen || WindowState != WindowState.Normal || !IsLoaded ||
            Session.Current.Id != item.Id)
        {
            return;
        }

        var target = InitialSize(video.Width, video.Height, SystemParameters.WorkArea.Size);
        var centreX = Left + ActualWidth / 2;
        var centreY = Top + ActualHeight / 2;
        Width = target.Width;
        Height = target.Height;
        Left = centreX - target.Width / 2;
        Top = centreY - target.Height / 2;
    }

    private IntPtr OverlayHandle()
    {
        var overlay = GetWindow(_view);
        return overlay is not null && !ReferenceEquals(overlay, this)
            ? new WindowInteropHelper(overlay).Handle
            : IntPtr.Zero;
    }

    private void UnmarkFullScreen()
    {
        FullScreen.MarkFullScreen(new WindowInteropHelper(this).Handle, false);

        var overlayHwnd = OverlayHandle();
        if (_fullScreenOverlayHwnd != IntPtr.Zero)
        {
            FullScreen.MarkFullScreen(_fullScreenOverlayHwnd, false);
        }

        if (overlayHwnd != IntPtr.Zero && overlayHwnd != _fullScreenOverlayHwnd)
        {
            FullScreen.MarkFullScreen(overlayHwnd, false);
        }

        _fullScreenOverlayHwnd = IntPtr.Zero;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_fullScreen && _fullScreenBounds.Width > 0 && _fullScreenBounds.Height > 0 &&
            FullScreen.AllowFullSize(msg, lParam, _fullScreenBounds))
        {
            handled = true;
        }

        return IntPtr.Zero;
    }

    /// <summary>Turns off the theme's see-through backdrop for one window.</summary>
    private static class Opaque
    {
        private const int DwmwaSystemBackdropType = 38;
        private const int DwmsbtNone = 1;

        public static void Apply(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var none = DwmsbtNone;
            _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref none, sizeof(int));
            var margins = default(Margins);
            _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Margins
        {
            public int Left;
            public int Right;
            public int Top;
            public int Bottom;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    }

    /// <summary>Sizes a window to its monitor in physical pixels and notifies the taskbar of full-screen state.</summary>
    private static class FullScreen
    {
        private const int WmGetMinMaxInfo = 0x0024;
        private const uint MonitorDefaultToNearest = 2;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;

        private static ITaskbarList2? _taskbar;

        public static bool TryGetMonitorBounds(IntPtr hwnd, out Rect32 bounds)
        {
            bounds = default;
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero)
            {
                return false;
            }

            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info))
            {
                return false;
            }

            bounds = info.Monitor;
            return bounds.Width > 0 && bounds.Height > 0;
        }

        public static void SetBounds(IntPtr hwnd, Rect32 bounds)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            _ = SetWindowPos(hwnd, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }

        public static bool AllowFullSize(int msg, IntPtr lParam, Rect32 monitor)
        {
            if (msg != WmGetMinMaxInfo || lParam == IntPtr.Zero)
            {
                return false;
            }

            var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            info.MaxPosition.X = 0;
            info.MaxPosition.Y = 0;
            info.MaxSize.X = Math.Max(info.MaxSize.X, monitor.Width);
            info.MaxSize.Y = Math.Max(info.MaxSize.Y, monitor.Height);
            info.MaxTrackSize.X = Math.Max(info.MaxTrackSize.X, monitor.Width);
            info.MaxTrackSize.Y = Math.Max(info.MaxTrackSize.Y, monitor.Height);
            Marshal.StructureToPtr(info, lParam, false);
            return true;
        }

        public static void MarkFullScreen(IntPtr hwnd, bool fullScreen)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                if (_taskbar is null)
                {
                    var instance = (ITaskbarList2)new TaskbarListComObject();
                    instance.HrInit();
                    _taskbar = instance;
                }

                _taskbar.MarkFullscreenWindow(hwnd, fullScreen);
            }
            catch (COMException)
            {
                // Shell COM calls can fail (e.g. while Explorer restarts); do not crash playback.
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect32
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point32
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public Point32 Reserved;
            public Point32 MaxSize;
            public Point32 MaxPosition;
            public Point32 MinTrackSize;
            public Point32 MaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public Rect32 Monitor;
            public Rect32 Work;
            public uint Flags;
        }

        [ComImport]
        [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
        private class TaskbarListComObject;

        [ComImport]
        [Guid("602D4995-B13A-429b-A66E-1935E44F4317")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITaskbarList2
        {
            void HrInit();
            void AddTab(IntPtr hwnd);
            void DeleteTab(IntPtr hwnd);
            void ActivateTab(IntPtr hwnd);
            void SetActiveAlt(IntPtr hwnd);
            void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);
    }
}
