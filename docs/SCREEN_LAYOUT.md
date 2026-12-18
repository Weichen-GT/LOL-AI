# Screen layout and capture requirements

## Initial supported test configuration

- Windows 11 x64, 100% desktop scaling.
- Desktop resolution: 3440 × 1440.
- League video setting: 2560 × 1080.
- League window mode: borderless (无边界模式).
- League interface scale: 100%.
- Game language: Simplified Chinese; region: NA.

These are test inputs, not hardcoded screen coordinates. Actual client bounds and captured frame dimensions must be measured at runtime: the video setting does not guarantee the physical window dimensions.

## Design

- Identify the League game process/window, not the launcher or the full desktop.
- Capture only that window, using Windows Graphics Capture when supported.
- Use DPI-aware coordinate transforms from captured pixels to client-relative coordinates and overlay device-independent pixels.
- Place the click-through overlay inside the game bounds near the top right, with an adjustable offset to avoid native HUD elements.
- Hide the overlay when the game loses focus, is minimized, or closes.
- Recompute layout on window move/resize, monitor or DPI change.
- Start with 2 FPS sampling for offline OCR tests; discard unchanged frames.
- Calibrate augment card regions from actual recorded selection screens, not the video settings screenshot.
- Do not retain raw screenshots by default or commit screenshots containing player/account information.

## Acceptance checks

1. Verify actual window bounds at the confirmed resolution in Practice Tool.
2. Verify the overlay follows the game instead of the desktop and does not consume game input.
3. Confirm the captured region excludes other windows and overlay pixels.
4. Test alt-tab, minimize, resolution changes and a second display scaling configuration.
5. Obtain a full augment-selection screenshot from a recorded or permitted test session, then calibrate recognition and validate Simplified Chinese names against the NA client.
6. Show live recommendations only in the click-through overlay; never send input to the game.

Current status: configuration documented; runtime capture, positioning and OCR still require implementation and Windows testing.
