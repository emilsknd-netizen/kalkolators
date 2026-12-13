using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    // Problems that weren't found in the latest scan stay shown for a couple of scans (stops blinking).
    private readonly Dictionary<string, int> _missed = new();
    private Point _lastOrigin;
    private (int X, int Y, int W, int H, byte[] Pixels)? _clean; // the last capture, with our drawings removed
    private string? _selectedKey, _shownKey;
    private double _dpiX = 1, _dpiY = 1;

    // A pasted or dropped image being scanned instead of the screen.
    private BitmapSource? _image;
    private byte[] _imgPixels = Array.Empty<byte>();
    private int _imgW, _imgH;
    private bool _imageReadPending;
    private bool _frozen; // paused: the last screen capture is shown as a picture, so the window can move

    // The last screen capture that was read (what the current boxes belong to).
    private byte[]? _lastPixels;
    private int _lastW, _lastH;
    private const int MaxImageSide = 2600; // bigger pictures are scaled down (faster, and plenty for text)

    public ScanView()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await ScanOnce();
        Loaded += (_, _) => { _lastHash = 0; _timer.Start(); };
        _mathLoad ??= Task.Run(() => { try { return LatexOcr.TryLoad(); } catch { return null; } });
        _mathLoad.ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            _math = t.Result;
            _lastHash = 0;
            if (_image != null && _math != null) _ = ReadImage(); // read again, now with fractions and roots
        }));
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
        if (_busy || _paused || _image != null || _engine == null || !IsVisible) return;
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

            // If Windows can't leave this window out of screen captures, our own red boxes, answers, frame and
            // status bar are in the picture. Rather than hiding them (which flickers), draw where they are and
            // paint those spots over with the page around them.
            int x = (int)origin.X, y = (int)origin.Y;
            var previous = _clean is { } cl && cl.X == x && cl.Y == y && cl.W == w && cl.H == h ? cl.Pixels : null;
            if (!MainWindow.CaptureExcluded && previous == null && Overlay.Children.Count > 0)
            {
                // The window moved (or was resized): the answers drawn are in the wrong place now anyway.
                // Take them away and look again once they're gone, for a clean picture.
                Overlay.Children.Clear();
                _detections = new();
                _missed.Clear();
                _lastHash = 0;
                return;
            }
            byte[]? mask = MainWindow.CaptureExcluded ? null : OwnPixels(w, h);
            int guessed = 0;
            var pixels = await Task.Run(() =>
            {
                var p = ScreenCapture.Capture(x, y, w, h);
                if (mask != null) guessed = ScreenCapture.FillMasked(p, w, h, mask, previous);
                return p;
            });
            // Only an exact picture of the page is kept to fill in from later.
            if (guessed == 0) _clean = (x, y, w, h, pixels);

            ulong hash = Hash(pixels, w, h);
            if (hash == _lastHash) return; // nothing changed on screen
            _lastHash = hash;

            var debugLog = Environment.GetEnvironmentVariable("KALKOLATORS_SCAN_DEBUG");
            var read = await ScreenReader.ReadAsync(_engine, _math, pixels, w, h, log: !string.IsNullOrEmpty(debugLog),
                                                   cutAtEdges: true);
            if (_paused || _image != null) return;
            _detections = Steady(read.Detections, origin);
            (_lastPixels, _lastW, _lastH) = (pixels, w, h);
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
            if (_imageReadPending) { _imageReadPending = false; _ = ReadImage(); }
        }
    }

    /// <summary>Keeps problems that went missing for one or two scans while the window hasn't moved
    /// (a reading that fails now and then shouldn't make its answer blink).</summary>
    private List<Detection> Steady(List<Detection> found, Point origin)
    {
        bool moved = Math.Abs(origin.X - _lastOrigin.X) > 1 || Math.Abs(origin.Y - _lastOrigin.Y) > 1;
        _lastOrigin = origin;
        var result = new List<Detection>(found);
        var keys = new HashSet<string>(found.Select(d => d.Key));
        foreach (var k in keys) _missed.Remove(k);
        if (moved) { _missed.Clear(); return result; }
        foreach (var old in _detections)
        {
            if (keys.Contains(old.Key)) continue;
            if (found.Any(d => d.Box.IntersectsWith(old.Box))) continue; // something else is read there now
            int n = _missed.TryGetValue(old.Key, out var m) ? m + 1 : 1;
            if (n > 2) { _missed.Remove(old.Key); continue; }
            _missed[old.Key] = n;
            result.Add(old);
            keys.Add(old.Key);
        }
        return result;
    }

    /// <summary>Where this view draws over the scan area, as a mask of device pixels:
    /// 1 = red boxes and answers, 2 = the frame and status bar (always there).</summary>
    private byte[]? OwnPixels(int w, int h)
    {
        try
        {
            byte[] Draw(Visual v)
            {
                // A visual brush shows the visual where it sits in its parent: start the view at that offset.
                var off = VisualTreeHelper.GetOffset(v);
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                    dc.DrawRectangle(new VisualBrush(v) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                                                          ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(off.X, off.Y, ScanArea.ActualWidth, ScanArea.ActualHeight) },
                                     null, new Rect(0, 0, ScanArea.ActualWidth, ScanArea.ActualHeight));
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96 * _dpiX, 96 * _dpiY, PixelFormats.Pbgra32);
                rtb.Render(dv);
                var px = new byte[w * h * 4];
                rtb.CopyPixels(px, w * 4, 0);
                return px;
            }
            var all = Draw(ScanArea);
            var answers = Overlay.Children.Count > 0 ? Draw(Overlay) : null;
            var mask = new byte[w * h];
            for (int i = 0; i < mask.Length; i++)
                if (answers != null && answers[i * 4 + 3] > 20) mask[i] = 1;
                else if (all[i * 4 + 3] > 20) mask[i] = 2;
            return mask;
        }
        catch { return null; }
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
            SetStatus(_frozen ? "Paused — picture frozen" : _image != null ? "No math found in this image" : "Looking for math… move the window over a problem");
            _selectedKey = null;
            if (_shownKey != null) ShowIntro();
            return;
        }

        if (_selectedKey == null || _detections.All(d => d.Key != _selectedKey))
            _selectedKey = _detections[0].Key;

        var framed = new HashSet<(int, int, int, int)>();
        foreach (var d in _detections)
        {
            var r = ToView(d.Box);
            r.Inflate(10, 8);
            bool selected = d.Key == _selectedKey;
            // Problems sharing one question (a row with several answer boxes) get one frame.
            var group = _detections.Where(o => o.Box == d.Box).ToList();
            bool firstOfGroup = framed.Add(((int)d.Box.X, (int)d.Box.Y, (int)d.Box.Width, (int)d.Box.Height));
            if (group.Count > 1) selected = group.Any(o => o.Key == _selectedKey);
            if (firstOfGroup)
            {
                var box = new Border
                {
                    Width = r.Width, Height = r.Height, BorderBrush = Red, CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(selected ? 4 : 2.5), Opacity = selected ? 1 : 0.75,
                    Background = HitFill, Cursor = Cursors.Hand,
                    ToolTip = "Click to see how it's solved · right-click to copy"
                };
                string key = d.Key;
                var det = d;
                Copy.Attach(box, () => AnswerText(det), click: false, copyLabel: "Copy answer");
                Copy.AddMenuItem(box, "Copy problem", () => Copy.MathText(det.Solution.Problem));
                box.MouseLeftButtonDown += (_, e) =>
                {
                    // Clicking a shared frame steps through its answers.
                    int at = group.FindIndex(o => o.Key == _selectedKey);
                    _selectedKey = group.Count > 1 && at >= 0 ? group[(at + 1) % group.Count].Key : key;
                    Render(); e.Handled = true;
                };
                Canvas.SetLeft(box, r.X);
                Canvas.SetTop(box, r.Y);
                Overlay.Children.Add(box);
            }

            // The answer, in red, to the right of the box (or below it if there's no room). A column
            // problem gets just the number, under its answer line, where it would be written.
            // A problem with an empty answer box ("18 ÷ 6 = □") gets its answer written in the box.
            Rect? slot = d.AnswerAt is Rect at ? ToView(at) : null;
            double lineH = (r.Height - 16) / 2.45;
            double size = slot is Rect s0 ? Math.Clamp(s0.Height * 0.6, 12, 90)
                        : d.Stacked ? Math.Clamp(lineH * 1.05, 14, 80) : Math.Clamp(r.Height * 0.62, 16, 90);
            var shown = slot != null && d.Overlay is not Kalkolators.Engine.Eq ? d.Overlay
                      : (d.Stacked || slot != null) && d.Solution.Answers.Count > 0 ? d.Solution.Answers[0].Math : d.Overlay;
            var answer = MathRenderer.Render(shown, size, Red);
            answer.IsHitTestVisible = false;
            answer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var sz = answer.DesiredSize;
            if (slot is Rect s1 && sz.Width > s1.Width * 0.85 && sz.Width > 0)
            {
                // Too wide for the box: smaller.
                answer = MathRenderer.Render(shown, size * s1.Width * 0.85 / sz.Width, Red);
                answer.IsHitTestVisible = false;
                answer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                sz = answer.DesiredSize;
            }
            double ax = r.Right + 12, ay = r.Y + (r.Height - sz.Height) / 2;
            if (slot is Rect s2) { ax = s2.X + (s2.Width - sz.Width) / 2; ay = s2.Y + (s2.Height - sz.Height) / 2; }
            else if (d.Stacked) { ax = r.Right - 10 - sz.Width; ay = r.Bottom + 2; }
            else if (ax + sz.Width > ScanArea.ActualWidth) { ax = r.X; ay = r.Bottom + 4; }
            FrameworkElement shownAnswer = answer;
            if (group.Count > 1)
            {
                // One frame, several answers: click an answer to see how that one is worked out.
                string answerKey = d.Key;
                var hit = new Border { Child = answer, Background = HitFill, Cursor = Cursors.Hand, ToolTip = "Click to see how this one is solved" };
                hit.MouseLeftButtonDown += (_, e) => { _selectedKey = answerKey; Render(); e.Handled = true; };
                answer.IsHitTestVisible = true;
                shownAnswer = hit;
            }
            Canvas.SetLeft(shownAnswer, ax);
            Canvas.SetTop(shownAnswer, ay);
            Overlay.Children.Add(shownAnswer);
        }

        int n = _detections.Count;
        if (_frozen) SetStatus(n == 1 ? "Paused — 1 problem, move the window freely" : $"Paused — {n} problems, click a red box to see its steps");
        else SetStatus(n == 1 ? "1 problem found" : $"{n} problems found — click a red box to see its steps");

        if (_shownKey != _selectedKey)
        {
            var det = _detections.First(d => d.Key == _selectedKey);
            SidePanel.Children.Clear();
            foreach (var card in SolutionCards.Build(det.Solution, compact: true)) SidePanel.Children.Add(card);
            _shownKey = _selectedKey;
        }
    }

    /// <summary>The red answer as text, e.g. "42" or "x = 2", for copying.</summary>
    private static string AnswerText(Detection d)
    {
        var s = Copy.MathText(d.Overlay).Trim();
        return s.StartsWith("= ") ? s[2..] : s;
    }

    /// <summary>Maps a detection box (pixels of what was read) to a spot on the overlay.</summary>
    private Rect ToView(Rect box)
    {
        if (_image == null || _imgW == 0 || PastedImage.ActualWidth <= 0)
            return new Rect(box.X / _dpiX, box.Y / _dpiY, box.Width / _dpiX, box.Height / _dpiY);
        double s = PastedImage.ActualWidth / _imgW;
        var o = PastedImage.TranslatePoint(new Point(0, 0), Overlay);
        return new Rect(o.X + box.X * s, o.Y + box.Y * s, box.Width * s, box.Height * s);
    }

    // ================= pasted / dropped images =================

    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".jfif" };

    private void Paste_Click(object sender, RoutedEventArgs e) => PasteFromClipboard();

    private static string? _lastFolder;

    /// <summary>"Open image": pick a picture file to scan.</summary>
    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open an image to scan",
            Filter = "Images|" + string.Join(";", ImageExtensions.Select(x => "*" + x)) + "|All files|*.*",
        };
        if (_lastFolder != null) dlg.InitialDirectory = _lastFolder;
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        _lastFolder = Path.GetDirectoryName(dlg.FileName);
        OpenImageFile(dlg.FileName);
    }

    /// <summary>Ctrl+V: scans the image on the clipboard (a screenshot, a copied picture or a copied image file).</summary>
    public void PasteFromClipboard()
    {
        BitmapSource? img = null;
        try
        {
            if (Clipboard.ContainsData("PNG") && Clipboard.GetData("PNG") is MemoryStream png)
                img = Decode(png);
            else if (Clipboard.ContainsFileDropList())
            {
                var file = Clipboard.GetFileDropList().Cast<string>().FirstOrDefault(IsImageFile);
                if (file != null) img = LoadFile(file);
            }
            else if (Clipboard.ContainsImage())
                img = Clipboard.GetImage();
        }
        catch { img = null; }

        if (img == null)
            SetStatus("The clipboard has no image. Copy a picture or take a screenshot (Win+Shift+S) first.", error: true);
        else
            ShowImage(img);
    }

    /// <summary>Opens an image file for scanning (used by "Kalkolators.exe --image picture.png").</summary>
    public void OpenImageFile(string path)
    {
        try { ShowImage(LoadFile(path)); }
        catch { SetStatus("Couldn't open " + Path.GetFileName(path) + " as an image.", error: true); }
    }

    private void View_DragOver(object sender, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? (e.Data.GetData(DataFormats.FileDrop) as string[])?.Any(IsImageFile) == true
            : e.Data.GetDataPresent(DataFormats.Bitmap);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void View_Drop(object sender, DragEventArgs e)
    {
        BitmapSource? img = null;
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.FirstOrDefault(IsImageFile) is { } file)
                img = LoadFile(file);
            else if (e.Data.GetData(DataFormats.Bitmap) is BitmapSource bmp)
                img = bmp;
        }
        catch { img = null; }
        if (img == null) SetStatus("That file couldn't be opened as an image.", error: true);
        else ShowImage(img);
    }

    private static bool IsImageFile(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private static BitmapSource LoadFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Decode(fs);
    }

    private static BitmapSource Decode(Stream s)
    {
        var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }

    /// <summary>Shows the image in place of the see-through area and reads it.</summary>
    private void ShowImage(BitmapSource src)
    {
        if (_frozen) Unfreeze(resume: true);
        // Big photos are scaled down; small ones are read as they are.
        double max = Math.Max(src.PixelWidth, src.PixelHeight);
        if (max > MaxImageSide) src = new TransformedBitmap(src, new ScaleTransform(MaxImageSide / max, MaxImageSide / max));

        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        conv.CopyPixels(px, stride, 0);
        FlattenOnWhite(px);

        var shown = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        shown.Freeze();
        (_image, _imgPixels, _imgW, _imgH) = (shown, px, w, h);

        PastedImage.Source = shown;
        ImageLayer.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Visible;
        PauseButton.Visibility = Visibility.Collapsed;
        _detections = new();
        Overlay.Children.Clear();
        _ = ReadImage();
    }

    /// <summary>Transparent parts become white (as they'd look on a page), so text in them can be read.</summary>
    private static void FlattenOnWhite(byte[] px)
    {
        bool anyAlpha = false;
        for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { anyAlpha = true; break; }
        for (int i = 0; i < px.Length; i += 4)
        {
            int a = anyAlpha ? px[i + 3] : 255; // all-zero alpha means the alpha is just missing
            if (a < 255)
                for (int k = 0; k < 3; k++) px[i + k] = (byte)((px[i + k] * a + 255 * (255 - a)) / 255);
            px[i + 3] = 255;
        }
    }

    private async Task ReadImage()
    {
        if (_image == null || _engine == null) return;
        if (_busy) { _imageReadPending = true; return; } // a screen scan is still running
        _busy = true;
        var image = _image;
        if (!_frozen) SetStatus(_math == null ? "Reading the image… (the math reader is still loading)" : "Reading the image…");
        try
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded); // let the image lay out first
            var read = await ScreenReader.ReadAsync(_engine, _math, _imgPixels, _imgW, _imgH, maxNewMathReads: 40);
            if (_image != image) return; // closed or replaced meanwhile
            _detections = read.Detections;
            _selectedKey = null;
            _shownKey = null;
            Render();
            if (_detections.Count == 0 && !_frozen) SetStatus("No math found in this image");
        }
        catch (Exception ex)
        {
            SetStatus("Couldn't read the image: " + ex.Message, error: true);
        }
        finally
        {
            _busy = false;
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => CloseImage();

    /// <summary>Back to scanning whatever is behind the window.</summary>
    private void CloseImage()
    {
        _image = null;
        PastedImage.Source = null;
        ImageLayer.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Collapsed;
        PauseButton.Visibility = Visibility.Visible;
        _detections = new();
        Overlay.Children.Clear();
        _lastHash = 0;
        ShowIntro();
        SetStatus(_paused ? "Paused" : "Looking for math…");
    }

    private void ScanArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep the boxes on the image when the window is resized.
        if (_image != null && _detections.Count > 0)
            Dispatcher.BeginInvoke(Render, DispatcherPriority.Loaded);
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
            "Click a highlighted box to see how that problem is solved.",
            "Pause freezes the picture with its answers, so you can move the window and keep them.",
            "To scan a picture instead, click Open image, paste one with Ctrl+V, or drop an image file on the left panel.",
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
        if (_frozen) { Unfreeze(resume: true); return; }
        _paused = !_paused;
        PauseText.Text = _paused ? "Resume" : "Pause";
        if (_paused)
        {
            if (!Freeze()) SetStatus("Paused");
        }
        else
        {
            _lastHash = 0; // force a fresh scan
            SetStatus("Looking for math…");
        }
    }

    /// <summary>
    /// Pause: shows the last capture in the clear area, exactly where it was, with its boxes and answers,
    /// so the window can be moved anywhere without losing them.
    /// </summary>
    private bool Freeze()
    {
        if (_lastPixels == null || _lastW == 0 || _lastH == 0) return false;
        var shown = BitmapSource.Create(_lastW, _lastH, 96, 96, PixelFormats.Bgra32, null, _lastPixels, _lastW * 4);
        shown.Freeze();
        _frozen = true;
        (_image, _imgPixels, _imgW, _imgH) = (shown, _lastPixels, _lastW, _lastH);
        PastedImage.Margin = new Thickness(0);
        PastedImage.Stretch = Stretch.Fill;
        PastedImage.HorizontalAlignment = HorizontalAlignment.Left;
        PastedImage.VerticalAlignment = VerticalAlignment.Top;
        PastedImage.Width = _lastW / _dpiX;
        PastedImage.Height = _lastH / _dpiY;
        PastedImage.Source = shown;
        ImageLayer.Visibility = Visibility.Visible;
        PauseButton.ToolTip = "Go back to scanning what's behind the window";
        Dispatcher.BeginInvoke(Render, DispatcherPriority.Loaded);
        SetStatus("Paused — picture frozen");
        return true;
    }

    /// <summary>Ends a frozen pause; with resume, live scanning starts again.</summary>
    private void Unfreeze(bool resume)
    {
        _frozen = false;
        _image = null;
        PastedImage.Source = null;
        PastedImage.ClearValue(MarginProperty);
        PastedImage.ClearValue(Image.StretchProperty);
        PastedImage.ClearValue(HorizontalAlignmentProperty);
        PastedImage.ClearValue(VerticalAlignmentProperty);
        PastedImage.ClearValue(WidthProperty);
        PastedImage.ClearValue(HeightProperty);
        ImageLayer.Visibility = Visibility.Collapsed;
        PauseButton.ToolTip = "Freeze the picture so you can move the window";
        _detections = new();
        Overlay.Children.Clear();
        _lastHash = 0;
        if (resume)
        {
            _paused = false;
            PauseText.Text = "Pause";
            SetStatus("Looking for math…");
        }
    }
}
