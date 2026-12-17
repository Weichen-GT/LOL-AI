# Offline OCR probe

This Windows-only CLI reads a user-provided static PNG screenshot; it never captures a game, runs live analysis, calls OpenAI, or sends the image anywhere.

Run from the repository root with .NET 10 SDK:

```powershell
dotnet run --project src/LolAi.OcrProbe -- --languages
dotnet run --project src/LolAi.OcrProbe -- --self-test
dotnet run --project src/LolAi.OcrProbe -- "C:\path\mayhem-cropped.png"
```

If no Simplified Chinese recognizer is available, use Windows Settings > Time & language > Language & region > Add a language (Chinese, Simplified), or in an elevated PowerShell:

```powershell
Add-WindowsCapability -Online -Name Language.OCR~~~zh-CN~0.0.1.0
```

The screenshot must be the original cropped 716x855 fixture converted to PNG without resizing. Other images require their own explicitly calibrated fixture JSON as the second positional argument. Recognition uses Windows.Media.Ocr and 2x upscaled title crops; exact normalized comparison against manually transcribed fixture labels is a test, not a production catalog lookup. Unmatched results remain unverified. The timing excludes initial image loading and engine creation.

CI builds the probe and tests fixture geometry and text normalization; real Chinese OCR is not exercised by CI. Accuracy, installed language support and latency must be verified on the actual Windows machine. No card border detection, live capture, icon matching, or live recommendation is implemented.
