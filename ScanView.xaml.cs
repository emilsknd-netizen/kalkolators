using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Kalkolators.Scan;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using static Kalkolators.SolutionCards;

namespace Kalkolators;

/// <summary>
/// Scan mode: the right side of the window is see-through. Whatever is behind it is read
/// with Windows' built-in text recognition a few times per second; math problems get a red
/// box and their answer in red, and the left panel explains the selected one step by step.
/// </summary>
public partial class ScanView : UserControl
{
    private static Brush Red => Theme.B("ScanMark"); // the highlight colour chosen in Settings
    private static readonly Brush HitFill = Frozen(Color.FromArgb(1, 255, 0, 0)); // invisible, but catches clicks
    private static Brush Green => Theme.B("GoodBrush");
    private static Brush Grey => Theme.B("TextDim");

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private readonly OcrEngine? _engine = CreateEngine();

    // The math reader (roots, fractions, powers) loads in the background the first time Scan opens.
    private static Task<LatexOcr?>? _mathLoad;
    private LatexOcr? _math;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool _busy, _paused;
    private ulong _lastHash;
    private List<Detection> _detections = new();
    private string? _selectedKey, _shownKey;
    private double _dpiX = 1, _dpiY = 1;

    public ScanView()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await ScanOnce();
        Loaded += (_, _) => { _lastHash = 0; _timer.Start(); };
        _mathLoad ??= Task.Run(() => { try { return LatexOcr.TryLoad(); } catch { return null; } });
        _mathLoad.ContinueWith(t => Dispatcher.BeginInvoke(() => { _math = t.Result; _lastHash = 0; }));
        Unloaded += (_, _) => _timer.Stop();
        Theme.Changed += OnThemeChanged;
        ShowIntro();
        if (_engine == null)
            SetStatus("Text recognition isn't available — add English in Windows language settings", error: true);
        else
            SetStatus("Looking for math…");
    }

    private static OcrEngine? CreateEngine()
    {
        var langs = OcrEngine.AvailableRecognizerLanguages;
        var english = langs.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
        if (english != null) return OcrEngine.TryCreateFromLanguage(english);
        return OcrEngine.TryCreateFromUserProfileLanguages()
               ?? (langs.Count > 0 ? OcrEngine.TryCreateFromLanguage(langs[0]) : null);
    }

    // ================= scanning =================

    private async Task ScanOnce()
    {
        if (_busy || _paused || _engine == null || !IsVisible) return;
        var win = Window.GetWindow(this);
        if (win == null || win.WindowState == WindowState.Minimized) return;
        if (ScanArea.ActualWidth < 40 || ScanArea.ActualHeight < 40) return;

        _busy = true;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _dpiX = dpi.DpiScaleX;
            _dpiY = dpi.DpiScaleY;
            var origin = ScanArea.PointToScreen(new Point(0, 0)); // device pixels
            int max = (int)OcrEngine.MaxImageDimension;
            int w = Math.Min((int)(ScanArea.ActualWidth * _dpiX), max);
            int h = Math.Min((int)(ScanArea.ActualHeight * _dpiY), max);

            // If Windows can't leave this window out of screen captures, hide the red
            // overlay for a moment so it isn't read back in as part of the problem.
            bool hide = !MainWindow.CaptureExcluded;
            if (hide)
            {
                Overlay.Visibility = Visibility.Hidden;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Task.Delay(40);
            }
            byte[] pixels;
            try
            {
                int x = (int)origin.X, y = (int)origin.Y;
                pixels = await Task.Run(() => ScreenCapture.Capture(x, y, w, h));
            }
            finally
            {
                if (hide) Overlay.Visibility = Visibility.Visible;
            }

            ulong hash = Hash(pixels, w, h);
            if (hash == _lastHash) return; // nothing changed on screen
            _lastHash = hash;

            var debugLog = Environment.GetEnvironmentVariable("KALKOLATORS_SCAN_DEBUG");
            var read = await ScreenReader.ReadAsync(_engine, _math, pixels, w, h, log: !string.IsNullOrEmpty(debugLog));
            if (_paused) return;
            _detections = read.Detections;
            if (!string.IsNullOrEmpty(debugLog))
            {
                WriteDebug(debugLog, read);
                using var cap = System.IO.File.Create(System.IO.Path.ChangeExtension(debugLog, ".capture.png"));
                var capEnc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                capEnc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
                    w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4)));
                capEnc.Save(cap);
            }
            Render();
        }
        catch (Exception ex)
        {
            SetStatus("Scan error: " + ex.Message, error: true);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>KALKOLATORS_SCAN_DEBUG=path: log what was read, and save the stacked line image.</summary>
    private void WriteDebug(string log, ScreenReader.Result read)
    {
        var sb = new System.Text.StringBuilder($"--- {DateTime.Now:T}\n");
        foreach (var note in read.Log) sb.AppendLine(note);
        foreach (var d in _detections) sb.AppendLine($"FOUND: {d.Key}  box {d.Box}");
        System.IO.File.AppendAllText(log, sb.ToString());
        if (read.Layout is not { } layout) return;
        using var fs = System.IO.File.Create(System.IO.Path.ChangeExtension(log, ".png"));
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
            layout.Width, layout.Height, 96, 96, PixelFormats.Bgra32, null, layout.Pixels, layout.Width * 4)));
        enc.Save(fs);
    }

    private static ulong Hash(byte[] px, int w, int h)
    {
        ulong hash = 14695981039346656037UL ^ (ulong)w ^ ((ulong)h << 20);
        for (int i = 0; i < px.Length; i += 7)
            hash = (hash ^ px[i]) * 1099511628211UL;
        return hash;
    }

    // ================= overlay =================

    private void Render()
    {
        Overlay.Children.Clear();
        if (_detections.Count == 0)
        {
            SetStatus("Looking for math… move the window over a problem");
            _selectedKey = null;
            if (_shownKey != null) ShowIntro();
            return;
        }

        if (_selectedKey == null || _detections.All(d => d.Key != _selectedKey))
            _selectedKey = _detections[0].Key;

        foreach (var d in _detections)
        {
            var r = new Rect(d.Box.X / _dpiX, d.Box.Y / _dpiY, d.Box.Width / _dpiX, d.Box.Height / _dpiY);
            r.Inflate(10, 8);
            bool selected = d.Key == _selectedKey;

            var box = new Border
            {
                Width = r.Width, Height = r.Height, BorderBrush = Red, CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(selected ? 4 : 2.5), Opacity = selected ? 1 : 0.75,
                Background = HitFill, Cursor = Cursors.Hand, ToolTip = "Show how to solve this"
            };
            string key = d.Key;
            box.MouseLeftButtonDown += (_, e) => { _selectedKey = key; Render(); e.Handled = true; };
            Canvas.SetLeft(box, r.X);
            Canvas.SetTop(box, r.Y);
            Overlay.Children.Add(box);

            // The answer, in red, to the right of the box (or below it if there's no room).
            double size = Math.Clamp(r.Height * 0.62, 16, 90);
            var answer = MathRenderer.Render(d.Overlay, size, Red);
            answer.IsHitTestVisible = false;
            answer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var sz = answer.DesiredSize;
            double ax = r.Right + 12, ay = r.Y + (r.Height - sz.Height) / 2;
            if (ax + sz.Width > ScanArea.ActualWidth) { ax = r.X; ay = r.Bottom + 4; }
            Canvas.SetLeft(answer, ax);
            Canvas.SetTop(answer, ay);
            Overlay.Children.Add(answer);
        }

        int n = _detections.Count;
        SetStatus(n == 1 ? "1 problem found" : $"{n} problems found — click a red box to see its steps");

        if (_shownKey != _selectedKey)
        {
            var det = _detections.First(d => d.Key == _selectedKey);
            SidePanel.Children.Clear();
            foreach (var card in SolutionCards.Build(det.Solution, compact: true)) SidePanel.Children.Add(card);
            _shownKey = _selectedKey;
        }
    }

    // ================= side panel & status =================

    private void ShowIntro()
    {
        _shownKey = null;
        SidePanel.Children.Clear();
        var sp = new StackPanel();
        sp.Children.Add(Label("SCAN", 13, Accent, FontWeights.Bold, new Thickness(0, 0, 0, 10)));
        sp.Children.Add(Label("Point at a math problem", 22, TextMain, FontWeights.SemiBold, new Thickness(0, 0, 0, 8)));
        sp.Children.Add(Label("Move or resize this window so a problem shows in the clear area on the right — " +
                              "a web page, a PDF, a photo, anything on screen. Problems are spotted automatically " +
                              "and answered in red.", 15, TextSoft, FontWeights.Normal, new Thickness(0, 0, 0, 14)));
        sp.Children.Add(Label("Tips", 15, TextMain, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
        foreach (var tip in new[]
        {
            "Click a red box to see how that problem is solved.",
            "Clear, printed math works best. Handwriting, stacked fractions and exponents are often not recognized.",
            "Clicks in the clear area go through to the window behind, so you can scroll it while scanning.",
            "The window stays on top while you're in Scan mode.",
        })
            sp.Children.Add(Label("•  " + tip, 14, TextDim, FontWeights.Normal, new Thickness(0, 2, 0, 2)));
        SidePanel.Children.Add(Card(sp, compact: true));
    }

    private bool _statusError;

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        _statusError = error;
        StatusDot.Fill = error ? Red : _paused ? Grey : Green;
    }

    /// <summary>Redraws the overlay and the side panel in the new colours.</summary>
    private void OnThemeChanged()
    {
        StatusDot.Fill = _statusError ? Red : _paused ? Grey : Green;
        if (_detections.Count == 0) ShowIntro();
        else { _shownKey = null; Render(); }
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseText.Text = _paused ? "Resume" : "Pause";
        if (_paused) SetStatus("Paused");
        else
        {
            _lastHash = 0; // force a fresh scan
            SetStatus("Looking for math…");
        }
    }
}
