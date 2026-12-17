# Offline Mayhem card screenshot fixture

A supplied cropped 716 x 855 screenshot shows two silver-framed cards, title and tag below the icon, a two-line effect description, and an individual reroll button beneath each card. The image itself is not committed.

`config/ocr-fixtures/mayhem-cropped-v1.json` records manually estimated pixel regions and expected title text for offline OCR calibration. The rectangles are in screenshot coordinates, not game-window coordinates. The second card is clipped at the right edge and the complete selection is not visible. Do not use these rectangles as fixed live window coordinates.

Offline recognition approach: detect card borders, derive title/icon regions relative to detected cards, run local Simplified Chinese OCR, and match recognized names and icons against a verified patch-specific catalog. Return unknown on ambiguity. Do not infer a selected augment from a visible option or infer reroll counts from button visibility. A full game-window screenshot and a scoreboard screenshot are still needed to validate layout and selected-augment recognition.

The manual titles were checked against the catalog: in 16.24 they exist only in the zh_MY locale (the NA client's Simplified Chinese), as `ARAM_UltimateUnstoppable` and `ARAM_escAPADe` (docs/CATALOG.md). `LolAi.OcrProbe --self-test` verifies this mapping. It also verifies that the recognizer's title-relative icon geometry lands on the measured icon boxes. Recognition of the actual image is still unverified until the user runs `LolAi.OcrProbe` on it. No real-time capture or automated pick/reroll recommendation is enabled by this fixture. No images or account identifiers are uploaded to the repository.
