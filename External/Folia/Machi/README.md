# Machi scene assets

The three towns’ central sets, framing points, sign artwork and original light fixtures come from Folia Major [847bb51dd80316b4d94461d9d838db50d31da2c8](https://github.com/chthollyphile/folia-major/tree/847bb51dd80316b4d94461d9d838db50d31da2c8/src/components/visualizer/machi). The offline export preserves the central roof boundaries, drainage and wind. The upstream AGPL-3.0 license is in [../LICENSE](../LICENSE). Geometry selection uses the fixed seed 20261119. Live text and actor timings use Spectrum's song metadata and glyph atlas.

Spectrum's Blender sources in `Build/FoliaMachi` add the surrounding streets and buildings, their light fixtures, the central service equipment and the replacement vehicles. The service station contains two taxis, a parked sedan, a passing car and the advertising truck. The exporter also supports the upstream kei pickup variant. Kowloon has two scooters. Its mid-distance walk-ups, market workshops and service alleys continue the lanes of the original set.

The convenience-store and service-station traffic follows the same lanes in the raster preview and the path tracer. The route endpoints lie 100 m from the center, inside covered road sections spanning 54–128 m. Both openings are beyond headlight range when a vehicle enters or leaves the scene. The path tracer uses the same active interval for the vehicle body, axles, shadows, reflections and headlights. The type 5 chassis is followed by two type 9 wheel ranges. Each range stores the axle pivot in baked coordinates and the rolling radius in metres in `Axis.Z`. Positive travel rotates the wheel by minus the travelled distance divided by that radius around the local Z axis. The chassis transform then places it in the selected lane. Each brake caliper stays with the body. Parked tyres retain their compressed contact patches.

The convenience store incorporates props from the original RainyCorner scene in the companion DXRDemo workspace, revision `7e3b814778133ebf86876e6a281062e0908b41cb`, source `Samples/RainyCorner/RainyCorner.blend`. The selector verifies SHA-256 `c5855948c62434784deb3c7bf817a6ade98f81815093b79b00b0862ef4f4e01b`. It exports the selected parts at full mesh resolution, fits them to the upstream prop positions and applies the upstream palette. Folia supplies the container structures, product layout and animation timing. The condenser housing locates the rebuilt fan shroud, rotating blades and guard.

| Donor parts | Source triangles selected | Exported triangles per source prop | Placed instances |
| --- | ---: | ---: | ---: |
| Vending machine | 124,346 | 124,346 | 2 |
| Shelf | 864 | 864 | 2 |
| Refrigerator rack | 108 | 108 | 4 |
| Refrigerator handle | 108 | 108 | 5 |
| Counter and coffee machine | 2,868 | 2,868 | 1 |
| Air conditioning housing and grille | 18,048 | 18,048 | 4 |
| Bicycle | 76,808 | 76,808 | 1 |
| Street lamp | 604 | 604 | 1 |

Closed panes use 16 mm thickness for the former web glass planes. The RainyCorner vending glass already has thickness.

| Scene | Indexed vertices | Triangles | Sign atlas | Analytic lights | Actors | Brotli bytes |
| --- | ---: | ---: | --- | ---: | ---: | ---: |
| Convenience store | 2,543,074 | 2,166,479 | 2048 × 772 | 10 | 12 | 20,030,072 |
| Gas station | 1,577,602 | 1,715,472 | 2048 × 1368 | 7 | 6 | 14,927,117 |
| Kowloon | 1,578,003 | 1,399,214 | 2048 × 764 | 6 | 1 | 10,908,752 |
| Ocean cruise | 2,883,289 | 4,041,895 | 2048 × 252 | 0 | 5 | 27,342,445 |
| Night Shift | 1,466,826 | 1,260,315 | 1 × 1 | 20 | 3 | 10,362,935 |

Night Shift is an original Blender scene built by `Build/FoliaMachi/cyberpunk.py`. The street in `night_market.py` runs under the twin arches, overhead equipment and platform of `tidegate.py`. The static set has 1,189,303 triangles. The extractor, train and two curved text strips use 872, 70,012 and 128 triangles respectively. The loader adds no geometry. Material 8 uses the live lyric texture and a cutout hit test for both text bands. The loader sets the auxiliary V tag to 6 for these strips. Material 22 uses the asphalt tile and localized wet-road reflections. The Sign resource remains a single transparent pixel. The material arrays are shared with the four other scenes.

The three carriages share one moving actor. Each has ten 18 mm side panes in open window and door bays. Two raked windscreens complete the 32 closed glass meshes. Thirty one-sided ceiling panels illuminate the seats, poles and straps. These panels store their linear RGB radiance in the three binary16 fields of material 11. The parked taxi uses separate glazing, seats, an interior light and rear lights. Deep visors shield the distant road lamps from the camera behind the lyric strip.

Material 23 stores phase in U and the spectrum band plus one in the packed overlay U field. Zero means no individual band is assigned. Overlay V selects fixed lights (0), the five rows of the rail bridge display (1–5), four five-row peak meters (6–25), the seven steps of the loudness meter (26–32), the noodle shop (33) and the battery exchange (34). All three vertices of a triangle share the same band and tag.

The cruise water uses 2,162,688 triangles. The central 512 × 512 cells measure 0.055 scene units per side. Beyond the central patch, 400 concentric square rings of 2,048 vertices extend to ±188 scene units. Ocean UV.x encodes the local sampling interval divided by 64 so the displacement shader can filter wavelengths at each vertex.

The compute pass and weather pass share the wave field in `MachiSeaSurface.hlsl`. The spray starts at the displaced bow crest at the instant each droplet leaves the sea. Its trajectory uses the same gravity and ship velocity as the waves. The depth test uses the reconstructed water and hull. Rain and spray have independent lifetimes.

The cruise windows use material 19 and the same linear emission channels as material 11. In the final two bytes of the packed vertex, the low 9 bits identify the physical window and the upper 7 bits hold its spectrum cell. Along each side, `1 + deck * 19 + column` runs from the bottom deck upward and from stern to bow. At either end, `96 + deck * 4 + column` represents four wide frequency bands from left to right as seen from outside. Windows outside these banks store zero in the upper bits. All emitting surfaces in a window share its packed value.

The six buoy instances are generated when loading the cruise scene. They use world-space anchors outside the ship's swept route and reuse the actor transforms for wave motion, inter-frame motion vectors and ray-traced occlusion. The displacement pass writes foam coverage to the ocean vertices alongside the existing wake displacement and normals.

The table lists packed geometry. Including the spectrum displays and buoys, the loaded scenes have 2,166,486, 1,715,484, 1,399,226, 4,234,243 and 1,260,315 triangles respectively. Light counts in the table describe the beam records in the file. Emissive geometry, the sun, the moon and headlamps identified at load time are counted separately.

The Blender sources share geometry builders in `fabrication.py`. The street sets use `districts.py` for their skyline, `pavement.py` for the ground and `frontages.py` for the close façades. The shop interiors and equipment in `shops.py` sit behind the corner store gantry, the service bay in `roadside.py` and the market stalls in `dai_pai_dong.py`. The artist name at the convenience store uses a lightbox fixed to the outside of the parapet, above the title fascia. The animated taxi signs and the lyric truck have separate sightlines. The cruise ship carries a glazed observation lounge with the lyric display and translation strip integrated into its front wall.

All five sets are unoccupied. The cruise ship sails on the open ocean. The horizon and water reflections use the same sky without distant land or shoreline lights. The funnel plaques sit on four mounting brackets below the swept fins.

Kowloon's seven panes below the spectrum display form a level meter. The loader assigns them material 21 and stores the left-to-right segment index in the fourth color channel. All seven use the same dark glass and light up in order with the combined power of the 19 spectrum bands.

This pass prioritizes appearance and has no fixed triangle budget. The packer validates triangle completeness and section lengths. The loader checks byte-addressable buffer sizes including generated geometry. Street luminaires, occupied windows, under-awning diffusers and vehicle lights contribute through emissive mesh triangles.

Ceiling strips, pole lamps and the Kowloon stall bulb emit from their actual mesh surfaces. The exporter integrates the matched Folia point or spot light over its solid angle and distributes its flux across the emitting area. A one-sided Lambertian fixture with area A and flux Φ has radiance Φ/(πA). The convenience store street lamp preserves the Blender spectrum and matches the luminance-weighted flux of the Folia spotlight. The vending LEDs keep their Blender linear emission, approximately (34.56, 41.76, 48). Indirect paths through the storefront supply the window spill. These are scene-relative light levels. Untextured HDR emitters store three independent linear binary16 channels in the UV slots of material 11, alongside an independent sRGB base color.

The convenience store pairs coral and cyan awning strips with mint door lights and amber sidelights. The gas station uses ice-blue canopy and column lights, amber at the pumps and rose-pink motel neon. Indigo and ruby lights flank the Kowloon bar, and a golden downlight illuminates the stall counter. Each scene's paint colors and static sign colors are baked during export. The live lyrics have a separate glyph atlas.

Selected neighboring shops carry those colors beyond the main facades. The convenience store's neighbors have glazed shopfronts and enamel awnings. The motel and roadside workshops have colored fascias and reception windows. In Kowloon, lit signs distinguish the ground-floor shops from the apartment windows above.

The background towers and apartments around the convenience store, gas station and Kowloon market share opaque, low-roughness panes from `city_blocks.py`. The tint and specular response stay on the visible face, including the parts backed by blinds. Lit rooms add a separate emission term so reflections remain visible even when the room lights are on. The window finishes are local to the façades so other props can still use the original lamp colors.

In these three scenes, `glazing` writes the packed roughness and metalness byte `0x1e`. Unlit panes (material 0) use the general glossy finish path. Lit panes (material 11) use the exact byte as a tag to distinguish them from other emitters. Keep the tag in sync with the mesh scan and `MachiTrace.hlsl` when changing the finish.

All scenes, including community packages, share the same sky reflection path. The mesh scan enables a 512 × 128 hemisphere (`ReflectionSky`) for glass, static water, glossy finishes, the ocean and wet ground. Its cloud field matches the main sky with a parallax correction at the middle of the cloud deck. Each frame normally updates one of four interleaved sets of texels. Lightning is applied at sample time. First-bounce specular rays sample the hemisphere only when they reach the sky. Transmission keeps its own path. On partially wet surfaces the shader computes the water fraction separately for each colour channel to preserve tinted substrate reflections.

For the cruise scene the hemisphere stores the signed change from the clear sky plus cloud coverage. Near and distant waves add that change to the analytic sky, preserving the horizon and moon halo. Only ocean scenes build the five additional mip levels for wave reflections integrated over a cone. Traced reflections use the sampled microfacet direction at level zero.

Each of the four outer rows has occupied rooms on both street-facing facades. Partially drawn curtains limit the emitting area of their warm and cool windows. Service windows and loading-bay lamps also light the opposite side of the near streets.

The Kowloon handcart keeps the original wooden body and handles. Its through axle connects both hubs to hangers beneath the bed. The exporter seats both tires and the rear parking foot on the finished alley pavement.

`forecourts.py` adds angled parking bays and a planted island across from the motel, and a produce pallet, drain and folding table in the market lane. The foreground props stay below 0.68 m to keep the displays visible from the street cameras. The two courts and the motel parking pockets use outdoor concrete (material 9). The painted guides use material 39. Both materials receive the rain film, puddles and ripples.

The market lane in Kowloon uses the continuous district ground. The drain inlets, foreground props and delivery shed share its elevation (`KOWLOON_GRADE` in `wide_streets.py`).

Printed textures supply diffuse color with zero emission. The motel arrow bulbs use material 12. Its first UV slot at vertex byte offset 18 stores the integer phase 0–3, and the sRGB color bytes store the upstream street-light palette. Both ray hits and sampled lights use the same scene time to switch between the upstream levels 0.18 and 1.9. The emitter distribution uses their time average of 1.04.

## Materials and lighting

The [source manifest](../../../Build/FoliaMachi/Assets/PolyHaven.json) lists the creators, original URLs and SHA-256 digests of 15 models and nine surface scans from [Poly Haven](https://polyhaven.com/license) (CC0). The hydrant, planters, tools, service trolley, crates, drain covers, safety gear and other props retain their mesh UVs. `SetDressing.npz` contains the Blender inputs. The project embeds two independently mipmapped BC7 arrays. `SetDressing.bc7` has 30 layers at 1024² with 9 levels. `Surfaces.bc7` has 18 layers at 2048² with 10 levels. Each pair packs sRGB reflectance with ambient occlusion, then OpenGL normal XY with roughness and metalness.

Materials 24–38 index the props. The ray tracer projects the ground and wall scans at their physical sizes. Asphalt uses three rotated samples with explicit gradients to conceal repeats. Wear on material 39 reveals the underlying asphalt. Sprayed clearcoat uses its own filtered microstructure and road deposits to avoid transferring the fasteners of metal sheets to vehicle panels.

Material 40 marks the printed cloth on the street banners. It reserves part of the diffuse response for light transmitted from the back. Light connections trace visibility from that side of the fold. The poles and rigid signs keep their original materials. Paper lanterns use piecewise radiance along the shade, with opaque wire bindings and less transmission near both collars.

The position of a shaped beam locates its diffuser. At scene load, `MachiDxrBackend.Apertures.cs` finds the connected emitting faces at that position and builds a triangle distribution proportional to their area. Headlamp lenses are tagged explicitly by `TownPacker` (material 11, overlay V = 65535). Each projector uses its emitting area, radiance and beam profile. The same surface and visibility test account for penumbrae in direct illumination and reflections. The sky disks have finite angular extent. Local fog samples up to 64 high-flux connected patches in addition to the beams.

Rain, snow, drips and impact splashes sample a two-metre lighting grid built from the emitting geometry and static analytic lights at scene load. Each cell keeps up to four music-driven patches and four other sources. At the convenience store and service station the moving car contributes its two active headlight beams separately, with the same pose, profile and range as the path tracer. At sea the grid follows the hull and uses 1.5 m cells along and up the ship. The fittings of each spectrum cabin share one outward-facing light at its balcony opening. The particles share the scene's spectrum, meter and neon emission functions, sky illumination and lightning envelope. DXR 1.1 tests the sky and the strongest nearby source against the existing geometry. The visibility estimate treats glazing as opaque and leaves a short gap at the source for recessed emitters. The DXR 1.0 fallback tests roof planes. These particles do not enter the acceleration structures. Bow spray retains its separate wave and whitewater shading.

Steam from the vents, street drains, wok and funnels uses four lighting samples along each plume. The Blender bake integrates the solid angle and visibility of the nearby steady emitters, including partial transmission through windows. The runtime combines their mean radiance and direction with daylight, sky and weather. Moving headlights and animated signage are outside this static approximation.

## Regeneration

The checked-in scans and Blender input are ready to use. To rebuild them, use Python with NumPy, Pillow and `ispc_texcomp==1.0.1`. The first command downloads missing inputs and checks their hashes. Omit `--download` for a populated offline cache. After changing the lighting geometry and packing the scenes, run the second command with the Python `brotli` package and Blender. It regenerates `Effects/Folia/FoliaMachi.SteamData.cs`.

```powershell
python Build/FoliaMachi/bake_materials.py .tools/machi-scans --download
python Build/FoliaMachi/bake_steam.py <blender.exe>
```

Rebuilding Night Shift requires Blender 5.2.4 LTS, .NET 10 or newer and the Windows Noto Sans SC font at C:/Windows/Fonts/NotoSansSC-VF.ttf. Blender converts the shop signs to mesh outlines. The application needs only the packed scene. The local Blender MCP tool runs the same script and exports the evaluated triangle counts alongside an editable scene. To reproduce the asset from the repository root with Blender in background mode, use the following commands.

```powershell
New-Item -ItemType Directory -Force .tools/night-shift
& <blender.exe> --background --factory-startup --disable-autoexec --python-exit-code 1 --python Build/FoliaMachi/cyberpunk.py -- .tools/night-shift/cyberpunk.machi .tools/night-shift/NightShift.blend
dotnet run --project Build/FoliaMachi/FoliaMachiAssets.csproj -c Release -- pack-cyberpunk .tools/night-shift/cyberpunk.machi
```

The MCH4 packer validates the static and animated index ranges. Only the Brotli asset is loaded at runtime.

### Towns and ocean cruise

Use the pinned Folia Major checkout with its dependencies installed, Blender 5.2.4 LTS, .NET 10 or newer and a Chromium executable. The town exporter uses Node.js 26 and the upstream Vite installation to load the upstream TypeScript scene factories. Run these commands from the Spectrum repository root.

```powershell
& <blender.exe> --background --disable-autoexec <RainyCorner.blend> --python Build/FoliaMachi/extract-rainy-corner.py -- .tools/rainy-corner-props.json
& <blender.exe> --background --factory-startup --python-exit-code 1 --python Build/FoliaMachi/author.py -- .tools/machi-models
dotnet run --project Build/FoliaMachi/FoliaMachiAssets.csproj -c Release -- sync-towns <folia-major-checkout> .tools/rainy-corner-props.json .tools/machi-models [chromium-executable]

# Ocean cruise
& <blender.exe> --background --factory-startup --python-exit-code 1 --python Build/FoliaMachi/cruise.py -- .tools/cruise-raw
dotnet run --project Build/FoliaMachi/FoliaMachiAssets.csproj -c Release -- pack-cruise .tools/cruise-raw External/Folia/Machi/cruise.machi.br
```

Pass `--preserve-sign-atlas` to the town exporter for geometry-only revisions. It reuses the existing atlas pixels after checking the dimensions and packed coordinates of the static sign meshes.

Use `--output <directory>` to write the three assets and generated weather source under a separate directory with the same repository layout.

Headless Chromium reads the upstream scene graph and rasterizes its Canvas 2D signage in a disposable local profile. Microsoft YaHei is the reference typeface for the fixed sign canvas. The C# exporter fits the Blender models, bakes the texture atlas and weather layout, and writes the Brotli assets the app consumes. The app uses the prepared Spectrum font for the live karaoke board, translation displays, song title, artist and station price-board progress display. The cruise strip, convenience store ad panel, both taxi roof screens and Kowloon hologram show the current lyric's translation. They stay blank when no translation is available for display. The station's vacancy sign stores both original Canvas faces in its static atlas and selects the lit NO during a chorus.

`MCH4` stores a little-endian header, framing points, actor ranges and pivots, analytic light parameters, packed vertices, indices and an RGBA8 atlas. Positions use metres with Y up. The packed geometry stores sRGB colors, four-bit roughness and four-bit metalness. Material 13 adds a dielectric clearcoat over the vehicle pigment layer. The sign atlas holds printed and luminous graphics. The separate surface and prop arrays use the PBR1 header, followed by the mip chain of each slice. The DXR shader follows rigid object motion when sampling surface wear. Road relief stays in world space. Dynamic text has separate UV coordinates.

Rayscape uses the output viewport and a 24 mm vertical film gate. The cinematic and classic presets share the same lens selection. Both support the slow camera movement switch. Cinematic is the default for new and existing settings without a camera preference. Its 55 mm static cameras look across the intersection, forecourt and market lane from heights of 1.82, 4.12 and 2.12 metres. Their lateral moves repeat every 64, 72 and 78 seconds. In narrow viewports the camera backs up to include the translation and spectrum displays. The cruise camera changes height during the bow-to-stern orbit and looks farther toward the bow in portrait. Night Shift tracks across the road in opposite directions on alternate train passes. The preview and ray tracer use the same projection and timing.

Actor ranges follow the static triangles and operate on baked world coordinates. The table above describes the packed ranges. At load time the land scenes group stationary glass into an additional identity-transform range before resolving emitter and sign references. Its kind 0 is reserved for runtime use. The glass remains visible to surface rays. Fog visibility queries can accumulate its tint while searching for opaque blockers. The ocean retains its deformable vertex prefix and its own visibility path. The Kowloon hologram has a separate opacity-tested range. The exporter generates `FoliaMachi.WeatherData.cs` for precipitation. `bake_steam.py` defines the steam volumes fitted to the vents, manholes, cookware and funnels. The lamp shades and diffusers cast light through the path tracer.

### Model geometry

Each scene embeds one full-resolution `*.machi.br` asset. These triangle counts precede the runtime spectrum displays and buoys.

| Scene | Triangles |
| --- | ---: |
| Konbini | 2,166,479 |
| Station | 1,715,472 |
| Kowloon | 1,399,214 |
| Cruise | 4,041,895 |
| Night Shift | 1,260,315 |

The station export separates six overlapping oil cans into two staggered rows. The curb lip projects six millimetres past the footpath so a BVH rebuild cannot swap the paving and stone materials. The tunnel mouth, shop fronts, lane markings and cabin partitions use separate depths for the same reason.
