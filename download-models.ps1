# Downloads the LaTeX-OCR model files used by Scan mode to read typeset math
# (roots, fractions, powers). They come from the RapidLaTeXOCR project (MIT licence):
# https://github.com/RapidAI/RapidLaTeXOCR
# Run once before building:  powershell -ExecutionPolicy Bypass -File download-models.ps1

$ErrorActionPreference = 'Stop'
$base = 'https://github.com/RapidAI/RapidLaTeXOCR/releases/download/v0.0.0'
$dir = Join-Path $PSScriptRoot 'Models'
New-Item -ItemType Directory -Force $dir | Out-Null

foreach ($file in 'image_resizer.onnx', 'encoder.onnx', 'decoder.onnx', 'tokenizer.json') {
    $target = Join-Path $dir $file
    if (Test-Path $target) { Write-Host "$file already there"; continue }
    Write-Host "Downloading $file ..."
    Invoke-WebRequest -Uri "$base/$file" -OutFile $target -UseBasicParsing
}
Write-Host 'Done. Build with: dotnet publish -c Release -o publish'
