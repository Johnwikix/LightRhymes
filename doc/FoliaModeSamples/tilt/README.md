# Tilt (Community Sample Mode)

Official sample template ported 1:1 from LightRhymes' former native `tilt` lyric mode.

## Features demonstrated
- `onPrepare(song, api)` editorial line segmentation with CJK/Western/punctuation/pair rules
- On-demand real italic glyph loading (`capabilities.needsItalicGlyphs = true` + `api.requestItalic`)
- Deterministic seeded layout matching `FoliaPlanNumber` floating-point rounding
- Per-glyph animated reveal, wave offset, and beat pulse (`paperWhite = 1`)
- Host-provided shared background, bottom subtitle, and AnimatePresence-style line handoff

## Install
Open **Settings → Folia → Community lyric modes → Open folder**. Copy the entire `tilt` folder there and click **Refresh**. The manifest normally ends up at `LightRhymes\Plugins\FoliaModes\tilt\manifest.json` in Documents.
