using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        // A material may have several instances with identical names or bytecode.
        // Always retain the binding on its lowered operation, never on the program.
        private partial void CollectMaterialPrograms(WallpaperPass pass, List<WallpaperScript> programs)
        {
            if (pass is WallpaperGodRays { IntensityScript: { } intensity }) programs.Add(intensity);
            if (pass is not WallpaperDialect shader) return;
            foreach (var input in shader.Bindings)
                if (input.Script != null && !programs.Contains(input.Script)) programs.Add(input.Script);
        }

        private WallpaperDialect BindParameters(WallpaperEffectIr effect, WallpaperRenderStep step,
            WallpaperDialectReader reader, WallpaperDialect shader)
        {
            var values = new EffectInputs(step);
            List<WallpaperMaterialBinding>? bindings = null;
            foreach (var (slot, width, key, property) in reader.Parameters)
            {
                var animation = Field(property, "animation");
                bool scripted = !Empty(Field(property, "script"));
                var (_, name) = values.Find(key);
                bool writable = WritesMaterial(key, name);
                if (!scripted && Empty(animation) && !writable) continue;
                var initial = shader.Constants[slot];
                var existing = bindings?.Find(item => item.Name == name);
                if (existing is { Width: > 0 } bound)
                {
                    if (bound.Width != width || initial != shader.Constants[bound.Slot])
                        throw new InvalidDataException("Dialect Dynamic uniform conflict.");
                    bindings!.Add(bound with { Slot = slot });
                    continue;
                }

                bool paused = Enabled(Field(animation, "options"), "startpaused");
                WallpaperAnimation?[]? tracks = null;
                if (!Empty(animation))
                {
                    tracks = new WallpaperAnimation?[width];
                    bool found = false;
                    for (int i = 0; i < 4; i++)
                    {
                        string channel = i switch { 0 => "c0", 1 => "c1", 2 => "c2", _ => "c3" };
                        if (Empty(Field(animation, channel))) continue;
                        if (i >= width || ReadAnimation(property, channel, initial[i], 1, 0, allowPaused: true) is not { } track)
                            throw new InvalidDataException("Dialect Invalid material track.");
                        tracks[i] = track;
                        found = true;
                    }
                    if (!found) throw new InvalidDataException("Dialect Empty material timeline.");
                }

                var script = BindMaterial(property, key, name, initial, width, tracks, paused, effect.Instance);
                if (script != null) IdentifyMaterial(script, effect, step);
                if (script == null && (scripted || writable || WantsTrack(property, key, name)))
                {
                    Report(effect, WallpaperSceneLimitations.Script,
                        "Material script has no executable binding.", step.OperationIndex);
                    throw new InvalidDataException("Dialect Unbound material script.");
                }
                if (script == null && paused)
                {
                    Report(effect, WallpaperSceneLimitations.Timeline,
                        "Paused material track has no controller.", step.OperationIndex);
                    throw new InvalidDataException("Dialect Unbound material timeline.");
                }
                (bindings ??= []).Add(new(slot, width, name, tracks, script));
            }
            if (shader.Audio.Length != 0)
                Report(effect, WallpaperSceneLimitations.Material,
                    "Audio response groups the host's linear stereo frequency bins.", step.OperationIndex);
            return bindings == null ? shader : shader with { Bindings = [.. bindings] };
        }
    }
}
