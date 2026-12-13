using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Kalkolators;

/// <summary>
/// Unit converter (one view for all categories): type into the top or bottom value, pick the units,
/// and the other value updates as you type, like Windows Calculator's converters.
/// </summary>
public partial class ConverterView : UserControl
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const int MaxDigits = 16;

    private ConverterCategory _cat = Converters.All[1];
    private string _input = "0";         // what's typed, e.g. "-12.5"
    private bool _editingFrom = true;    // which of the two values is being typed into
    private bool _loadingUnits;
    private bool _ratesRequested;

    // Units picked per category, kept while the app runs.
    private readonly Dictionary<string, (string From, string To)> _picked = new();

    public ConverterView()
    {
        InitializeComponent();
        UpdateActiveLook();

        // Right-click a value to copy it (a left click picks which value you type into).
        foreach (var (area, text, from) in new[] { (FromArea, FromText, true), (ToArea, ToText, false) })
        {
            Copy.Attach(area, () => Copy.Clean(text.Text), click: false);
            Copy.AddMenuItem(area, "Copy with unit", () => $"{Copy.Clean(text.Text)} {(from ? From : To).Abbr}");
            area.ToolTip = "Click to type here · right-click to copy · Ctrl+C copies the result";
        }
        Copy.Attach(AlsoText, () => Copy.Clean(AlsoText.Text));
    }

    /// <summary>Ctrl+C: the converted value (the one not being typed).</summary>
    private void CopyResult()
    {
        var (text, area) = _editingFrom ? (ToText, ToArea) : (FromText, FromArea);
        Copy.ToClipboard(Copy.Clean(text.Text), area);
    }

    public string CategoryName => _cat.Name;

    public void SetCategory(string name)
    {
        if (_cat.Name != name || FromUnit.ItemsSource == null)
        {
            _cat = Converters.Get(name);
            _input = "0";
            _editingFrom = true;
            LoadUnits();
        }
        NegButton.Visibility = _cat.Name == "Temperature" ? Visibility.Visible : Visibility.Hidden;
        if (_cat.Name == "Currency") EnsureRates();
        RatesBar.Visibility = _cat.Name == "Currency" ? Visibility.Visible : Visibility.Collapsed;
        UpdateActiveLook();
        Recalc();
    }

    private void LoadUnits()
    {
        _loadingUnits = true;
        var units = _cat.Units;
        var (from, to) = _picked.TryGetValue(_cat.Name, out var p) ? p : (_cat.From, _cat.To);
        FromUnit.ItemsSource = units;
        ToUnit.ItemsSource = units;
        FromUnit.SelectedItem = Find(units, from) ?? units[0];
        ToUnit.SelectedItem = Find(units, to) ?? units[Math.Min(1, units.Count - 1)];
        _loadingUnits = false;
    }

    private static Unit? Find(List<Unit> units, string key) =>
        units.FirstOrDefault(u => u.Name == key) ?? units.FirstOrDefault(u => u.Abbr == key);

    private Unit From => (Unit)FromUnit.SelectedItem;
    private Unit To => (Unit)ToUnit.SelectedItem;

    // ================= converting =================

    private void Recalc()
    {
        if (FromUnit.SelectedItem == null || ToUnit.SelectedItem == null) return;
        double v = double.Parse(_input is "" or "-" ? "0" : _input.TrimEnd('.'), Inv);

        Unit edit = _editingFrom ? From : To, other = _editingFrom ? To : From;
        double baseValue = edit.In(v);
        double result = other.Out(baseValue);

        var editText = Converters.Group(_input == "-" ? "-0" : _input);
        var otherText = Converters.Format(result, _cat.Digits);
        FromText.Text = _editingFrom ? editText : otherText;
        ToText.Text = _editingFrom ? otherText : editText;

        ShowExtra(baseValue);
    }

    /// <summary>The value in a few other units, or the exchange rate for currencies.</summary>
    private void ShowExtra(double baseValue)
    {
        if (_cat.Name == "Currency")
        {
            AlsoTitle.Text = "Exchange rate";
            AlsoText.Text = _cat.Units.Count < 2 ? "Exchange rates aren't loaded yet."
                : $"1 {From.Abbr} = {Converters.Format(To.Out(From.In(1)), 6)} {To.Abbr}    ·    " +
                  $"1 {To.Abbr} = {Converters.Format(From.Out(To.In(1)), 6)} {From.Abbr}";
            return;
        }
        AlsoTitle.Text = "About equal to";
        var others = _cat.Units.Where(u => u != From && u != To).Take(3)
            .Select(u => $"{Converters.Format(u.Out(baseValue), 8)} {u.Abbr}");
        AlsoText.Text = string.Join("     ", others);
    }

    private void Unit_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUnits || FromUnit.SelectedItem == null || ToUnit.SelectedItem == null) return;
        _picked[_cat.Name] = (From.Name, To.Name);
        Recalc();
    }

    // ================= typing =================

    private void Key_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Button { Tag: string tag }) Press(tag);
    }

    /// <summary>Typed characters from the window (digits, '.', ',').</summary>
    public bool HandleText(string text)
    {
        bool any = false;
        foreach (char ch in text)
        {
            if (char.IsDigit(ch)) { Press(ch.ToString()); any = true; }
            else if (ch is '.' or ',') { Press("."); any = true; }
            else if (ch == '-' && _cat.Name == "Temperature") { Press("NEG"); any = true; }
        }
        return any;
    }

    public bool HandleKey(Key key)
    {
        if (FromUnit.IsDropDownOpen || ToUnit.IsDropDownOpen) return false; // keys belong to the open list
        if (key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopyResult(); return true; }
        switch (key)
        {
            case Key.Back: Press("BACK"); return true;
            case Key.Escape: case Key.Delete: Press("CE"); return true;
            case Key.Up: case Key.Down: SwitchSide(!_editingFrom); return true;
            default: return false;
        }
    }

    private void Press(string key)
    {
        switch (key)
        {
            case "CE": _input = "0"; break;
            case "BACK":
                _input = _input.Length <= 1 || _input is "-0" ? "0" : _input[..^1];
                if (_input == "-") _input = "0";
                break;
            case "NEG":
                _input = _input.StartsWith('-') ? _input[1..] : "-" + _input;
                break;
            case "SWAP":
                _loadingUnits = true;
                (FromUnit.SelectedItem, ToUnit.SelectedItem) = (ToUnit.SelectedItem, FromUnit.SelectedItem);
                _loadingUnits = false;
                _picked[_cat.Name] = (From.Name, To.Name);
                break;
            case ".":
                if (!_input.Contains('.')) _input += ".";
                break;
            default: // digit
                if (_input.Count(char.IsDigit) >= MaxDigits) break;
                _input = _input switch { "0" => key, "-0" => "-" + key, _ => _input + key };
                break;
        }
        Recalc();
    }

    // ================= which value is edited =================

    private void FromArea_MouseDown(object sender, MouseButtonEventArgs e) => SwitchSide(true);
    private void ToArea_MouseDown(object sender, MouseButtonEventArgs e) => SwitchSide(false);

    /// <summary>Makes the other value the one being typed into, keeping its current number.</summary>
    private void SwitchSide(bool from)
    {
        if (from == _editingFrom) return;
        string shown = (from ? FromText.Text : ToText.Text).Replace(" ", "").Replace("−", "-");
        _input = double.TryParse(shown, NumberStyles.Float, Inv, out _) && !shown.Contains('e') && shown != "Overflow" ? shown : "0";
        if (_input.Count(char.IsDigit) > MaxDigits) _input = "0";
        _editingFrom = from;
        UpdateActiveLook();
        Recalc();
    }

    private void UpdateActiveLook()
    {
        FromText.SetResourceReference(TextBlock.ForegroundProperty, _editingFrom ? "TextBrush" : "TextSoft");
        ToText.SetResourceReference(TextBlock.ForegroundProperty, _editingFrom ? "TextSoft" : "TextBrush");
        FromText.FontWeight = _editingFrom ? FontWeights.SemiBold : FontWeights.Normal;
        ToText.FontWeight = _editingFrom ? FontWeights.Normal : FontWeights.SemiBold;
    }

    // ================= currency =================

    private void EnsureRates()
    {
        if (_cat.Units.Count < 2 && CurrencyRates.Cached() is { } cached) ApplyRates(cached, fromCache: true);
        if (!_ratesRequested) { _ratesRequested = true; _ = RefreshRates(); }
    }

    private void UpdateRates_Click(object sender, RoutedEventArgs e) => _ = RefreshRates();

    private async Task RefreshRates()
    {
        RatesButton.IsEnabled = false;
        RatesText.Text = "Updating exchange rates…";
        try
        {
            ApplyRates(await CurrencyRates.FetchAsync(), fromCache: false);
        }
        catch
        {
            var cached = CurrencyRates.Cached();
            RatesText.Text = cached != null
                ? $"Offline: using rates from {NiceDate(cached.Date)}."
                : "Couldn't get exchange rates. Check your internet connection and try again.";
        }
        finally { RatesButton.IsEnabled = true; }
    }

    private void ApplyRates(CurrencyRates.Snapshot snap, bool fromCache)
    {
        var cat = Converters.Get("Currency");
        cat.Units = CurrencyRates.ToUnits(snap);
        RatesText.Text = $"European Central Bank rates from {NiceDate(snap.Date)}" + (fromCache ? " (saved)" : "");
        if (_cat == cat)
        {
            // Keep the picked currencies across the reload.
            string from = (FromUnit.SelectedItem as Unit)?.Abbr ?? cat.From, to = (ToUnit.SelectedItem as Unit)?.Abbr ?? cat.To;
            if (!_picked.ContainsKey(cat.Name) && from == "EUR" && to == "EUR") to = cat.To;
            _picked[cat.Name] = (from, to);
            LoadUnits();
            Recalc();
        }
    }

    private static string NiceDate(string iso) =>
        DateTime.TryParse(iso, Inv, DateTimeStyles.None, out var d) ? d.ToString("d MMM yyyy", Inv) : iso;
}
