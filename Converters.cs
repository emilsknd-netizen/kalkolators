using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Kalkolators;

/// <summary>A unit: how many base units one of it is, or (for temperature) explicit formulas.</summary>
public sealed record Unit(string Name, string Abbr, double Factor, Func<double, double>? ToBase = null, Func<double, double>? FromBase = null)
{
    public double In(double v) => ToBase?.Invoke(v) ?? v * Factor;     // this unit -> base
    public double Out(double b) => FromBase?.Invoke(b) ?? b / Factor;   // base -> this unit
    public override string ToString() => Name;
}

public sealed class ConverterCategory
{
    public required string Name { get; init; }
    /// <summary>Icon glyph in Segoe Fluent Icons / Segoe MDL2 Assets.</summary>
    public required string Glyph { get; init; }
    /// <summary>Line-drawn icon (16×16 path data), used when the icon fonts lack a fitting glyph.</summary>
    public string? Icon { get; init; }
    public required List<Unit> Units { get; set; }
    public required string From { get; init; }
    public required string To { get; init; }
    /// <summary>Significant digits shown in results.</summary>
    public int Digits { get; init; } = 12;
}

/// <summary>The unit converters, the same set as Windows Calculator's.</summary>
public static class Converters
{
    private static Unit U(string name, string abbr, double factor) => new(name, abbr, factor);

    public static readonly List<ConverterCategory> All = new()
    {
        new() { Name = "Currency", Glyph = "\uEB0D", Icon = "M8,0.7 A7.3,7.3 0 1 1 7.99,0.7 Z M10.4,5.3 C10,4.4 9.1,4 8,4 C6.7,4 5.7,4.7 5.7,5.8 C5.7,8.1 10.4,7.3 10.4,10 C10.4,11.2 9.3,12 8,12 C6.8,12 5.9,11.5 5.5,10.6 M8,2.8 V4 M8,12 V13.2", From = "EUR", To = "USD", Digits = 10,
                Units = new() { U("Euro", "EUR", 1) } }, // filled in from the exchange-rate service
        new() { Name = "Volume", Glyph = "\uF1AA", Icon = "M4,0.5 H12 M5.2,0.5 V5.5 L1.6,13.4 C1.2,14.5 1.9,15.5 3,15.5 H13 C14.1,15.5 14.8,14.5 14.4,13.4 L10.8,5.5 V0.5 M3.3,10 H12.7", From = "Liters", To = "Gallons (US)", Units = new()
        {
            U("Milliliters", "mL", 0.001), U("Cubic centimeters", "cm³", 0.001), U("Liters", "L", 1),
            U("Cubic meters", "m³", 1000), U("Teaspoons (US)", "tsp", 0.00492892159375),
            U("Tablespoons (US)", "tbsp", 0.01478676478125), U("Fluid ounces (US)", "fl oz", 0.0295735295625),
            U("Cups (US)", "cup", 0.2365882365), U("Pints (US)", "pt", 0.473176473), U("Quarts (US)", "qt", 0.946352946),
            U("Gallons (US)", "gal", 3.785411784), U("Cubic inches", "in³", 0.016387064), U("Cubic feet", "ft³", 28.316846592),
            U("Cubic yards", "yd³", 764.554857984), U("Teaspoons (UK)", "tsp", 0.00591938802083),
            U("Tablespoons (UK)", "tbsp", 0.0177581640625), U("Fluid ounces (UK)", "fl oz", 0.0284130625),
            U("Pints (UK)", "pt", 0.56826125), U("Quarts (UK)", "qt", 1.1365225), U("Gallons (UK)", "gal", 4.54609),
        }},
        new() { Name = "Length", Glyph = "\uECC6", From = "Centimeters", To = "Inches", Units = new()
        {
            U("Nanometers", "nm", 1e-9), U("Microns", "µm", 1e-6), U("Millimeters", "mm", 0.001), U("Centimeters", "cm", 0.01),
            U("Meters", "m", 1), U("Kilometers", "km", 1000), U("Inches", "in", 0.0254), U("Feet", "ft", 0.3048),
            U("Yards", "yd", 0.9144), U("Miles", "mi", 1609.344), U("Nautical miles", "NM", 1852),
        }},
        new() { Name = "Weight and mass", Glyph = "\uF4C1", Icon = "M5.8,5.5 A2.2,2.2 0 1 1 10.2,5.5 M3.2,5.5 H12.8 L15,15.5 H1 Z", From = "Kilograms", To = "Pounds", Units = new()
        {
            U("Carats", "ct", 0.0002), U("Milligrams", "mg", 1e-6), U("Centigrams", "cg", 1e-5), U("Decigrams", "dg", 1e-4),
            U("Grams", "g", 0.001), U("Dekagrams", "dag", 0.01), U("Hectograms", "hg", 0.1), U("Kilograms", "kg", 1),
            U("Metric tonnes", "t", 1000), U("Ounces", "oz", 0.028349523125), U("Pounds", "lb", 0.45359237),
            U("Stone", "st", 6.35029318), U("Short tons (US)", "ton", 907.18474), U("Long tons (UK)", "ton", 1016.0469088),
        }},
        new() { Name = "Temperature", Glyph = "\uE7A3", Icon = "M6,10.2 V2.5 A2,2 0 0 1 10,2.5 V10.2 A3.6,3.6 0 1 1 6,10.2 Z M8,6 V12", From = "Celsius", To = "Fahrenheit", Units = new()
        {
            new("Celsius", "°C", 1),
            new("Fahrenheit", "°F", 1, f => (f - 32) * 5 / 9, c => c * 9 / 5 + 32),
            new("Kelvin", "K", 1, k => k - 273.15, c => c + 273.15),
        }},
        new() { Name = "Energy", Glyph = "\uECAD", From = "Kilojoules", To = "Food calories", Units = new()
        {
            U("Electron volts", "eV", 1.602176634e-19), U("Joules", "J", 1), U("Kilojoules", "kJ", 1000),
            U("Thermal calories", "cal", 4.184), U("Food calories", "kcal", 4184), U("Foot-pounds", "ft•lb", 1.3558179483314004),
            U("British thermal units", "BTU", 1055.05585262), U("Kilowatt-hours", "kWh", 3.6e6),
        }},
        new() { Name = "Area", Glyph = "\uE809", From = "Square meters", To = "Square feet", Units = new()
        {
            U("Square millimeters", "mm²", 1e-6), U("Square centimeters", "cm²", 1e-4), U("Square meters", "m²", 1),
            U("Hectares", "ha", 1e4), U("Square kilometers", "km²", 1e6), U("Square inches", "in²", 0.00064516),
            U("Square feet", "ft²", 0.09290304), U("Square yards", "yd²", 0.83612736), U("Acres", "ac", 4046.8564224),
            U("Square miles", "mi²", 2589988.110336),
        }},
        new() { Name = "Speed", Glyph = "\uEADA", Icon = "M1.6,12.5 A6.6,6.6 0 1 1 14.4,12.5 M8,11 L11.6,5.8 M7,12 A1.2,1.2 0 1 0 9,10.5", From = "Kilometers per hour", To = "Miles per hour", Units = new()
        {
            U("Centimeters per second", "cm/s", 0.01), U("Meters per second", "m/s", 1), U("Kilometers per hour", "km/h", 1 / 3.6),
            U("Feet per second", "ft/s", 0.3048), U("Miles per hour", "mph", 0.44704), U("Knots", "kn", 1852.0 / 3600),
            U("Mach", "M", 340.3),
        }},
        new() { Name = "Time", Glyph = "\uE917", Icon = "M8,0.7 A7.3,7.3 0 1 1 7.99,0.7 Z M8,3.6 V8 L11,10", From = "Hours", To = "Minutes", Units = new()
        {
            U("Microseconds", "µs", 1e-6), U("Milliseconds", "ms", 0.001), U("Seconds", "s", 1), U("Minutes", "min", 60),
            U("Hours", "h", 3600), U("Days", "d", 86400), U("Weeks", "wk", 604800), U("Years", "yr", 31557600),
        }},
        new() { Name = "Power", Glyph = "\uE945", From = "Kilowatts", To = "Horsepower (US)", Units = new()
        {
            U("Watts", "W", 1), U("Kilowatts", "kW", 1000), U("Horsepower (US)", "hp", 745.69987158227022),
            U("Foot-pounds/minute", "ft•lb/min", 0.0225969658055233), U("BTUs/minute", "BTU/min", 17.5842642103333),
        }},
        new() { Name = "Data", Glyph = "\uF20F", Icon = "M2,3.5 C2,1.6 14,1.6 14,3.5 V12.5 C14,14.4 2,14.4 2,12.5 Z M2,3.5 C2,5.4 14,5.4 14,3.5 M2,8 C2,9.9 14,9.9 14,8", From = "Gigabytes", To = "Gibibytes", Units = new()
        {
            U("Bits", "b", 0.125), U("Bytes", "B", 1), U("Kilobits", "kb", 125), U("Kilobytes", "KB", 1000),
            U("Kibibytes", "KiB", 1024), U("Megabits", "Mb", 125000), U("Megabytes", "MB", 1e6),
            U("Mebibytes", "MiB", 1048576), U("Gigabits", "Gb", 1.25e8), U("Gigabytes", "GB", 1e9),
            U("Gibibytes", "GiB", 1073741824), U("Terabytes", "TB", 1e12), U("Tebibytes", "TiB", 1099511627776),
            U("Petabytes", "PB", 1e15), U("Pebibytes", "PiB", 1125899906842624),
        }},
        new() { Name = "Pressure", Glyph = "\uEC4A", From = "Bars", To = "Pounds per square inch", Units = new()
        {
            U("Atmospheres", "atm", 101325), U("Bars", "bar", 100000), U("Kilopascals", "kPa", 1000),
            U("Millimeters of mercury", "mmHg", 133.322387415), U("Pascals", "Pa", 1),
            U("Pounds per square inch", "psi", 6894.757293168),
        }},
        new() { Name = "Angle", Glyph = "\uF515", Icon = "M1,14.5 H15.5 M1,14.5 L11.5,2 M6.5,14.5 A5.5,5.5 0 0 0 4.6,10.2", From = "Degrees", To = "Radians", Units = new()
        {
            U("Degrees", "deg", 1), U("Radians", "rad", 180 / Math.PI), U("Gradians", "grad", 0.9),
        }},
    };

    public static ConverterCategory Get(string name) => All.First(c => c.Name == name);

    // ---------- number formatting ----------

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Formats a result like the Standard calculator: spaces between thousands, no float noise.</summary>
    public static string Format(double v, int digits = 12)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return "Overflow";
        if (v == 0) return "0";
        double a = Math.Abs(v);
        if (a >= 1e16 || a < 1e-10)
            return v.ToString("0.#########e+0", Inv).Replace("-", "−");

        // Round to the wanted significant digits, then print without exponent.
        double r = double.Parse(v.ToString("G" + digits, Inv), Inv);
        string s = ((decimal)r).ToString(Inv);
        if (s.Contains('.')) s = s.TrimEnd('0').TrimEnd('.');
        return Group(s);
    }

    /// <summary>Adds thousands spaces to a plain number string ("-1234.5" -> "−1 234.5").</summary>
    public static string Group(string s)
    {
        bool neg = s.StartsWith('-');
        if (neg) s = s[1..];
        int dot = s.IndexOf('.');
        string intPart = dot < 0 ? s : s[..dot], rest = dot < 0 ? "" : s[dot..];
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < intPart.Length; i++)
        {
            if (i > 0 && (intPart.Length - i) % 3 == 0) sb.Append(' ');
            sb.Append(intPart[i]);
        }
        return (neg ? "−" : "") + sb + rest;
    }
}

/// <summary>
/// Exchange rates from the European Central Bank, via the free Frankfurter service (no account needed).
/// The last rates are kept in %AppData%\Kalkolators\rates.json so Currency also works offline.
/// </summary>
public static class CurrencyRates
{
    public sealed class Snapshot
    {
        public string Date { get; set; } = "";
        public Dictionary<string, double> Rates { get; set; } = new();   // per 1 EUR
        public Dictionary<string, string> Names { get; set; } = new();
    }

    private static readonly string CachePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kalkolators", "rates.json");

    public static Snapshot? Cached()
    {
        try { return File.Exists(CachePath) ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(CachePath)) : null; }
        catch { return null; }
    }

    public static async Task<Snapshot> FetchAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Kalkolators/1.0");
        const string api = "https://api.frankfurter.dev/v1/";

        using var latest = JsonDocument.Parse(await http.GetStringAsync(api + "latest"));
        using var names = JsonDocument.Parse(await http.GetStringAsync(api + "currencies"));

        var snap = new Snapshot { Date = latest.RootElement.GetProperty("date").GetString() ?? "" };
        snap.Rates["EUR"] = 1;
        foreach (var p in latest.RootElement.GetProperty("rates").EnumerateObject()) snap.Rates[p.Name] = p.Value.GetDouble();
        foreach (var p in names.RootElement.EnumerateObject()) snap.Names[p.Name] = p.Value.GetString() ?? p.Name;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(snap));
        }
        catch { }
        return snap;
    }

    /// <summary>Currency units: Factor = euros per one unit of the currency. Abbr = currency code.</summary>
    public static List<Unit> ToUnits(Snapshot s) => s.Rates
        .Where(r => r.Value > 0)
        .Select(r => new Unit($"{(s.Names.TryGetValue(r.Key, out var n) ? n : r.Key)} ({r.Key})", r.Key, 1 / r.Value))
        .OrderBy(u => u.Name)
        .ToList();
}
