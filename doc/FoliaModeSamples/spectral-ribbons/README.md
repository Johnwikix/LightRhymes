# Spectral Ribbons (Community Sample Mode)

Full-featured reference plugin for LightRhymes **Folia (辞曲新境)** demonstrating:
- Custom `backgroundShader` (`bg.hlsl`, `backgroundMode: "replace"`) and `postShader` (`post.hlsl`)
- Sandboxed `#include "common.hlsli"` local include
- Static texture binding (`noise.png` on `slot: 0`, linear wrap)
- Dedicated Bloom layer (`capabilities.usesBloom = true`) with full-strength backdrop preservation
- Audio FFT spectrum (`frame.band`) and energy (`frame.energy`)
- All 4 typed parameters: `slider`, `toggle`, `choice`, and `color`

## Install
Copy this folder into `%LOCALAPPDATA%\LightRhymes\FoliaModes\spectral-ribbons` and click **Refresh** under **Community lyric modes**.
