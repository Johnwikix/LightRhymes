# LightRhymes Folia (辞曲新境) Mode Plugin Guide

LightRhymes supports hot-reloadable community lyric modes for **Folia (辞曲新境)**. Modes run in a sandboxed **QuickJS-ng v0.19.0** JavaScript runtime backed by a native C painter (`Spectrum.FoliaScript.dll`) and optional **ps_5_0** HLSL background/post shaders.

## Directory Layout
Open **Settings → Folia → Community lyric modes → Open folder**. This normally opens `LightRhymes\Plugins\FoliaModes` in Documents. Place each mode in its own folder.

```text
LightRhymes/Plugins/FoliaModes/
  my-mode/
    manifest.json
    mode.js
    bg.hlsl          # optional
    post.hlsl        # optional
    common.hlsli     # optional #include
    noise.png        # optional static texture (PNG/JPG/WebP, <= 2048x2048)
```

- Up to 1 level of nested extraction folder is supported (e.g. `my-mode-zip/my-mode/manifest.json`).
- Symlinks/junctions are rejected.
- Duplicate plugin IDs block both folders on initial conflict, or preserve the already-active folder during hot reload.
- Saving any file inside `FoliaModes/` triggers a debounced (300 ms) hot reload.

## Official Samples
- [tilt/](FoliaModeSamples/tilt/README.md) — 1:1 port of the former native `tilt` mode (`community.lightrhymes.tilt`), showcasing `onPrepare`, `api.requestItalic`, `FoliaLineHandoff`, and exact floating-point parity.
- [spectral-ribbons/](FoliaModeSamples/spectral-ribbons/README.md) — Reference shader mode (`community.lightrhymes.spectral-ribbons`), showcasing `backgroundShader`, `postShader`, `#include "common.hlsli"`, static texture, Bloom, audio FFT bands, and all 4 parameter types (`slider`, `toggle`, `choice`, `color`).

## JavaScript Lifecycle
See [FoliaModePlugin.d.ts](FoliaModePlugin.d.ts) for full TypeScript signatures.

- `function onPrepare(song, api)` *(optional)* — Runs on a background CPU worker when song/font/viewport changes. May call `api.requestItalic(glyphIndex)` to trigger on-demand real italic rasterization.
- `function onFrame(frame, painter)` *(required)* — Runs every frame via a single native call. Soft budget is **2 ms**, hard timeout is **8 ms**. Avoid allocating large objects per frame.

### Sandbox Restrictions
- No `eval`, `new Function`, `WebAssembly`, `SharedArrayBuffer`, `Atomics`, `WeakRef`, `FinalizationRegistry`, `std`, `os`, `Worker`, timers, filesystem, or network access.
- `async` / `Promise` returns are disallowed.
- Memory limit: 32 MiB; stack limit: 256 KiB; mutation budget: 65,536 instance writes/edits per frame.

## Optional HLSL Shaders (`ps_5_0`)
Implement `float4 mainImage(float2 uv)` in `bg.hlsl` and/or `post.hlsl`.
- All inputs and outputs are **linear sRGB** (`PluginApi.hlsl` automatically clamps with `FoliaSafeColor` and encodes back to extended sRGB for Folia's stage).
- Available helpers: `FoliaSource(uv)`, `FoliaCover(uv)`, `FoliaTexture(slot, uv, wrap, pointFilter)`, `FoliaPalette(i)`, `FoliaParam(slot)`, `FoliaBand(0..511)`, `FoliaFeature(0..17)`, `FoliaLyricCoverage(uv)`, `FoliaToLinear`, `FoliaToSrgb`, `FoliaHasCover()`, `FoliaIsHdr()`.
- Local `#include "file.hlsli"` is sandboxed to the plugin snapshot (max depth 4, no `..`, no `<system>` headers, ≤ 1 MiB expanded).
- Allowed resource bindings are strictly `b0`/`b1`, `t0..t7`, and `s0..s3` (verified via DXBC reflection).

## Crash & TDR Quarantine
Every plugin activation persists a probe record before `prepare` and before its first GPU draw. The probe clears only after **10 healthy completed GPU frames**. If the app crashes, hits a GPU TDR, or repeatedly exceeds frame budgets, the plugin's exact `ContentHash` is quarantined until you modify its files (auto-unlocks) or click **Retry plugin**.
