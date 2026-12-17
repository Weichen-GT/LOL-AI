# Offline screenshot recognition

Recognition is implemented in `src/LolAi.Recognition` (Windows.Media.Ocr, Simplified Chinese). It is used by the app and by the `LolAi.OcrProbe` CLI. It reads only a user-selected static PNG/JPEG. It never captures the screen, reads the game, calls OpenAI or uploads the image.

## Install Simplified Chinese OCR

```powershell
dotnet run --project src/LolAi.OcrProbe -- --languages
```

If it reports `NOT installed`, add Chinese (Simplified) in Settings > Time & language > Language & region, or run this in an elevated PowerShell:

```powershell
Add-WindowsCapability -Online -Name Language.OCR~~~zh-CN~0.0.1.0
```

## Verify on your own screenshots

```powershell
dotnet run --project src/LolAi.OcrProbe -- "C:\path\mayhem-cropped.png"          # recognition report + cold/warm timing
dotnet run --project src/LolAi.OcrProbe -- "C:\path\mayhem-cropped.png" --dump   # also print every OCR text segment
```

For the original 716x855 cropped fixture, the probe also checks the expected titles from `config/ocr-fixtures/mayhem-cropped-v1.json` and exits 0 only if both are recognized. These titles map to the catalog IDs `ARAM_UltimateUnstoppable` and `ARAM_escAPADe` in 16.24 zh_MY. The probe uses the cached full catalog if one exists, else the 12-entry excerpt.

## How it works

1. Decode PNG/JPEG (other formats and corrupt files give a clear error). Scale so the image is about 2000 px tall (1–3x), then OCR in tiles if needed.
2. Split OCR lines at wide gaps, normalize (NFKC, strip whitespace and punctuation), then match strictly. Matching order: exact zh_MY title → alias (zh_CN/en_US) → one-edit near match. Near matches always need confirmation. Duplicate titles are reported as ambiguous.
3. If fewer than 3 confident titles were found: a second pass that blacks out saturated (icon) pixels and stretches contrast. If still nothing: overlapping horizontal strips.
4. Keep the single horizontal row of title matches (stray text elsewhere is ignored and reported). Order by x. Report clipped edges without inferring missing cards.
5. If the image has exactly a calibrated fixture's size, also OCR that fixture's title regions.
6. Icon corroboration: derive the icon box from the title box (4.4×title height, centered above). Compare a 64-bit difference hash with the catalog icon. This can suggest a candidate for near or ambiguous matches. It never vetoes an exact client-locale title, and a mismatch is shown as "图标未能佐证".
7. Manual fallback: drag a box over a title in the app (`RecognizeRegionAsync`), or pick from the list.

## Measured (synthetic only)

`dotnet run --project src/LolAi.Tests` renders 12 synthetic screenshots: 1280x720 to 3440x1440, 1–3 cards, JPEG, low contrast, rerolled, duplicate title, clipped card, non-card screen. On this machine (2026-12-16): 27/27 expected titles recognized exactly, one ambiguous card correctly flagged, no false positives on the non-card screen. Warm median was ~0.13–0.23 s, max ~0.53 s (non-card screen runs all passes). **These are synthetic renders in a Windows font, not game screenshots.** Accuracy on real game art, fonts and effects is unverified until checked with your screenshots.
