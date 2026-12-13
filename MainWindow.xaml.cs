using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Kalkolators;

/// <summary>
/// App shell: custom title bar, a header with a menu button, a slide-in side pane for
/// picking the mode, and a host area showing the active mode.
/// </summary>
public partial class MainWindow : Window
{
    private enum Mode { Solver, Standard, Graphing, Scan, Settings }

    private readonly Dictionary<Mode, UserControl> _views = new();
    private Mode _mode = Mode.Solver;

    // Each mode remembers its own window size and has its own minimum size.
    private readonly Dictionary<Mode, Size> _sizes = new()
    {
        [Mode.Solver] = new Size(1200, 800),
        [Mode.Standard] = new Size(360, 640),
        [Mode.Graphing] = new Size(1060, 700),
        [Mode.Scan] = new Size(1300, 860),
        [Mode.Settings] = new Size(820, 720),
    };
    private static readonly Dictionary<Mode, Size> MinSizes = new()
    {
        [Mode.Solver] = new Size(900, 620),
        [Mode.Standard] = new Size(300, 500),
        [Mode.Graphing] = new Size(720, 500),
        [Mode.Scan] = new Size(760, 480),
        [Mode.Settings] = new Size(520, 480),
    };

    /// <summary>True when Windows leaves this window out of screen captures (so Scan sees what's behind it).</summary>
    public static bool CaptureExcluded { get; private set; }

    public MainWindow()
    {
        InitializeComponent();

        // Optional start mode, e.g. "Kalkolators.exe --mode scan" (handy for shortcuts).
        var args = Environment.GetCommandLineArgs();
        int i = Array.FindIndex(args, a => a.Equals("--mode", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < args.Length && Enum.TryParse(args[i + 1], ignoreCase: true, out Mode start))
            _mode = start;

        foreach (var item in new[] { NavSolver, NavStandard, NavGraphing, NavScan, NavSettings })
            item.IsChecked = (string)item.Tag == _mode.ToString();
        ApplyMode(_mode, resize: true);
        // Capture exclusion needs the window handle, which exists only once the window is shown.
        SourceInitialized += (_, _) => SetCaptureExclusion(_mode == Mode.Scan);
    }

    private UserControl View(Mode m)
    {
        if (!_views.TryGetValue(m, out var v))
        {
            v = m switch
            {
                Mode.Solver => new SolverView(),
                Mode.Standard => new StandardView(),
                Mode.Graphing => new GraphingView(),
                Mode.Settings => new SettingsView(),
                _ => new ScanView()
            };
            _views[m] = v;
        }
        return v;
    }

    // ---------- title bar ----------

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool max = WindowState == WindowState.Maximized;
        MaxButton.Content = max ? "" : "";
        MaxButton.ToolTip = max ? "Restore" : "Maximize";
        Frame.BorderThickness = new Thickness(max ? 0 : 1);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
    }

    /// <summary>Keeps a maximized borderless window inside the work area (not under the taskbar).</summary>
    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
            mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
            mmi.MaxSize.X = info.Work.Right - info.Work.Left;
            mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
            Marshal.StructureToPtr(mmi, lParam, true);
        }
        return IntPtr.Zero; // let WPF add the min/max track sizes
    }

    // ---------- navigation pane ----------

    private bool NavOpen => NavOverlay.Visibility == Visibility.Visible;

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (NavOpen) CloseNav(); else OpenNav();
    }

    private void NavBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseNav();

    private void OpenNav()
    {
        NavOverlay.Visibility = Visibility.Visible;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        NavShift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(-NavPane.Width, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        NavBackdrop.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
    }

    private void CloseNav() => NavOverlay.Visibility = Visibility.Collapsed;

    private void NavItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse(tag, out Mode m) && m != _mode)
        {
            if (WindowState == WindowState.Normal) _sizes[_mode] = new Size(Width, Height);
            ApplyMode(m, resize: WindowState == WindowState.Normal);
        }
        CloseNav();
    }

    private void ApplyMode(Mode mode, bool resize)
    {
        _mode = mode;
        ModeTitle.Text = mode.ToString();
        ModeHost.Content = View(mode);
        MinWidth = MinSizes[mode].Width;
        MinHeight = MinSizes[mode].Height;

        // Scan mode: drop the background so the scan area is see-through, let the view
        // reach up behind the header, keep the window on top, and hide it from captures.
        bool scan = mode == Mode.Scan;
        if (scan) ContentBackdrop.Background = null;
        else ContentBackdrop.SetResourceReference(Border.BackgroundProperty, "WindowBg");
        Grid.SetRow(ModeHost, scan ? 1 : 2);
        Grid.SetRowSpan(ModeHost, scan ? 2 : 1);
        Topmost = scan;
        SetCaptureExclusion(scan);

        if (resize)
        {
            var area = SystemParameters.WorkArea;
            Width = Math.Min(_sizes[mode].Width, area.Width);
            Height = Math.Min(_sizes[mode].Height, area.Height);
            if (IsLoaded) KeepOnScreen();
        }
        if (mode == Mode.Standard) Focus(); // take keyboard focus back from text boxes
    }

    private void SetCaptureExclusion(bool on)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) { CaptureExcluded = false; return; }
        // KALKOLATORS_SHOW_IN_CAPTURE=1 keeps the window visible in screenshots and screen
        // sharing while scanning (the overlay is then briefly hidden during each capture).
        bool wanted = on && Environment.GetEnvironmentVariable("KALKOLATORS_SHOW_IN_CAPTURE") != "1";
        CaptureExcluded = SetWindowDisplayAffinity(hwnd, wanted ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE) && wanted;
    }

    private void KeepOnScreen()
    {
        var area = SystemParameters.WorkArea;
        if (Left + Width > area.Right) Left = area.Right - Width;
        if (Top + Height > area.Bottom) Top = area.Bottom - Height;
        if (Left < area.Left) Left = area.Left;
        if (Top < area.Top) Top = area.Top;
    }

    // ---------- keyboard ----------

    private void Window_TextInput(object sender, TextCompositionEventArgs e)
    {
        if (!NavOpen && _mode == Mode.Standard && View(Mode.Standard) is StandardView s && s.HandleText(e.Text))
            e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (NavOpen)
        {
            if (e.Key == Key.Escape) { CloseNav(); e.Handled = true; }
            return;
        }
        // Solver and Graphing have text boxes, so keys go to them untouched.
        if (_mode == Mode.Standard && View(Mode.Standard) is StandardView s && s.HandleKey(e.Key))
            e.Handled = true;
    }

    // ---------- Win32 ----------

    private const uint WDA_NONE = 0x0, WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)] private struct PointI { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RectI { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointI Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public RectI Monitor, Work;
        public uint Flags;
    }
}
