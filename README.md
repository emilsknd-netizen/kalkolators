# Kalkolators

<img src="Assets/logo.png" width="72" align="right" alt="Kalkolators icon">

A Windows calculator app with these modes in a slide-out side menu:

- **Solver**: type a problem with the math keyboard and get the answer, step-by-step explanations and a graph. It handles arithmetic, fractions, exact square roots (`√13·(12+7√13) = 91 + 12√13`), linear and quadratic equations, and more.
- **Standard**: a classic calculator that shows functions such as `√`, `x²` and `%` right in the display.
- **Graphing**: plot several `y = f(x)` functions. Drag to move, scroll to zoom, and hover over a curve to read its values.
- **Scan**: the right side of the window is see-through. Move it over math anywhere on screen, and problems get a highlight box with the answer drawn next to them in real time. You can also paste an image (Ctrl+V) or drop an image file to scan a picture or screenshot.
- **Converters**: the same set as Windows Calculator: currency (daily European Central Bank rates), volume, length, weight and mass, temperature, energy, area, speed, time, power, data, pressure and angle.
- **Settings**: choose a theme (Dark, Light, Black, Midnight or the Windows setting), an accent colour and the Scan highlight colour.

Built with C# and WPF on .NET 10.

## Download

Get **Kalkolators.exe** from the [latest release](https://github.com/emilsknd-netizen/kalkolators/releases/latest) and run it. Nothing to install; it runs on 64-bit Windows 10 and 11.
Windows may say "Windows protected your PC" the first time because the app isn't signed: click **More info**, then **Run anyway**.

## Building

Requirements: Windows 10 or 11 (64-bit) and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
# 1. Download the math-reader model files for Scan mode (~170 MB, one time)
powershell -ExecutionPolicy Bypass -File download-models.ps1

# 2. Build a single standalone .exe into the publish folder
dotnet publish -c Release -o publish
```

`publish\Kalkolators.exe` runs on any 64-bit Windows 10/11 PC without installing .NET.

If you skip step 1, the app still builds and works. Scan mode then uses only Windows' built-in text recognition, which reads plain printed math but not roots, fractions or powers.

Useful options:

- `Kalkolators.exe --mode scan` starts in a given mode (`solver`, `standard`, `graphing`, `scan`, `settings`) or converter (`currency`, `length`, `weight-and-mass`, …).
- `Kalkolators.exe --image picture.png` opens a picture in Scan mode.
- Currency rates come from the free [Frankfurter](https://frankfurter.dev) service and are saved in `%AppData%\Kalkolators\rates.json`, so Currency also works offline.
- Settings are saved in `%AppData%\Kalkolators\settings.json`.

## Project layout

| Path | What it is |
|---|---|
| `MainWindow.*` | Window, custom title bar, side menu, mode switching |
| `SolverView.*`, `SolutionCards.cs`, `MathRenderer.cs` | Solver mode and the math drawing |
| `StandardView.*` | Standard calculator |
| `GraphingView.*`, `PlotControl.*` | Graphing |
| `ScanView.*`, `Scan/` | Scan mode: screen capture, text recognition, math reading |
| `Engine/` | Parser, exact arithmetic and the step-by-step solver |
| `ConverterView.*`, `Converters.cs` | Unit and currency converters |
| `SettingsView.*`, `Theme.cs` | Settings page and the theme colours |

## Credits

The math reader in Scan mode uses the LaTeX-OCR models from [RapidLaTeXOCR](https://github.com/RapidAI/RapidLaTeXOCR) (MIT licence), based on [pix2tex](https://github.com/lukas-blecher/LaTeX-OCR). They run locally through [ONNX Runtime](https://onnxruntime.ai/).
