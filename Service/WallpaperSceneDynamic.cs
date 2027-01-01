using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Never put pixels, paths to the installation or GPU state in the script snapshot.
internal sealed partial record WallpaperDynamicTemplate
{
    internal required WallpaperPixels Pixels { get; init; }
    internal WallpaperOpacity? Opacity { get; init; }
    internal WallpaperDialect? Shader { get; init; }
    internal WallpaperCloneLayout CloneLayout { get; init; }
    internal WallpaperImageDepth ImageDepth { get; init; }
    internal bool CullBack { get; init; }
    internal WallpaperScriptPose? Parent { get; init; }
    internal WallpaperJoint? Attachment { get; init; }
    internal float Brightness { get; init; } = 1;
    // Only the declaration loader knows if the terminal may be omitted.
    // A mask by itself does not prove that the terminal leaves alpha intact.
    internal bool CanKeepStaticMask { get; init; }
    internal Vector2 Cell { get; init; }
    internal Vector2 AdvancePerPoint { get; init; }
    internal WallpaperFont? Font { get; init; }
    internal bool Justify { get; init; }
    internal int? FontSourceId { get; init; }
    internal WallpaperParticle? Particle { get; init; }
    internal int Emitters { get; init; }
    internal int MaximumCount { get; init; }
}

internal sealed partial record WallpaperDynamicPlan
{
    internal double FocalScale { get; init; }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        partial void PrepareDynamicPlan(List<WallpaperLayer> layers, IReadOnlyCollection<string> modelKeys,
            ref WallpaperDynamicPlan? plan)
        {
            List<WallpaperDynamicTemplate> templates = [];
            List<int> movable = [];
            var referenced = new HashSet<int>();
            foreach (var node in _objects.Values)
            {
                if (node == null) continue;
                if (node.ParentId.HasValue) referenced.Add(node.ParentId.Value);
                foreach (var fx in node.Effects)
                {
                    if (fx.Graph == null) continue;
                    foreach (var step in fx.Graph.Steps)
                        foreach (var input in step.Inputs)
                            if (input.LayerId is int id) referenced.Add(id);
                }
            }
            // Target lifetimes, particle families and the parent graph are decided
            // before scripts start. Only independently drawable leaves may move.
            foreach (var layer in layers)
                if (layer is { SourceId: int id, Source: WallpaperLayerSource.Image,
                        Particle: null, Skin: null, Rig: null, Passes.Length: 0 } &&
                    _objects.GetValueOrDefault(id) is { ParentId: null, Effects.Length: 0 } &&
                    !referenced.Contains(id))
                    movable.Add(id);

            bool create = false, text = false, variableCount = false;
            Dictionary<string, string?> scoped = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (program, declaration) in _declarations)
            {
                if (program.Index < 0 || Field(declaration.Property, "script") is not
                    { ValueKind: JsonValueKind.String } field) continue;
                string original = field.GetString()!;
                string source = Hints(original).Code;
                variableCount |= source.Contains("instance", StringComparison.Ordinal) &&
                    source.Contains("count", StringComparison.Ordinal);
                bool duplicate = source.Contains("duplicateLayer", StringComparison.Ordinal);
                if (!duplicate && !source.Contains("createLayer", StringComparison.Ordinal)) continue;
                create = true;
                text |= MentionsText(source);
                string owner = Text(declaration.Owner, "image");
                foreach (var key in modelKeys)
                {
                    if (!source.Contains(key, StringComparison.OrdinalIgnoreCase)) continue;
                    var path = ImportedModel(owner, key, original);
                    if (!scoped.TryAdd(key, path) && !StringComparer.OrdinalIgnoreCase.Equals(scoped[key], path))
                        scoped[key] = null;
                }
            }
            if (!create)
            {
                plan = new([], [.. movable], 0);
                return;
            }

            if (_solid == null)
            {
                var white = new WallpaperPixels(1, 1, [255, 255, 255, 255], false);
                if (ReserveTexture(white)) _solid = white;
            }
            if (_solid != null)
                templates.Add(new("", null, Vector2.One, WallpaperTemplateKind.Solid) { Pixels = _solid });
            if (text || _cloneRequested && HasTextSource())
            {
                try
                {
                    if (GlyphAtlas() != null)
                    {
                        templates.Add(TextTemplate(null, default, default));
                        if (text) Issue("", WallpaperSceneLimitations.Font, "Dynamic text without a matching declared font uses system glyphs.");
                    }
                    else Issue("", WallpaperSceneLimitations.Font, "Dynamic text atlas unavailable.");
                }
                catch (Exception error) when (IsDeclarationError(error))
                {
                    Issue("", WallpaperSceneLimitations.Font, "Dynamic text atlas unavailable.");
                }
            }
            int availableEmitters = _remainingEmitters;
            foreach (var key in modelKeys)
            {
                cancellation.ThrowIfCancellationRequested();
                var checkpoint = TextureCheckpoint();
                try
                {
                    string path = WallpaperScenePackage.Normalize(key);
                    if (path.StartsWith("particles/", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ParticleTemplate(path, ref availableEmitters) is { } particle) templates.Add(particle);
                        continue;
                    }
                    if (!path.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ||
                        !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path.Length > 247)
                        throw new InvalidDataException();
                    if (!assets.Contains(path) && scoped.GetValueOrDefault(path) is { } imported)
                        path = imported;
                    if (!_models.TryGetValue(path, out var model)) _models[path] = model = ResolveModel(path);
                    var pixels = DynamicPixels(model);
                    var shader = DynamicModelShader(model, ref pixels);
                    templates.Add(new(key, null, ImageSize(default, pixels), WallpaperTemplateKind.Image)
                    {
                        Pixels = pixels, Shader = shader, ImageDepth = model.ImageDepth, CullBack = model.CullBack
                    });
                }
                catch (Exception error) when (IsDeclarationError(error))
                {
                    ReleaseTextures(checkpoint);
                    Issue(key, FailureKind(error), "Dynamic asset declaration or input unavailable.");
                }
            }
            if (_cloneRequested)
            {
                // A hidden style layer may never have produced a draw. Reserve
                // the original templates before adding scripted transforms.
                AddClones(parented: false, scripted: false);
                if (templates.Count < WallpaperDynamicPlan.MaximumLayers) AddClones(parented: true, scripted: false);
            }
            if (variableCount) ReserveTemplateBirths(templates);
            if (text && _glyphs != null && _fonts.Count > 0) AddTextStyles();
            if (_cloneRequested && templates.Count < WallpaperDynamicPlan.MaximumLayers)
            {
                AddClones(parented: false, scripted: true);
                if (templates.Count < WallpaperDynamicPlan.MaximumLayers) AddClones(parented: true, scripted: true);
            }
            plan = new([.. templates], [.. movable], templates.Count == 0 ? 0 : WallpaperDynamicPlan.MaximumLayers)
            {
                FocalScale = _particleFocalScale
            };

            // A script may copy just the font and point size from a scripted
            // label that cannot be cloned. Reuse its atlas and calibrated
            // advance, without inheriting the controller, parent or effects.
            // Give existing templates priority under the shared limit.
            void AddTextStyles()
            {
                var seen = new HashSet<WallpaperFont>();
                foreach (var layer in layers)
                {
                    if (layer is not { SourceId: int id, Text: { Font: { } font } label, LocalSize: { } size } ||
                        _objects.GetValueOrDefault(id) is not { } node || node.Index != layer.SourceIndex ||
                        !_namedLayers.ById(id).Equals(node.Instance) ||
                        Text(node.Instance, "font") is not { Length: > 0 and <= 256 } || !seen.Add(font)) continue;
                    if (templates.Count >= WallpaperDynamicPlan.MaximumLayers)
                    {
                        Issue("", WallpaperSceneLimitations.Budget, "Dynamic font template limit reached.");
                        break;
                    }
                    templates.Add(new("", null, default, WallpaperTemplateKind.Text)
                    {
                        Pixels = layer.Pixels, Font = font, FontSourceId = id, Cell = font.Cell,
                        AdvancePerPoint = new Vector2((float)size.Width, (float)size.Height) / label.PointSize
                    });
                }
            }

            void AddClones(bool parented, bool scripted)
            {
                foreach (var node in _objects.Values)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (node is not { Id: int id, Mesh: null } || node.ParentId.HasValue != parented ||
                        referenced.Contains(id) || _rigs.ContainsKey(id) ||
                        !_namedLayers.ById(id).Equals(node.Instance) || HasLayerBindings(node.Instance) != scripted) continue;
                    WallpaperScriptPose? parent = null;
                    if (node.ParentId is int key)
                    {
                        if (!_scriptPoses.TryGetValue(key, out parent) || parent.Depth >= 32 ||
                            !ValidCloneChain(node)) continue;
                    }
                    else if (!Empty(Field(node.Instance, "parent")) || Text(node.Instance, "attachment").Length > 0)
                        continue;
                    if (templates.Count == WallpaperDynamicPlan.MaximumLayers)
                    {
                        Issue("", WallpaperSceneLimitations.Budget, "Dynamic template limit reached.");
                        break;
                    }
                    var checkpoint = TextureCheckpoint();
                    var owner = _scriptOwner;
                    try
                    {
                        _scriptOwner = node.Instance;
                        if (CloneTemplate(node, id) is { } template)
                            templates.Add(template with
                            {
                                Parent = parent,
                                Attachment = _attachmentPoints.TryGetValue(id, out var joint) ? joint : null,
                                Brightness = (float)Math.Clamp(Number(Field(node.Instance, "brightness"), 1), 0, 100)
                            });
                        else ReleaseTextures(checkpoint);
                    }
                    catch (Exception error) when (IsDeclarationError(error))
                    {
                        ReleaseTextures(checkpoint);
                        Report(node, FailureKind(error), "Dynamic clone input unavailable.");
                    }
                    finally { _scriptOwner = owner; }
                }
            }

            bool ValidCloneChain(WallpaperObjectIr node)
            {
                for (int depth = 0; depth < 32; depth++)
                {
                    if (Text(node.Instance, "attachment").Length > 0 &&
                        (node.Id is not int child || !_attachmentPoints.ContainsKey(child))) return false;
                    if (node.ParentId is not int id) return Empty(Field(node.Instance, "parent"));
                    if (_objects.GetValueOrDefault(id) is not { } ancestor ||
                        !_namedLayers.ById(id).Equals(ancestor.Instance)) return false;
                    node = ancestor;
                }
                return false;
            }

            void Issue(string path, WallpaperSceneLimitations limitation, string reason) =>
                Record(-1, null, -1, path, limitation, reason, stage: WallpaperDiagnosticStage.Lowering);

            bool HasTextSource()
            {
                foreach (var node in _objects.Values)
                    if (node != null && Value(Field(node.Instance, "text")).ValueKind == JsonValueKind.String) return true;
                return false;
            }

            // Do not reserve text resources for a texture or texture animation.
            static bool MentionsText(ReadOnlySpan<char> source)
            {
                while (source.IndexOf("text", StringComparison.Ordinal) is int at && at >= 0)
                {
                    int end = at + 4;
                    if ((at == 0 || !Identifier(source[at - 1])) &&
                        (end == source.Length || !Identifier(source[end]))) return true;
                    source = source[end..];
                }
                return false;

                static bool Identifier(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$';
            }
        }

        private void ReserveTemplateBirths(List<WallpaperDynamicTemplate> templates)
        {
            // Admit original templates first. Share only unused capacity
            // between controls which could emit faster.
            int slots = 0;
            foreach (var item in templates) slots += item.Emitters * (item.Particle?.RendererCount ?? 1);
            for (int i = 0; i < templates.Count && slots > 0; i++)
            {
                var item = templates[i];
                if (item.Particle is not { } particle || item.Emitters <= 0) continue;
                int extra = Math.Min(item.MaximumCount - particle.Count, _remainingParticles / slots);
                if (extra > 0)
                {
                    templates[i] = item with { Particle = particle with { Count = particle.Count + extra } };
                    _remainingParticles -= extra * item.Emitters * particle.RendererCount;
                }
                if (particle.Count + extra < item.MaximumCount) _limitations |= WallpaperSceneLimitations.Budget;
                slots -= item.Emitters * particle.RendererCount;
            }
        }

        private WallpaperDynamicTemplate? ParticleTemplate(string path, ref int availableEmitters)
        {
            if (path.Length > 250 || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            if (ReadParticle(default, registeredPath: path) is not { Refract: false, Rope: null } particle ||
                _children.ContainsKey(path)) throw new NotSupportedException();
            // A burst lives alongside any continuously emitted sprites. Allocate
            // all instances now and charge them against the static scene limits.
            int peak = (int)Math.Min(particle.Count, particle.Burst + Math.Ceiling(particle.Rate * particle.Lifetime.Y));
            int available = _remainingParticles / particle.RendererCount;
            int count = Math.Min(Math.Min(peak, 2048), available);
            int slots = count == 0 ? 0 : Math.Min(Math.Min(availableEmitters, 16), available / count);
            if (slots == 0 || count < peak)
                Record(-1, null, -1, path, WallpaperSceneLimitations.Budget, "Dynamic particle capacity limited.",
                    stage: WallpaperDiagnosticStage.Lowering);
            if (slots == 0) return null;
            int maximum = (int)Math.Min(Math.Min(2048, particle.Count),
                particle.Burst + Math.Ceiling(particle.Rate * particle.Lifetime.Y * 4));
            particle = particle with { Count = count, FocalScale = (particle.Flags & 4) == 0 ? 0 : _particleFocalScale };
            _remainingParticles -= slots * particle.InstanceSlots;
            availableEmitters -= slots;
            return new(path, null, Vector2.One, WallpaperTemplateKind.Particle)
            {
                Pixels = particle.Pixels, Particle = particle, Emitters = slots, MaximumCount = maximum
            };
        }

        // Imported assets keep the old path in the module. Accept only its own
        // declared model under the exported workshop ID, never a basename search.
        private static string? ImportedModel(string owner, string key, string source)
        {
            const string prefix = "models/workshop/";
            if (!owner.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            int slash = owner.IndexOf('/', prefix.Length);
            if (slash <= prefix.Length || slash > prefix.Length + 20 ||
                !owner.AsSpan(slash + 1).Equals(key.AsSpan("models/".Length), StringComparison.OrdinalIgnoreCase))
                return null;
            var id = owner.AsSpan(prefix.Length, slash - prefix.Length);
            if (id.ContainsAnyExceptInRange('0', '9')) return null;
            foreach (var line in source.AsSpan().EnumerateLines())
            {
                var declaration = line.Trim();
                if (!declaration.StartsWith("export let __workshopId")) continue;
                var value = declaration["export let __workshopId".Length..].TrimStart();
                if (!value.StartsWith("=")) continue;
                value = value[1..].Trim().TrimEnd(';').TrimEnd();
                if (value.Length == id.Length + 2 && value[0] is '\'' or '"' && value[^1] == value[0] &&
                    value[1..^1].SequenceEqual(id)) return owner;
            }
            return null;
        }

        private WallpaperPixels DynamicPixels(WallpaperModelIr model, double width = 0, double height = 0)
        {
            if (model.AdditiveImage != null) throw new NotSupportedException();
            if (model is { Graph: not null, Source: WallpaperLayerSource.Image, Issue: WallpaperSceneLimitations.None,
                TextureBinding: { Type: "system" } binding, Texture: { } path })
            {
                var fallback = path == "util/white" ? null : MaterialTexture(path);
                return MediaTexture(binding, fallback) ?? throw new NotSupportedException();
            }
            if (model is not { Graph: not null, Source: WallpaperLayerSource.Image }) throw new NotSupportedException();
            if (model.TextureBinding != null)
            {
                if (model.TextureBinding.Type != "user" || model.Issue != WallpaperSceneLimitations.None)
                    throw new NotSupportedException();
                if (SelectedTexture(model.TextureBinding.Name, out var issue, width, height) is { } selected)
                    return selected;
                if (issue != WallpaperSceneLimitations.None)
                    Record(-1, null, -1, model.Model.Path, issue, "Template texture unavailable. Using the declared image.",
                        stage: WallpaperDiagnosticStage.Lowering);
            }
            var pixels = model.Texture == null ? _solid :
                model.Material == null ? Texture(model.Texture, image: true) : MaterialTexture(model.Texture, image: true);
            if (pixels == null) throw new FileNotFoundException();
            if (pixels.Stream != null) throw new NotSupportedException();
            return pixels;
        }

        private static Vector2 ImageSize(JsonElement item, WallpaperPixels pixels)
        {
            var size = Vector(item, "size");
            return new(size.X > 0 ? (float)size.X : pixels.Atlas?.Width ?? pixels.Width,
                size.Y > 0 ? (float)size.Y : pixels.Atlas?.Height ?? pixels.Height);
        }

        private Vector2? TemplateSize(JsonElement item)
        {
            if (_dynamicPlan != null && WallpaperScriptLayers.Id(item) is int id)
                foreach (var template in _dynamicPlan.Templates)
                    if (template.SourceId == id && template.Kind == WallpaperTemplateKind.Image)
                        return template.Size;
            return null;
        }

        private WallpaperDynamicTemplate TextTemplate(int? id, Vector2 size, JsonElement item)
        {
            var font = _fonts.GetValueOrDefault(WallpaperScript.TextPreview(Value(Field(item, "font"))) ?? "");
            Vector2 cell = font?.Cell ?? new(_cellWidth, _cellHeight);
            Vector2 advance = font?.StepPerPoint ?? WallpaperGlyphs.AdvancePerPoint(cell);
            float points = (float)Math.Clamp(Number(Field(item, "pointsize"), 32), 1, 512);
            string? preview = WallpaperScript.TextPreview(Value(Field(item, "text")));
            if (preview is { Length: > 0 and <= WallpaperScript.Value.LabelLimit })
            {
                var measured = size / WallpaperText.Measure(preview, font) / points;
                if (size.X > 0) advance.X = measured.X;
                if (size.Y > 0) advance.Y = measured.Y;
            }
            return new("", id, size, WallpaperTemplateKind.Text)
            {
                Pixels = _glyphs!, Cell = cell, AdvancePerPoint = advance, Font = font,
                Justify = Enabled(item, "blockalign")
            };
        }

        private static bool HasLayerBindings(JsonElement item)
        {
            foreach (var field in item.EnumerateObject())
                if (!Empty(Field(field.Value, "script")) || !Empty(Field(field.Value, "animation"))) return true;
            return false;
        }

        private WallpaperDynamicTemplate? CloneTemplate(WallpaperObjectIr node, int id)
        {
            var item = node.Instance;
            if (_glyphs != null && Value(Field(item, "text")).ValueKind == JsonValueKind.String &&
                node.Effects.Length == 0)
            {
                if (HasLayerBindings(item)) return null;
                var size = Vector(item, "size");
                return TextTemplate(id, Vector2.Clamp(new((float)size.X, (float)size.Y), Vector2.Zero, new(32768)), item);
            }
            if (node.Model is not { Source: WallpaperLayerSource.Image, Graph: not null } model ||
                Number(Field(item, "colorBlendMode")) != 0) return null;
            if (IsFullyTransparent(node.Effects)) return null;
            WallpaperOpacity? opacity = null;
            WallpaperEffectIr? terminal = null;
            foreach (var effect in node.Effects)
            {
                if (Value(Field(effect.Instance, "visible")).ValueKind == JsonValueKind.False) continue;
                if (terminal != null || !Empty(Field(Field(effect.Instance, "visible"), "script"))) return null;
                if (opacity == null && ResolvePrograms(effect).Graph is { CanLower: true, History: null,
                    Feedback.Length: 0, Steps: [{ Shader: "effects/opacity" } step] } &&
                    !MappedValues(step) &&
                    (step.DeclaredShader != null || InspectShader(step) == ShaderCompatibility.Installed) &&
                    !Animated(step.Material) && !Animated(step.Override))
                {
                    var inputs = new EffectInputs(step);
                    opacity = new(Mask(inputs, 1), Math.Clamp(Param(inputs, "alpha", 1), 0, 1));
                    continue;
                }
                terminal = effect;
            }
            var imageBounds = Vector(item, "size");
            var pixels = DynamicPixels(model, imageBounds.X, imageBounds.Y);
            var shader = DynamicModelShader(model, ref pixels);
            bool canKeepMask = false;
            if (terminal != null)
            {
                if (shader != null || model.Issue != WallpaperSceneLimitations.None) return null;
                canKeepMask = opacity?.Mask != null && !RequiresOutput(terminal);
                shader = terminal.Graph is { CanLower: true, History: null, Feedback.Length: 0,
                    Steps: [{ Kind: WallpaperOperationKind.Draw, Inputs:
                        [{ Kind: WallpaperInputKind.Resource, Slot: 0, Resource: 0 }] } single] }
                    ? DynamicShader(terminal, single, ref pixels) : null;
                if (shader == null)
                {
                    // Never turn an unsupported solid or masked cutout into a rectangle.
                    if (!canKeepMask)
                    {
                        Report(terminal, WallpaperSceneLimitations.Effect, "Clone requires its complete terminal shader.");
                        return null;
                    }
                    Report(terminal, WallpaperSceneLimitations.Effect, "Clone retains only its static opacity mask.");
                }
            }
            else if (shader != null && opacity != null) return null;
            var localSize = ImageSize(item, pixels);
            if (localSize.X > 32768 || localSize.Y > 32768) return null;
            if (!PrepareCloneLayer(item, out var layerSlots)) return null;
            WallpaperCloneLayout layout = default;
            if (terminal != null && shader != null && Array.Exists(shader.Bindings, static b => b.Script != null))
            {
                layout = PrepareCloneMaterial(shader, item, terminal.Instance);
                if (!layout.Enabled)
                    Report(terminal, WallpaperSceneLimitations.Script,
                        "Clone material is outside the independent script limits. Using the prototype values.");
            }
            return new("", id, localSize, WallpaperTemplateKind.Image)
            {
                Pixels = pixels, Opacity = opacity, Shader = shader, CanKeepStaticMask = canKeepMask, CloneLayout = layout,
                ImageDepth = model.ImageDepth, CullBack = model.CullBack, LayerSlots = layerSlots
            };
        }

        private WallpaperDialect? DynamicModelShader(WallpaperModelIr model, ref WallpaperPixels pixels)
        {
            if (model.Issue == WallpaperSceneLimitations.None) return null;
            var graph = model.ImageProgram;
            // Retain the previous template-only path for generic variants.
            // Only the shared independent material contract admits mappings.
            if (graph == null && model.Material?.Passes is [{ Data: var pass, Shader: var name }] &&
                Text(pass, "blending") is "translucent" or "normal" or "" &&
                Text(pass, "cullmode") is "" or "nocull" && Text(pass, "depthtest") is "" or "disabled" &&
                Text(pass, "depthwrite") is "" or "disabled" && Empty(Field(pass, "usertextures")) &&
                Empty(Field(pass, "usershadervalues")))
                graph = GraphCompiler.Source(name, pass);
            if (model.Texture != null && graph?.Steps is [var step])
            {
                var effect = new WallpaperEffectIr(-1, -1, default, model.Model, [], graph, model.Issue);
                if (DynamicShader(effect, step, ref pixels, model.Texture) is { } shader) return shader;
            }
            Record(-1, null, -1, model.Model.Path, model.Issue, model.Reason!,
                stage: WallpaperDiagnosticStage.Lowering);
            // A failed custom base material may be responsible for the cutout.
            // Returning null here would request the unmodified source image.
            throw new NotSupportedException("Dynamic base material unavailable.");
        }

        // A clone shares the source declaration's already linked material slots.
        // Never create a second controller or reuse state based on a shader name.
        private WallpaperDialect? DynamicShader(WallpaperEffectIr effect, WallpaperRenderStep step,
            ref WallpaperPixels pixels, string? baseTexture = null)
        {
            var checkpoint = TextureCheckpoint();
            bool keep = false;
            try
            {
                if (baseTexture == null && MappedValues(step) &&
                    (!SupportedState(step.Material) || !SupportedState(step.Override) ||
                     !Empty(Field(step.Override, "usershadervalues")) || UserTexture(step) != null)) return null;
                var shader = baseTexture == null ? TryDialect(effect, step) :
                    BaseMaterial(effect, step, baseTexture, ref pixels, terminal: true);
                if (shader is not { Samples: <= 4 } ||
                    Array.Exists(shader.Instructions, static op => op.Op is WallpaperOpcode.Repeat or WallpaperOpcode.LinearGather)) return null;
                for (int i = 0; i < shader.Bindings.Length; i++)
                {
                    var input = shader.Bindings[i];
                    if (input.Script == null) continue;
                    var target = _declarations[input.Script];
                    WallpaperScript? match = null;
                    foreach (var (program, info) in _declarations)
                        if (program is { Index: >= 0, Field: WallpaperField.Material } &&
                            program.Initial.Size == input.Width && info.Owner.Equals(target.Owner) &&
                            info.Property.Equals(target.Property) && info.Effect.Equals(target.Effect))
                        {
                            match = program;
                            break;
                        }
                    if (match == null) return null;
                    shader.Bindings[i] = input with { Script = match };
                }
                // Templates arrive after ordinary draws have reserved their programs.
                // Let the same bounded packet planner fit this draw alongside them,
                // without displacing a layer or changing the separate-program fallback.
                bool previous = _retryingPrograms;
                WallpaperDialect? compiled;
                try
                {
                    _retryingPrograms = _imagePrograms != null;
                    compiled = CompileDialect(effect, shader, step.OperationIndex);
                }
                finally { _retryingPrograms = previous; }
                if (compiled == null) return null;
                if (baseTexture != null && Array.Exists(compiled.Bindings, static binding => binding.Script != null))
                    Report(effect, WallpaperSceneLimitations.Script,
                        "Clones share the prototype material script. Independent clone script contexts are unavailable.");
                foreach (var binding in compiled.Bindings)
                    if (binding.Script != null) binding.Script.HostOnly = false;
                keep = true;
                return compiled;
            }
            catch (Exception error) when (IsDeclarationError(error))
            {
                Report(effect, FailureKind(error), "Dynamic shader unavailable.");
                return null;
            }
            finally
            {
                if (!keep) ReleaseTextures(checkpoint);
            }
        }
    }
}
