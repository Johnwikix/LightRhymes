**English** | [**中文**](README.md)

<div align="center">
  <img src="Assets/spectrumLogo.png" alt="LightRhymes logo" width="160">

  <h1>LightRhymes</h1>

  <p><strong>See every beat</strong></p>

  <h3>The first Windows live wallpaper app to combine native DXR real-time path tracing, synchronized lyrics, and real-time audio reactivity in the same scene</h3>

  <p>
    A Windows audio visualizer built with WinUI 3 / Win2D / D3D12 / ComputeSharp<br>
    WASAPI loopback · Four visualizers · Live wallpaper · HDR10 · Multi-monitor wallpaper
  </p>

  <p>
    <a href="https://github.com/Johnwikix/LightRhymes"><img src="https://img.shields.io/badge/GitHub-Johnwikix%2FLightRhymes-181717?logo=github" alt="GitHub"></a>
    <img src="https://img.shields.io/badge/C%23-WinUI_3-purple?logo=dotnet" alt="C# / WinUI 3">
    <img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet" alt=".NET 11">
    <a href="LICENSE.txt"><img src="https://img.shields.io/badge/License-AGPL--3.0-blue" alt="AGPL-3.0 License"></a>
    <img src="https://img.shields.io/badge/Platform-Windows_10%2F11-0078D4?logo=windows" alt="Windows 10/11">
  </p>

  <img src="doc/pic/rayscape-cruise-night.jpg" width="100%" alt="The Rayscape cruise ship lights up on a clear night with synchronized lyrics on its deck screen">
  <p><em>Rayscape · Ocean Cruise. Cabin windows respond to the music as the deck screen displays synchronized lyrics.</em></p>

</div>

---

## Table of Contents

- [Highlighted Features](#highlighted-features)
- [Download & Install](#download--install)
- [Demonstration](#demonstration)
- [Community](#community)
- [Contribute & Build](#contribute--build)
- [License & Credits](#license--credits)

---

## Highlighted Features

### Four visualization effects

- **Aurora Ring (default)** is a Win2D spectrum widget in SDR. Its palette comes from the album cover provided by SMTC. Beats send ripples through the ring, and the cover pulses with the bass.
- **Sonic Topography** opens with Rhythm Ridge, a landscape of audio-driven peaks, beat ripples and meteor particles. It runs on a dedicated D3D12 + ComputeSharp render thread and supports SDR and HDR10.
- **Sonic community packages** can replace the terrain with a custom surface or a particle scene, or add layers to a scene. Open the folder under **Sonic Topography → Community plugins** and copy in one complete [sample folder](doc/SonicModeSamples/). Pick a scene under **Scene** or add an effect under **Layers**. Selected plugins reload automatically, so only install code you trust. See the [installation and authoring guide](doc/SonicModeGuide.md) in Chinese.
- **Folia** is a D3D12 lyric stage with 18 lyric modes, 5 animated backgrounds and 5 cover filters. It offers cover-derived palettes, preset themes, keyword colors and separate controls for stage font, scale and weight. Fume's geometric background and Diorama's progressive lyric color are enabled by default.
- **Wenflash** is the default lyric mode for new windows. Words appear in time with the vocals, with optional black-and-white inversion and animated letterboxing. Existing windows keep their selected mode.
- **Overprint** wraps lyrics around a curve, flips them into view or sends them toward the camera. Colored outlines spread from an accented word as the camera moves in, then pulls back to frame the full line.
- Folia shows settings for the selected lyric mode. Each window has its own audio response preset and camera motion setting for Tempera, Sonnet and Overprint. New windows enable Sonnet's film and lens post-processing and Diorama's active word drift by default.
- **Rayscape** is a dedicated hardware path-tracing effect. The convenience store, gas station, Kowloon bar, ocean cruise and Night Shift display synced lyrics in a widget or as wallpaper on the selected monitor.

### Live wallpaper and the Wallpaper Engine Workshop

Open **Settings → Live wallpaper** and choose a local video, or expand **Wallpaper Engine Workshop** to search downloaded items by title or Workshop ID. Switch to wallpaper to place the result behind the desktop icons. To keep the entire image visible, turn on **Playback → Fit entire picture**.

- Opening the page scans your Steam libraries for `steamapps/workshop/content/431960` and Wallpaper Engine’s `projects/myprojects`, `backup` and `defaultprojects` folders. Rescan after adding subscriptions or choose a `project.json` from another location.
- **Video** plays the original file on a muted loop using Windows codecs. The playlist preloads the next pass to reduce pauses at the loop point. The transition also depends on the source frames, encoding and decoder.
- **Scene (experimental)** uses LightRhymes’ own C# loader and D3D12 renderer. It supports 2D layers and selected 3D scenes with perspective cameras, camera paths, camera shake, rigid models, lighting and reflections. Models, images and particle sprites can occlude one another depending on the depth settings of their materials.
- **Dynamic shadows** work with selected rigid models. The project must enable shadow casting on both the light and the model, and the receiving material must have lighting and shadow reception enabled. Spotlights, directional lights and point lights share a budget of six shadow map faces. Translucent shadows approximate light transmission through the four nearest layers to the light. Denser overlaps may cast lighter shadows.
- **Framing** can use the first image layer’s unscaled dimensions to size the canvas in supported projects. Transparent areas show the project background by default. **Fit entire picture** keeps the bars outside the canvas black. Some camera-relative flares shrink and dim when obscured.
- **Embedded video** plays on a muted loop in compatible scenes with a single full-frame MP4. In layered scenes, selected H.264 clips inside the project package can serve as muted image textures with transforms and effects. The previous frame can remain visible while the decoder catches up.
- **Play scene sounds** is off by default. Load a Scene with a recognized separate audio track, expand **Playback**, lower the volume and turn on the switch to listen. Volume ranges from 0 to 100% and defaults to 100%. Setting it to 0% or turning the switch off stops output. Each window keeps its own switch and volume settings across projects. Applying a scene preset leaves both unchanged.
- **Audio support** covers selected WAV, FLAC, Ogg and MP3 files, subject to local codec availability. Tracks can play once, loop or play at random intervals. Some animations and scripts can change the volume. Mixing is stereo, without spatial attenuation. Video audio stays muted.
- **Images and materials** support nested transforms, tilting, selected template clones and 2D skeletal animation, including some dense keyframe tracks and per-bone opacity. Two compatible animated sprite sheets can stream at once. Some groups render child images and particles onto a transparent canvas before applying masks and effects to the group.
- **Effects** include water, foliage, light rays, shine, pulses and selected perspective, dot pattern and CRT effects. Some masks can sample a background drawn earlier in the same frame. The edges of fine dot patterns may look different when rotated. Selected custom materials work on original images and clones. Bloom follows the project's standard or HDR settings. Brightness and halo size may differ from the original. HDR bloom leaves the display's HDR mode unchanged.
- **Particles** include selected sprite, trail, `Rope` and `RopeTrail` configurations with perspective projection, screen-facing, fixed and upright orientations, and world-space motion. Some child emitters can remain attached, follow a particle, or trigger on birth or death. Scripts can change emission and simulation speed independently. Changes to size and color affect new particles only. Some emitters, vortices and turbulence effects respond to the spectrum with approximate gain. Each scene can draw up to 4,096 particle instances per frame. Drawing both a sprite and its trail takes two slots. Some long-lived star fields can retain additional points outside the view. If a project omits a required noise, cloud or particle texture, the app checks your local Wallpaper Engine installation for a read-only copy.
- **Refraction** lets selected sprite and trail materials sample the layers already drawn. Each scene supports up to eight refractive emitters, which share a budget with image background blending. Ropes follow the layer order.
- **Scene properties** let you adjust supported switches, sliders, colors, choices and text. Each window saves its own settings per project. You can restore the defaults. Some changes reload the scene. Project files stay untouched.
- **SceneScript** runs project scripts in a restricted process. Simple expressions can also run locally. Supported features include selected cross-layer controls, camera switching, light and material parameters, video texture playback, vector and matrix operations, property animations and timeline events. Scripts can look up layers by ID, list direct children and control pointer hit testing. Selected drag and sprite click scripts also work. Supported property animations that start paused use their first keyframe. Tweens can notify scripts when they finish or are cancelled. Script storage lasts only for the current session. Scripts have no direct file or network access. If the isolated process is unavailable, the app keeps supported local expressions and saved values.
- **Text** supports selected clocks and dates, dynamic font sizes, line wrapping and ellipses. LightRhymes reads supported project and built-in fonts in an isolated process without installing them. Text created by scripts can reuse preloaded project fonts. Missing glyphs can use system fonts. Complex scripts and bidirectional text may lay out differently. Static labels can contain up to 1,024 UTF-16 code units. Each scripted value is limited to 256. Selected text layers support color channel shifts, blur, drop shadows, tint, fisheye and VHS effects.
- Active scenes can request **media information** on demand. Some scenes can show current or previous cover art from Windows media sessions (SMTC). You may need to enable the project's music player first. Scripts can receive playback state, title, artist, album, progress and cover colors. The cover pixels stay outside the script process.
- **Spectrum and pointer input** are available on demand. Materials and scripts can use 16, 32 or 64 stereo bands. LightRhymes estimates the spectrum from its own analyzer’s peak values, so the position, height and motion of audio bars may differ from the original. The scene sound switch controls output only. Scripts can request pointer coordinates within the rendering area. Coordinates are processed locally and never saved or uploaded. Only unlocked widgets receive left mouse button events.
- **Material effects** include selected spectrum bars, oscilloscopes, dot patterns, lens flares and pointer-controlled X-ray effects.
- **Resource allocation** is automatic. LightRhymes tries to keep more layers and effects when hardware allows. The extra budget requires at most 8,294,400 pixels (4K) each for rendering and output, at least 8 GiB of dedicated video memory, sufficient GPU parallelism and enough free video memory. Loading additional layers also requires spare system memory. Only one window per GPU can use the extra budget at a time. Other windows keep the base budget.
- **Compatibility** excludes nested projects, full 3D skeletal animation, volumetric lighting and some script APIs. Each scene retains a 192 MiB texture limit. Under resource limits, the renderer may fall back to a base image, reduce particle density or depth samples, or skip effects or layers.
- The **gallery** reads project metadata when scanning. “Partial” flags a known limitation, and the scene may still look fine. “Loaded” only confirms that the project was read successfully. Select the card again to retry after updating the project.
- **Test coverage** includes all 146 Scene projects in the local library. LightRhymes rendered 145 offscreen at three resolutions and decoded one as a muted video. With projects loaded one at a time on the test GPU, the extra budget restored six layers across five projects. Two projects still lacked one layer each. Across the three resolutions, 15 projects used approximations, switched to fallback effects or omitted some draws.
- **Dynamic tests** ran scripts in an isolated process for 39 projects and used local evaluation for eight. A separate test used synthetic pointer input to check clicks, hover and effect toggles in a complete scene.
- **Test conditions** included project fonts and synthetic inputs. A separate test routed audio tracks to an in-memory output. Other GPUs or multiple windows may yield different results. Visual accuracy against the original renderer, playback quality and HDR appearance on a display remain unverified. See the [compatibility and verification notes](doc/design/wallpaper-scene-compatibility.md) (in Chinese).
- The gallery lists only Video and Scene projects. LightRhymes does not run Web or application projects. Preview images are used only as thumbnails. Wallpaper Engine can stay closed. Each window remembers a video or `project.json` path. Exporting a preset prompts you before including that local path. Keep the media separately and choose a new path if you move the files or unsubscribe.

### Hardware path tracing in Rayscape

- **Community scenes** can be built from scratch in Blender. Open the folder under **Rayscape → Community scenes**, copy the entire [Observatory package](doc/RayscapeSceneSamples/community.lightrhymes.observatory/) into it and select the new scene. Creators can install the [single-file add-on](Build/RayscapeBlender/rayscape_export.py) and edit [Observatory.blend](doc/RayscapeSceneSamples/Observatory.blend). See the [Blender tutorial](doc/RayscapeBlender.md) and [package and scripting reference](doc/RayscapeSceneGuide.md) in Chinese.
- **Hardware requirements** are DXR Tier 1.0 and Shader Model 6.3. Devices with DXR 1.1 and Shader Model 6.5 can use inline ray queries. Settings reports hardware support and the active denoising and reconstruction modes.
- Select **Night Shift** under **Rayscape → Scene** or in the tray menu. Words lift as they are sung, with accents in a contrasting color and reflections in shallow puddles. The rail bridge displays 19 frequency bands, grouped peaks and the overall level. Enable slow camera motion for a street-level view of the noodle shop, battery exchange and delivery van.
- **Choose by song** keeps the original four scenes and song assignments. All five scenes have been rebuilt with richer props, vehicles, lighting and distant details. Street scenes feature moving vehicles, emissive signs, puddles and glass reflections. The cruise ship moves with the waves, displays lyrics on its deck screens, lights cabin windows one by one across both sides in response to the audio spectrum and raises foam at the bow. Rain, roof drips, splashes and snow catch scene lights and vehicle headlights. See the [scene asset notes](External/Folia/Machi/README.md).
- **Time of day and weather** offer device-clock, four-minute day–night and fixed-time modes, with clear skies, rain, snow and fog. The Sun and Moon follow separate tracks based on the device date. **Use precise location** under **General → Advanced** is off by default. When enabled, dynamic time modes can use Windows coordinates, held in memory. Otherwise the scene uses 30° N and the central meridian of the system's standard time zone.
- **Denoising** defaults to Auto, which tries DLSS Ray Reconstruction, NRD REBLUR and NRD RELAX in that order. You can select each denoiser individually or turn denoising off. Existing manual NRD selections keep using RELAX.
- **SHaRC radiance caching** is enabled by default and has its own switch. On supported GPUs it reuses indirect lighting for multi-bounce paths and uses about 40 MiB of additional video memory.
- **Separate quality settings** are enabled by default at **67% render scale**. With NRD or no denoising, anti-aliasing automatically selects DLSS, FSR 3.1 or XeSS according to GPU support, with FXAA as a fallback. Saved choices take precedence.
- **Frame generation** is available in Rayscape as experimental DLSS Frame Generation, off by default, with a preferred **2×–6×** multiplier (2× by default). It requires an RTX 40 series or newer GPU and lowers the multiplier when the device supports less. When enabled, the Refresh Rate target in General includes generated frames. Generation pauses while paused, in wallpaper mode or while resizing. The debug overlay reports real and generated frame rates separately.
- **Lens and sampling controls** offer 28–105 mm focal length (55 mm by default, derived from a 35 mm full-frame diagonal field of view across portrait, landscape and any window aspect ratio), **camera style** (Cinematic / Classic; switching resets temporal history), **blur strength** from 0% to 200% (100% by default, retained while depth of field is off), 1–16 samples per pixel (1 by default) and a maximum of 1–32 bounces (4 by default). Dispersion, depth of field and bloom have individual toggles. Each scene starts with its first DXR frame, with a loading indicator if preparation takes longer. Portrait and narrow windows frame signs, lyric boards and spectrum displays to stay centered and fully visible.

### Lyrics matching and GPU glyphs

- Under **General → Lyrics source**, you can turn off online matching, toggle translations, choose a source, import text lyrics and adjust timing in 0.1-second steps. Clearing the cache keeps your per-window track choices and timing corrections. **Automatically separate lyric translations** in General is on by default and follows your system language to split mixed original and translated lines in lyrics you import or select and in player local files or database lyrics; automatic online results and cache stay unchanged.

- Song metadata comes from SMTC. For Sincerus sessions, LightRhymes reads lyrics in the player's configured order using read-only access, then checks its cache or online providers as allowed. Online sources are QQ Music word timings, Kugou word timings, NetEase Music line timings and LRCLIB. Supported formats include KRC, QRC, LRC and TTML, with translations and the player's configured timing offset.
- **General → Lyrics source** offers a retry button. Once lyrics are ready, the line below the card identifies Sincerus, the LightRhymes cache or an online match. The online cache is enabled by default and stores successful matches only. Set its folder under **General → Lyrics cache** for each window.
- Aurora Ring and Sonic Topography can show synced subtitles along the bottom. General settings offer a separate subtitle font and 12–48 px size. Folia's stage has its own 50–200% font scale and 100–900 font weight.
- GPU glyphs use half-precision MTSDF with edge correction and Gaussian shadows. Atlases are reused across songs, with background CPU generation when needed. Folia prepares each song's layout and animation in C# and switches to the new scene when it is ready.

### Anti-aliasing and temporal reconstruction

- D3D12 effects share **1–100% render scale** and common quality settings. Anti-aliasing options include Off, FXAA 3.11, SMAA 1x, XeSS, FSR 3.1 and DLSS, with J / K / L / M presets for DLSS. Initialization failures can fall back to FXAA while keeping the saved choice.
- The shared output pipeline handles SDR / HDR10 brightness mapping, PQ / sRGB encoding and dithering. Rayscape feeds the output pipeline from its own path-tracing denoising and reconstruction passes.
- The build precompiles built-in HLSL. **General → Shader management** can clear and rebuild the cache, which the render thread reloads at a safe boundary.

### HDR10 output and display detection

- White point ranges from 80 to 1,000 nits and peak brightness from 80 to 4,000 nits. The app detects the window's display and falls back to SDR on displays without HDR.
- User intent (the toggle) and actual output (HdrStatus) are tracked separately; the Settings page reports the current HDR10 / SDR / Unavailable / Failed state directly.

### Multiple windows, wallpaper and tray

- Open **Settings** from the tray and use **Manage windows** to create, rename, show, hide or close visualizer windows. Each window saves its effect, quality, placement and appearance. You can also choose its display, switch between widget and wallpaper, or change its lock state.
- Wallpaper renders behind the icons on the target display, with one wallpaper window per display. A window can fall back to widget mode if its display disconnects and resume wallpaper when it reconnects. Rendering pauses when a maximized or fullscreen window on the same display fully covers the wallpaper.
- Each window’s tray menu lets you switch effects, enter or leave wallpaper mode, and lock or unlock the widget. Clicks pass through locked widgets.

### Settings and diagnostics

- Choose your first scene and online lyrics preference at first launch. Use the tray to pause or resume all windows and toggle energy saver.
- Open **Global shortcuts** from the tray or the Settings sidebar. Shortcuts are off by default. Once enabled, hold **Ctrl+Alt+Shift** and press **P** to pause or resume all windows, **W** to toggle wallpaper mode, **E** to toggle energy saver, **S** to open Settings, or **← / →** for the previous or next effect. Wallpaper and effect changes apply to the last active visualizer. You can reassign or clear individual shortcuts and restore all defaults.
- Hover at the top of a widget to reveal controls. Press **Ctrl+,** for settings, **Ctrl+←/→** to switch effects, **L** to lock, **F** to toggle full screen or **Esc** to exit full screen. Use the tray to unlock a widget or leave wallpaper mode.
- **General → Scene presets** lets you save, import, export and apply a scene to another window. Under **Manage windows → More**, duplicate the selection or restore the last removed window as a widget.
- **About** links to the [website](https://johnwikix.github.io/sincerus-lightrhymes/lightrhymes), [user guide](https://johnwikix.github.io/sincerus-lightrhymes/guide/lightrhymes) and [FAQ](https://johnwikix.github.io/sincerus-lightrhymes/faq/lightrhymes). Refresh your Store license here or buy the app to support development if you don’t already own it.

- Select a window in the Settings sidebar and search beside its name. Tabs transition as a whole and keep your place in long lists. The interface supports Simplified Chinese, English, Spanish, French, German, Russian, Brazilian Portuguese and Japanese.
- General manages HDR, render scale, AA, vertical sync, lyrics, subtitles and precise location. The default frame limit is 60, with presets up to 240 and an unlimited option.
- The debug overlay reports real and generated frame rates, total submit rate, swap-chain wait, CPU and GPU timings, utilization, power, temperature, VRAM, render dimensions and the active reconstruction mode. Hardware telemetry supports NVIDIA (NVML), AMD (ADLX) and Intel (IGCL); CPU package power reads the Windows Energy Metering Interface and falls back to PDH energy counters when unavailable.

---

## Download & Install

<div align="center">

| Microsoft Store (Recommended) | Manual Install |
| :---: | :---: |
| <a href="https://apps.microsoft.com/detail/9PL2DSHJ79W7?hl=en-us&gl=US"><picture><source media="(prefers-color-scheme: dark)" srcset="https://get.microsoft.com/images/en-us%20dark.svg"><img src="https://get.microsoft.com/images/en-us%20light.svg" width="200" alt="Get LightRhymes from Microsoft Store"></picture></a><br>[LightRhymes · Microsoft Store](https://apps.microsoft.com/detail/9PL2DSHJ79W7?hl=en-us&gl=US) | **Build from source (Release NativeAOT):** see [Contribute & Build](#contribute--build) below |

The Store build ships as MSIX and updates through Microsoft Store. The project manifest sets a minimum of Windows 10 1809 (10.0.17763.0), x64 only. Rayscape also requires DXR-capable hardware.

</div>

### Pricing & Support

**How LightRhymes is distributed is about to change: the Microsoft Store listing will add a paid option.**

- **The free trial has no time limit.** It is not a promotion and will not expire.
- **The trial is identical to the paid edition.** Same features, same image quality, same HDR and wallpaper capabilities, same update cadence — no watermark, no time limit, no feature gating, no quality reduction.
- **Paying only supports the author.** The Store price funds continued development and maintenance. It does not unlock anything extra: pay if you want to support the project, or choose the trial and use it normally. Both are the same app.
- **Building from source is unaffected.** Self-built versions under AGPL-3.0 are not subject to Store pricing.

<div align="center">

**[Changelog](doc/Changelog.md) · [Design & verification](doc/design/) · [License](LICENSE.txt)**

</div>

---

## Demonstration

A new window opens as a 720×720 widget, fitted to the target display's work area. Switch to wallpaper mode from Manage windows or the window's tray menu.

These full 1920×1080 frames come from OBS recordings of LightRhymes. HDR footage was tone-mapped to SDR for web display.

### Rayscape · DXR path tracing

#### Ocean Cruise

![The cruise ship sails through a clear sunset with lyrics on its deck screen](doc/pic/rayscape-cruise.jpg)

#### Convenience Store

![Rain, wet street reflections, lit signs, and synchronized lyrics at the convenience store](doc/pic/rayscape-convenience-store.jpg)

#### Gas Station

![The gas station at dusk with cars, a wet forecourt, and illuminated signs](doc/pic/rayscape-gas-station.jpg)

#### Kowloon Bar

![The Kowloon bar street with neon lighting and synchronized lyrics](doc/pic/rayscape-kowloon-bar.jpg)

### Folia · Lyric stages

#### Diorama

![Diorama highlights individual words among floating shapes](doc/pic/folia-diorama.jpg)

#### Fume

![Fume drifts lyrics across a geometric backdrop](doc/pic/folia-fume.jpg)

#### Sonnet

![Sonnet arranges glowing lyrics on a circular stage with animated guides](doc/pic/folia-sonnet.jpg)

#### Nebbia

![Handwritten lyrics appear through the mist in Nebbia](doc/pic/folia-nebbia.jpg)

#### Pendolo

![Pendolo displays lyrics beside a circular dial and orbital lines](doc/pic/folia-pendolo.jpg)

#### Hanabi

![Hanabi sets lyrics and light trails inside a filmstrip frame](doc/pic/folia-hanabi.jpg)

### Audio visualization and window management

#### Sonic Topography

![Sonic Topography renders a purple terrain with bright audio-driven waves](doc/pic/sonic-topography.jpg)

#### Aurora Ring

![Aurora Ring displays a circular spectrum, album art, and synchronized subtitles](doc/pic/aurora-ring.jpg)

#### Manage windows

![The current window management page shows two visualizer windows and the widget and wallpaper controls](doc/pic/window-management.jpg)

---

## Community

Community plugins live under `LightRhymes\Plugins` in Documents. Copy the complete package folder into the matching subfolder. You can open that subfolder directly from the effect's settings.

| Subfolder | Package type | Authoring guides |
| --- | --- | --- |
| `FoliaModes` | Folia lyric modes | [Mode API and samples](doc/FoliaModePluginGuide.md) |
| `SonicModes` | Sonic Topography scenes and layers | [HLSL and scripting guide](doc/SonicModeGuide.md) (Chinese) · [Five standalone samples](doc/SonicModeSamples/) |
| `RayscapeScenes` | Rayscape DXR scenes | [Blender tutorial](doc/RayscapeBlender.md) · [Scene format](doc/RayscapeSceneGuide.md) (Chinese) |

Project verification defaults to static checks, builds and offscreen probes. Users perform on-device checks for display, interaction, audio devices and wallpaper. [Verification scope](AGENTS.md) · [Verification records](doc/verification/README.md)

Report issues or feedback:

- GitHub: [Johnwikix/LightRhymes](https://github.com/Johnwikix/LightRhymes)
- Mirror (linked from the [Settings page](View/WindowSettingsPage.xaml)): [Gitee](https://gitee.com/people_1/win-ex-spectrum-test)

---

## Contribute & Build

### Development environment

- Windows 10 1809 (10.0.17763.0) or newer, **x64 only**
- .NET 11 SDK. The application targets `net11.0-windows10.0.26100.0`.
- Visual Studio 2026 with the Windows App SDK and C++ workloads (building the native bridge additionally requires the VS 2026 C++ x64 toolset v145 and the Windows SDK)
- PowerShell 7

### Debug build

```powershell
dotnet build WinExSpectrumTest.csproj -c Debug -r win-x64 -p:Platform=x64 -p:WindowsPackageType=None -p:PublishAot=false
```

### Release NativeAOT publish

```powershell
dotnet publish WinExSpectrumTest.csproj -c Release -r win-x64 -p:Platform=x64 `
    -o .\bin\publish\win-x64 `
    -p:PublishAot=true -p:PublishTrimmed=true -p:PublishReadyToRun=false `
    -p:WindowsPackageType=None -p:AppxPackage=false `
    -p:GenerateAppxPackageOnBuild=false -p:EnableMsixTooling=false `
    -p:AppxPackageSigningEnabled=false
```

The command publishes a self-contained build that runs from `bin/publish/win-x64/Spectrum.exe`. The output includes the native reconstruction bridge, vendor SDK runtimes and licenses, the msdfgen glyph helper, and precompiled shaders under `ShaderCache/`.

- Reuse an already built bridge: `-p:SkipReconstructionNativeBuild=true`
- Spatial-AA-only variant: `-p:EnableVendorReconstruction=false` (start from a clean output directory)

### Verify vendor SDKs and build the native bridge

```powershell
./External/Upscalers/Restore.ps1 -VerifyOnly
./Native/Reconstruction/Build.ps1
```

`-VerifyOnly` checks the vendored SDK files against their SHA-256 hashes. Run `Restore.ps1` without arguments to recover missing files from the pinned upstream commits.

### Repository conventions (see `AGENTS.md`)

- Touches to the render thread, audio pipeline, settings system or localization require re-running the corresponding offscreen probe or a Release NativeAOT publish.
- Every functional change adds a top entry in [`doc/Changelog.md`](doc/Changelog.md).
- The default code-quality and review standards are listed in the closing section of [`AGENTS.md`](AGENTS.md).

### Offscreen probes (separate projects, excluded from the main build)

```
doc/verification/
├─ AudioProbe.csproj            # NativeAOT WASAPI sample-rate fallback and capture cadence
├─ AuroraProbe/                 # Aurora stereo mirror / seam-difference regression
├─ AuroraRenderProbe/           # Aurora cover / text transition real-draw regression
├─ HdrProbe/                    # HDR / SR / spatial and temporal AA / Folia lyrics regression
├─ WallpaperOcclusionProbe/     # Fullscreen / maximized occlusion regression
└─ desktop.ps1, ui-test.ps1,
   wallpaper-*.ps1              # Desktop / state / wallpaper / tray regression scripts
```

See [`doc/verification/README.md`](doc/verification/README.md) and [`doc/design/gpu-effects-quality-aa.md`](doc/design/gpu-effects-quality-aa.md) for details.

---

## License & Credits

This project is open-source under the **[GNU AGPL-3.0 License](LICENSE.txt)**. Folia’s lyric modes, animated backgrounds, shot planning and palette algorithms are adapted from [folia-major](https://github.com/chthollyphile/folia-major). Its Wenflash mode additionally adapts [Zilux2](https://github.com/KaFuuChino2006/Zilux2): setting defaults, cover colors, emphasis words and shared artwork are used under MIT (see `External/Folia/Zilux2-LICENSE.txt`), while the layout, timing, camera and decoration implementations adapt its AGPL-3.0 front-end sources. The application prepares plans in C# when the song, font or viewport changes. The D3D12 renderer consumes these plans and runs HLSL each frame. Distributing or network-serving a modified version requires providing the corresponding complete source under AGPL-3.0.

The asset provenance notes list the generators for the Hanabi catalog, Nebbia icons, Wenflash artwork and Machi scenes, along with the frozen baseline for pixel comparisons. [Folia provenance](External/Folia/NOTICE.md)

### References & Inspiration

The source repository retains upstream scripts for synchronization and regression comparisons. Spectrum implements the D3D12 renderers, MTSDF glyph pipeline, HDR output, SMTC and lyric adapters, Rayscape DXR backend and NRD / DLSS Ray Reconstruction integration. The land scenes build on the original Machi framing, signs and weather parameters. The [scene asset notes](External/Folia/Machi/README.md) cover the expanded sets and ocean cruise.

| Project | Use |
| --- | --- |
| [BetterLyrics](https://github.com/jayfunc/BetterLyrics) | Early inspiration for SMTC text and cover reading |
| [Sincerus](https://github.com/Johnwikix/original-sound-hq-player) | Custom title bar, click-through lock, adaptive lyric colors, `AnimatedTextBlock` animations, desktop wallpaper host and read-only lyric integration |
| [folia-major](https://github.com/chthollyphile/folia-major) | Folia lyric modes, animated backgrounds, shot planning, palettes and artwork (GNU AGPL-3.0) |
| [Zilux2](https://github.com/KaFuuChino2006/Zilux2) | Wenflash setting defaults, cover colors, emphasis words and shared artwork (MIT); its layout, timing, hashing, camera, decoration and matte implementations adapt the `lumiere-folia` front end (AGPL-3.0) |
| [Paper Shaders](https://github.com/paper-design/shaders) | Origin of the Paper background GLSL (shipped with folia-major, Apache-2.0) |
| [Lyricify-Lyrics-Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) | Lyric parsing, word timings and QQ / NetEase search (Apache-2.0) |
| [msdfgen](https://github.com/Chlumsky/msdfgen) | Glyph MTSDF distance-field generation (MIT) |
| [Earcut](https://github.com/mapbox/earcut) | Polygon triangulation ported to C# for Tempera and Sonnet (ISC) |
| [ComputeSharp](https://github.com/Sergio0694/ComputeSharp) | D3D12 compute shader integration |
| [Intel XeSS](https://github.com/intel/xess) / [AMD FidelityFX SDK](https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK) / [NVIDIA NGX DLSS](https://github.com/NVIDIA/DLSS) | Temporal reconstruction: XeSS, FSR 3.1, DLSS / DLAA, with DLSS J / K / L / M presets |
| [SMAA 1x](https://github.com/iryoku/smaa) | Spatial anti-aliasing |
| [FXAA 3.11](https://download.nvidia.com/developer/tools/SDK/10.5/FXAA_WhitePaper.pdf) | Brightness-mapped edge cleanup |

Vendored SDKs under `External/` and other third-party resources retain their original terms. The `Licenses/` directory collects the license texts that ship with the published output, and [`External/Folia/NOTICE.md`](External/Folia/NOTICE.md) keeps the provenance and license notes in sync. `External/Upscalers/README.md` lists the pinned upstream commits and SHA-256 for XeSS / FSR / DLSS; distributors must satisfy each SDK's trademark / attribution / end-user license / commercial-release requirements. Keeping the files in this tree does not itself complete those requirements.

---

<div align="center">

<sub>This project is open-source under the GNU AGPL-3.0 License. All third-party resources belong to their respective owners.</sub>
<br>
<sub>On-machine display / interaction tests are performed by the user; builds and offscreen verification live under `doc/verification/`.</sub>

</div>
