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
    private enum Mode { Solver, Standard, Graphing, Scan, Converter, Settings }

    private readonly Dictionary<Mode, UserControl> _views = new();
    private Mode _mode = Mode.Solver;
    private string _converter = "Length"; // converter category shown in Converter mode
    private readonly List<RadioButton> _navItems = new();

    // Each mode remembers its own window size and has its own minimum size.
    private readonly Dictionary<Mode, Size> _sizes = new()
    {
        [Mode.Solver] = new Size(1200, 800),
        [Mode.Standard] = new Size(360, 640),
        [Mode.Graphing] = new Size(1060, 700),
        [Mode.Scan] = new Size(1300, 860),
        [Mode.Settings] = new Size(820, 720),
        [Mode.Converter] = new Size(420, 760),
    };
    private static readonly Dictionary<Mode, Size> MinSizes = new()
    {
        [Mode.Solver] = new Size(900, 620),
        [Mode.Standard] = new Size(300, 500),
        [Mode.Graphing] = new Size(720, 500),
        [Mode.Scan] = new Size(760, 480),
        [Mode.Settings] = new Size(520, 480),
        [Mode.Converter] = new Size(340, 640),
    };

    /// <summary>True when Windows leaves this window out of screen captures (so Scan sees what's behind it).</summary>
    public static bool CaptureExcluded { get; private set; }

    public MainWindow()
    {
        InitializeComponent();

        // Optional start mode, e.g. "Kalkolators.exe --mode scan" (handy for shortcuts).
        var args = Environment.GetCommandLineArgs();
        int i = Array.FindIndex(args, a => a.Equals("--mode", StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && i + 1 < args.Length)
        {
            // A mode ("scan") or a converter ("length", "currency", "weight-and-mass").
            string want = args[i + 1].Replace("-", " ");
            if (Enum.TryParse(want, ignoreCase: true, out Mode start) && start != Mode.Converter) _mode = start;
            else if (Converters.All.FirstOrDefault(c => c.Name.Equals(want, StringComparison.OrdinalIgnoreCase)) is { } cat)
            {
                _mode = Mode.Converter;
                _converter = cat.Name;
            }
        }

        // "--image picture.png" opens a picture in Scan mode.
        int img = Array.FindIndex(args, a => a.Equals("--image", StringComparison.OrdinalIgnoreCase));
        if (img >= 0 && img + 1 < args.Length)
        {
            _mode = Mode.Scan;
            string path = System.IO.Path.GetFullPath(args[img + 1]);
            Loaded += (_, _) => ((ScanView)View(Mode.Scan)).OpenImageFile(path);
        }

        BuildConverterNav();
        _navItems.AddRange(new[] { NavSolver, NavStandard, NavGraphing, NavScan, NavSettings });
        foreach (var item in _navItems) item.IsChecked = (string)item.Tag == NavTag;
        ApplyMode(_mode, resize: true);
        // Capture exclusion needs the window handle, which exists only once the window is shown.
        SourceInitialized += (_, _) => SetCaptureExclusion(_mode == Mode.Scan);
        Theme.Changed += () => SetCaptureExclusion(_mode == Mode.Scan); // the "show in screenshots" setting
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
                Mode.Converter => new ConverterView(),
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

    /// <summary>The nav item tag for the current view: a mode name, or "Converter:Length".</summary>
    private string NavTag => _mode == Mode.Converter ? "Converter:" + _converter : _mode.ToString();

    /// <summary>One menu item per converter, like Windows Calculator.</summary>
    private void BuildConverterNav()
    {
        var icons = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        foreach (var cat in Converters.All)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (cat.Icon != null)
            {
                var path = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(cat.Icon), Width = 16, Height = 16, Stretch = Stretch.None, StrokeThickness = 1.3,
                    StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                    VerticalAlignment = VerticalAlignment.Center
                };
                path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
                row.Children.Add(path);
            }
            else
                row.Children.Add(new TextBlock
                {
                    Text = cat.Glyph, FontFamily = icons, FontSize = 16, Width = 16, VerticalAlignment = VerticalAlignment.Center
                });
            row.Children.Add(new TextBlock { Text = cat.Name, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            var item = new RadioButton { Style = (Style)FindResource("NavItem"), Tag = "Converter:" + cat.Name, Content = row };
            item.Click += NavItem_Click;
            ConverterNav.Children.Add(item);
            _navItems.Add(item);
        }
    }

    private void NavItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            Mode m;
            if (tag.StartsWith("Converter:"))
            {
                m = Mode.Converter;
                _converter = tag["Converter:".Length..];
            }
            else if (!Enum.TryParse(tag, out m)) m = _mode;

            if (m != _mode || m == Mode.Converter)
            {
                if (WindowState == WindowState.Normal) _sizes[_mode] = new Size(Width, Height);
                ApplyMode(m, resize: WindowState == WindowState.Normal && m != _mode);
            }
        }
        CloseNav();
    }

    private void ApplyMode(Mode mode, bool resize)
    {
        _mode = mode;
        ModeTitle.Text = mode == Mode.Converter ? _converter : mode.ToString();
        if (mode == Mode.Converter) ((ConverterView)View(mode)).SetCategory(_converter);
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
        Topmost = scan ? Theme.Settings.ScanPinned : Theme.Settings.Pinned;
        UpdatePin();
        SetCaptureExclusion(scan);

        if (resize)
        {
            var area = SystemParameters.WorkArea;
            Width = Math.Min(_sizes[mode].Width, area.Width);
            Height = Math.Min(_sizes[mode].Height, area.Height);
            if (IsLoaded) KeepOnScreen();
        }
        if (mode is Mode.Standard or Mode.Converter) Focus(); // take keyboard focus back from text boxes
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        // Scan mode has its own setting: it starts pinned, as clicks there go through to the page behind.
        if (_mode == Mode.Scan) Theme.Update(s => s.ScanPinned = !s.ScanPinned);
        else Theme.Update(s => s.Pinned = !s.Pinned);
        Topmost = _mode == Mode.Scan ? Theme.Settings.ScanPinned : Theme.Settings.Pinned;
        UpdatePin();
    }

    /// <summary>Pin button: filled and in the accent colour while the window stays on top.</summary>
    private void UpdatePin()
    {
        bool scan = _mode == Mode.Scan;
        bool on = scan ? Theme.Settings.ScanPinned : Theme.Settings.Pinned;
        if (on)
        {
            PinButton.SetResourceReference(ForegroundProperty, "AccentBrush");
            PinButton.SetResourceReference(BackgroundProperty, "CheckedBg");
        }
        else
        {
            PinButton.ClearValue(ForegroundProperty);
            PinButton.ClearValue(BackgroundProperty);
        }
        PinButton.ToolTip = on ? "On top of other windows — click to unpin"
                          : scan ? "Keep on top (unpinned, clicking the page behind will cover this window)"
                          : "Keep on top of other windows";
    }

    private void SetCaptureExclusion(bool on)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) { CaptureExcluded = false; return; }
        // The Settings switch (or KALKOLATORS_SHOW_IN_CAPTURE=1) keeps the window visible in screenshots and screen
        // sharing while scanning (the overlay is then briefly hidden during each capture).
        bool wanted = on && !Theme.Settings.ShowInCapture
                         && Environment.GetEnvironmentVariable("KALKOLATORS_SHOW_IN_CAPTURE") != "1";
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
        if (NavOpen) return;
        if (_mode == Mode.Standard && View(Mode.Standard) is StandardView s && s.HandleText(e.Text)) e.Handled = true;
        else if (_mode == Mode.Converter && View(Mode.Converter) is ConverterView c && c.HandleText(e.Text)) e.Handled = true;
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
        else if (_mode == Mode.Converter && View(Mode.Converter) is ConverterView c && c.HandleKey(e.Key))
            e.Handled = true;
        else if (_mode == Mode.Scan && e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control
                 && View(Mode.Scan) is ScanView scan)
        {
            scan.PasteFromClipboard(); // Ctrl+V: scan a pasted image
            e.Handled = true;
        }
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
