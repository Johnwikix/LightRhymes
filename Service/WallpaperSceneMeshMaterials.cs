using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private int _meshTextureCount;
        private readonly Dictionary<string, bool> _installedModelShader = new(StringComparer.Ordinal);

        private WallpaperMeshMaterial MeshMaterial(WallpaperObjectIr node, string path, int layout)
        {
            var descriptor = ReadMaterial(path) ?? throw new FileNotFoundException();
            if (descriptor.Passes is not [var stage]) throw new NotSupportedException();
            var pass = stage.Data;
            var options = Field(pass, "combos");
            var textures = Field(pass, "textures");
            int count = textures.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? 0 :
                textures.ValueKind == JsonValueKind.Array ? textures.GetArrayLength() : -1;
            if (count is < 0 or > 10) throw new InvalidDataException();
            var blend = Text(pass, "blending") switch
            {
                "" or "normal" or "disabled" => WallpaperMeshBlend.Opaque,
                "translucent" => WallpaperMeshBlend.Alpha,
                "additive" => WallpaperMeshBlend.Additive,
                _ => throw new NotSupportedException()
            };
            var shader = WallpaperScenePackage.Normalize(stage.Shader);
            bool sprite = node.Mesh?.Sprite == true;
            if (sprite)
            {
                // Only the stock, unlit SPRITE pass has the camera-relative
                // quad and tint contract. Reject project shader replacements.
                if (shader != "billboard4" || !InstalledModelShader(shader) ||
                    assets.Contains("shaders/common_billboard.h") || assets.Contains("shaders/common_fragment.h") ||
                    assets.Contains("shaders/common_pbr_2.h") || assets.Contains("shaders/common_fog.h") ||
                    assets.Contains("shaders/common_scene_ssao.h") ||
                    count != 1 || textures[0].ValueKind != JsonValueKind.String ||
                    string.IsNullOrEmpty(textures[0].GetString()) ||
                    blend != WallpaperMeshBlend.Additive || Text(pass, "cullmode") != "nocull" ||
                    Text(pass, "depthtest") != "disabled" || Text(pass, "depthwrite") != "disabled" ||
                    Combo("SPRITE") != 1 || Combo("LIGHTING", 1) != 0 || Combo("FOG", 1) != 0)
                    throw new NotSupportedException();
                int switches = 0;
                foreach (var option in options.EnumerateObject())
                {
                    var value = Value(option.Value);
                    if (++switches > 64 || option.Name.Length > 96 || value.ValueKind != JsonValueKind.Number ||
                        !value.TryGetInt32(out int mode) ||
                        (option.Name switch
                        {
                            "SPRITE" => mode != 1,
                            "RECEIVESHADOWS" => mode is not (0 or 1),
                            _ => mode != 0
                        })) throw new NotSupportedException();
                }
            }
            bool pbr = shader is "generic3" or "generic4" or "chroma4";
            bool generic = shader == "generic" || pbr;
            if (generic && !InstalledModelShader(shader))
            {
                // A project may replace a stock shader without changing its
                // file name. Retain its actual declaration for translation.
                pbr = generic = false;
                shader = "";
            }

            static JsonElement Lookup(JsonElement source, string key)
            {
                if (source.ValueKind != JsonValueKind.Object) return default;
                if (source.TryGetProperty(key, out var exact)) return exact;
                foreach (var field in source.EnumerateObject())
                    if (field.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) return field.Value;
                return default;
            }

            int Combo(string name, int fallback = 0)
            {
                var value = Value(Lookup(options, name));
                if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return fallback;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n)) return n;
                throw new InvalidDataException();
            }
            float Scalar(string key, float fallback = 0, float limit = 1) =>
                (float)Math.Clamp(Number(MeshConstant(pass, key), fallback), 0, limit);
            Vector3 Color(string key)
            {
                var (x, y, z) = VectorValue(Value(MeshConstant(pass, key)), 1);
                return Vector3.Clamp(new((float)x, (float)y, (float)z), Vector3.Zero, new(64));
            }
            bool gradient = pbr && Combo("SHADINGGRADIENT") != 0;
            bool chroma = shader == "chroma4";
            var maps = new WallpaperPixels?[chroma || gradient ? 6 : 4];
            int reflection = -1;
            uint clamp = 0;
            for (int i = 0; i < count; i++)
            {
                if (textures[i].ValueKind == JsonValueKind.Null) continue;
                if (textures[i].ValueKind != JsonValueKind.String) throw new InvalidDataException();
                string key = textures[i].GetString()!;
                if (key == "") continue;
                if (i >= 4)
                {
                    // The engine supplies these slots from the current lights.
                    if (shader is "generic4" or "chroma4" &&
                        (i == 6 && key == "_rt_shadowAtlas" || i == 7 && key == "_alias_lightCookie")) continue;
                    if (!(pbr && i == 4 || chroma && i == 8))
                        Report(node, WallpaperSceneLimitations.Material, "Additional model map unavailable.");
                    continue;
                }
                if (key == "_rt_Reflection")
                {
                    if (reflection != -1) throw new NotSupportedException();
                    reflection = i;
                    continue;
                }
                if (key.StartsWith("_rt_", StringComparison.Ordinal) || key.StartsWith("_alias_", StringComparison.Ordinal))
                    throw new NotSupportedException();
                var pixels = maps[i] = MeshTexture(key);
                if ((pixels.TextureFlags & 2) != 0) clamp |= 1u << i;
            }
            // Built-in model variants reserve t4 for toon shading and t8 for
            // pigment noise. Neither expands the translated-program sampler ABI.
            if (sprite && maps[0] == null) throw new NotSupportedException();
            if (gradient) OptionalMap(4, 4, "gradient/gradient_toon_smooth");
            if (chroma) OptionalMap(8, 5, "util/noise");
            void OptionalMap(int register, int slot, string fallback)
            {
                string key = count > register && textures[register].ValueKind == JsonValueKind.String
                    ? textures[register].GetString()! : "";
                var checkpoint = TextureCheckpoint();
                int previous = _meshTextureCount;
                try { maps[slot] = MeshTexture(key == "" ? fallback : key); }
                catch (Exception ex) when (IsDeclarationError(ex))
                {
                    ReleaseTextures(checkpoint);
                    _meshTextureCount = previous;
                    Report(node, WallpaperSceneLimitations.Material, register == 4
                        ? "Model shading gradient unavailable." : "Model pigment noise unavailable.");
                }
            }
            _meshScriptCount += CountScripts(pass, node.Instance, ScriptScope.Nested);
            if (Text(pass, "cullmode") is not ("" or "normal" or "nocull"))
                throw new NotSupportedException();
            bool normal = generic && Combo("NORMALMAP", pbr && maps[1] != null ? 1 : 0) != 0;
            var scroll = pbr && Combo("UVSCROLLING") != 0 ? VectorValue(Value(MeshConstant(pass, "uvscrollspeed"))) : default;
            int channels = pbr && maps[2] is { } masks ? masks.TextureFlags >> 20 & 15 : 0;
            return new(shader, maps)
            {
                VertexLayout = layout,
                ProgramPath = generic || sprite ? null : WallpaperScenePackage.Normalize(stage.Shader),
                Declaration = pass,
                Color = Color("color"),
                Alpha = Scalar("alpha", 1),
                AlphaCutoff = Scalar("alphatest"),
                Brightness = Scalar("brightness", 1, 64),
                Light = Scalar("light", 0, 64),
                Roughness = pbr ? Scalar("roughness", .7f) : Scalar("rough"),
                Metallic = Scalar(pbr ? "metallic" : "metal"),
                Reflectivity = Scalar("reflectivity", 1, 64),
                EmissiveColor = Color("emissivecolor"),
                EmissiveBrightness = Scalar("emissivebrightness", 1, 64),
                SpecularTint = Color("speculartint"),
                TintFront = Color("tintfront"),
                TintBack = Color("tintback"),
                TintPigmentation = Scalar("tintpigmentation", .5f),
                TintExponent = Scalar("tintwexponent", Scalar("tintexponent", 1.5f, 128), 128),
                UvScrollSpeed = new((float)Math.Clamp(scroll.X, -4096, 4096), (float)Math.Clamp(scroll.Y, -4096, 4096)),
                RimAmount = Scalar("rimamount", 2, 64),
                RimExponent = Scalar("rimexponent", 4, 128),
                RimLighting = pbr && Combo("RIMLIGHTING") != 0,
                DoubleSidedLighting = pbr && Combo("DOUBLESIDEDLIGHTING") != 0,
                TintMaskAlpha = pbr && Combo("TINTMASKALPHA") != 0,
                MetallicMap = Combo("METALLIC_MAP", channels & 1) != 0 && maps[2] != null,
                RoughnessMap = Combo("ROUGHNESS_MAP", channels & 2) != 0 && maps[2] != null,
                ReflectionMap = Combo("REFLECTION_MAP", channels & 4) != 0 && maps[2] != null,
                EmissiveMap = Combo("EMISSIVE_MAP", channels & 8) != 0 && maps[2] != null,
                DepthTest = Text(pass, "depthtest") != "disabled",
                DepthWrite = Text(pass, "depthwrite") != "disabled",
                DoubleSided = Text(pass, "cullmode") == "nocull",
                DetailInAlpha = generic && Combo("DETAILINALPHA") != 0,
                Lighting = generic && (layout & 2) != 0 && Combo("LIGHTING", 1) != 0,
                ReceiveShadows = shader is "generic4" or "chroma4" && Combo("RECEIVESHADOWS", 1) != 0,
                Lightmap = generic && (layout & 32) != 0 && Combo("LIGHTMAP") != 0 && maps[normal ? 2 : 1] != null,
                NormalMap = normal && maps[1] != null && (layout & 4) != 0,
                NormalFormat = Combo("TEX1FORMAT", maps[1]?.TextureFormat ?? 0),
                Reflection = Combo("REFLECTION") != 0 && reflection >= 0,
                ReflectionSlot = reflection,
                ClampMask = clamp,
                Blend = blend
            };
        }

        // A model program uses a distinct VS, interpolator layout and PS. Keep
        // the per-scene program count independent from admitted image passes.
        // The byte and parser work budgets include attempts that fail validation.
        private readonly List<(WallpaperInstruction[] Vertex, WallpaperInstruction[] Pixel)> _meshPrograms = [];

        private void BindMeshPrograms(List<WallpaperMesh> meshes, WallpaperObjectIr[] nodes)
        {
            long vertexWork = WallpaperMesh.MaxVertexWork;
            // Legacy materials can introduce binary switch names without
            // editor annotations. Only collect names for the exact same shader
            // pair in this project's VFS. A missing option is undefined. No
            // values or defaults are ever borrowed from a different material.
            var switches = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var mesh in meshes)
                foreach (var part in mesh.Parts)
                {
                    if (part.Material.ProgramPath is not { } key) continue;
                    if (!switches.TryGetValue(key, out var names))
                        switches.Add(key, names = new(StringComparer.Ordinal));
                    var options = Field(part.Material.Declaration, "combos");
                    if (options.ValueKind != JsonValueKind.Object) continue;
                    int count = 0;
                    foreach (var p in options.EnumerateObject())
                    {
                        if (++count > 64 || names.Count > 64) break;
                        if (p.Name.Length <= 96 && p.Value.ValueKind == JsonValueKind.Number &&
                            p.Value.TryGetInt32(out int n) && n is 0 or 1)
                            names.Add(p.Name.ToUpperInvariant());
                    }
                }
            foreach (var mesh in meshes)
            {
                var node = nodes[mesh.Order];
                for (int i = 0; i < mesh.Parts.Length; i++)
                {
                    var part = mesh.Parts[i];
                    var material = part.Material;
                    if (material.ProgramPath is not { } key) continue;
                    long invocations = (long)part.IndexCount * (mesh.Reflected ? 2 : 1);
                    var candidate = TranslateMesh(node, key, material, switches[key], invocations, ref vertexWork);
                    if (candidate == null)
                        Report(node, WallpaperSceneLimitations.Material, "Model shader uses base color and texture fallback.");
                    else if (candidate.Program != null) mesh.Parts[i] = part with { Material = candidate };
                }
            }
        }

        // Run after linking poses and scripts. At that point the loader knows
        // which projection overrides can share a D32 attachment this scene.
        private void PrepareCanvasMeshDepth(WallpaperMesh[] meshes)
        {
            Dictionary<string, WallpaperDialectCompiler.Program?> variants = new(StringComparer.Ordinal);
            foreach (var mesh in meshes)
            {
                for (int i = 0; i < mesh.Parts.Length; i++)
                {
                    var part = mesh.Parts[i];
                    var material = part.Material;
                    if (!(material.DepthTest || material.DepthWrite) || material.Program is not { } program)
                        continue;
                    cancellation.ThrowIfCancellationRequested();
                    if (!variants.TryGetValue(program.Pixel.Key, out var variant))
                    {
                        var pixel = program.Bindings;
                        try
                        {
                            variant = WallpaperDialectCompiler.Compile(pixel.Instructions, pixel.Constants.Length,
                                pixel.TextureMask, pixel.Samples, cancellation, WallpaperDialectStage.CanvasMeshPixel);
                        }
                        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                        {
                            // Leave the variant absent. The renderer will select
                            // the native depth-writing pair, never the ordinary PS.
                            variant = null;
                        }
                        variants.Add(program.Pixel.Key, variant);
                    }
                    if (variant == null)
                    {
                        Record(mesh.Order, mesh.SourceId, -1, material.ProgramPath ?? "",
                            WallpaperSceneLimitations.Material, "Canvas depth shader unavailable. Using base model material.",
                            stage: WallpaperDiagnosticStage.Lowering);
                        continue;
                    }
                    mesh.Parts[i] = part with
                    {
                        Material = material with { Program = program with { CanvasPixel = variant } }
                    };
                }
            }
        }

        private static string MeshLabel(string name)
        {
            const string prefix = "ui_editor_properties_";
            return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : name;
        }

        private JsonElement MeshConstant(JsonElement pass, string name)
        {
            string label = MeshLabel(name);
            var users = Field(pass, "usershadervalues");
            if (users.ValueKind == JsonValueKind.Object)
            {
                int count = 0;
                foreach (var p in users.EnumerateObject())
                {
                    if (++count > 128 || p.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException();
                    if (!label.Equals(MeshLabel(p.Value.GetString()!), StringComparison.OrdinalIgnoreCase)) continue;
                    var value = Field(Field(_defaults, p.Name), "value");
                    if (value.ValueKind == JsonValueKind.Undefined) break;
                    properties.Plan?.StaticKeys.Add(p.Name);
                    return value;
                }
            }
            var constants = Field(pass, "constantshadervalues");
            JsonElement alias = default;
            if (constants.ValueKind == JsonValueKind.Object)
            {
                if (constants.TryGetProperty(name, out var exact)) return exact;
                int count = 0;
                foreach (var p in constants.EnumerateObject())
                {
                    if (++count > 256) throw new InvalidDataException();
                    if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
                    if (MeshLabel(p.Name).Equals(label, StringComparison.OrdinalIgnoreCase)) alias = p.Value;
                }
            }
            return alias;
        }

        private WallpaperMeshMaterial? TranslateMesh(WallpaperObjectIr node, string shader, WallpaperMeshMaterial material,
            HashSet<string> switches, long invocations, ref long vertexWork)
        {
            if (!allowDialect || _compilerUnavailable) return null;
            if (_dialectAttempts-- <= 0 || _dialectBytes <= 0)
            {
                Report(node, WallpaperSceneLimitations.Budget, "Mesh analysis budget exceeded.");
                return null;
            }
            cancellation.ThrowIfCancellationRequested();
            var checkpoint = TextureCheckpoint();
            int count = _meshTextureCount;
            int failures = _textureBudgetFailures;
            bool retained = false;
            try
            {
                string path = "shaders/" + WallpaperScenePackage.Normalize(shader);
                if (assets.ReadShader(path + ".vert", "") is not { } v ||
                    assets.ReadShader(path + ".frag", "") is not { } f) return null;
                if ((_dialectBytes -= v.Length + f.Length) < 0)
                {
                    Report(node, WallpaperSceneLimitations.Budget, "Mesh source budget exceeded.");
                    return null;
                }

                string?[] slots = new string?[4];
                int mask = 0;
                var pass = material.Declaration;
                var textures = Field(pass, "textures");
                if (textures.ValueKind == JsonValueKind.Array)
                {
                    for (int i = 0; i < Math.Min(4, textures.GetArrayLength()); i++)
                    {
                        if (textures[i].GetString() is not { Length: > 0 } key) continue;
                        mask |= 1 << i;
                        slots[i] = key;
                    }
                }
                var reader = new WallpaperDialectReader(slots, mask,
                    name => SameHeader(name, "") && (name != "common_fragment.h" || SameHeader("common_normal.h", "")) &&
                        (name != "common_composite.h" ||
                        SameHeader("common.h", "") && SameHeader("common_blending.h", "")),
                    key => MeshConstant(pass, key), Field(pass, "combos"), default, switches)
                {
                    MeshNormalFormat = material.Textures[1]?.TextureFormat ?? 0,
                    ProjectProperties = properties,
                    IsScriptTarget = key => WritesMaterial(key, MeshLabel(key))
                };
                var (vertex, pixel) = reader.ParseMesh(v, f, material.VertexLayout);
                // Keep analysis charged, but reject before reserving auxiliary
                // mip textures, a program slot or isolated compiler work.
                long cost = invocations * vertex.Length;
                if (cost > vertexWork)
                {
                    Report(node, WallpaperSceneLimitations.Budget, "Model vertex work limit reached. Using base material.");
                    return material;
                }
                if (reader.MeshMips.Count != 0)
                {
                    var maps = new WallpaperPixels?[6];
                    material.Textures.CopyTo(maps, 0);
                    uint clamp = material.ClampMask;
                    for (int i = 0; i < reader.MeshMips.Count; i++)
                    {
                        if ((pixel.TextureMask & 1 << (i + 4)) == 0) continue;
                        var (slot, level) = reader.MeshMips[i];
                        if (maps[slot] is not { } source || slots[slot] is not { } name)
                            throw new InvalidDataException("Dialect model mip requires a static texture.");
                        var view = MeshTexture(name, level);
                        if (view.MipSource != (source.Width, source.Height) || view.TextureFlags != source.TextureFlags ||
                            view.TextureFormat != source.TextureFormat)
                            throw new InvalidDataException("Dialect model mip source changed.");
                        maps[4 + i] = view;
                        if ((material.ClampMask & 1 << slot) != 0) clamp |= 1u << (4 + i);
                    }
                    material = material with { Textures = maps, ClampMask = clamp };
                }
                bool known = false;
                foreach (var pair in _meshPrograms)
                    if (pair.Vertex.AsSpan().SequenceEqual(vertex) && pair.Pixel.AsSpan().SequenceEqual(pixel.Instructions))
                    {
                        known = true;
                        break;
                    }
                if (!known)
                {
                    if (_meshPrograms.Count >= WallpaperDialectHlsl.MaxPrograms)
                    {
                        Report(node, WallpaperSceneLimitations.Budget, "Mesh program budget exceeded.");
                        return null;
                    }
                    _meshPrograms.Add((vertex, pixel.Instructions));
                }
                try
                {
                    var vs = WallpaperDialectCompiler.Compile(vertex, pixel.Constants.Length, pixel.TextureMask,
                        0, cancellation, WallpaperDialectStage.MeshVertex);
                    var ps = WallpaperDialectCompiler.Compile(pixel.Instructions, pixel.Constants.Length, pixel.TextureMask,
                        pixel.Samples, cancellation, WallpaperDialectStage.MeshPixel);
                    var candidate = material with
                    {
                        Program = new(vs, ps, pixel, vertex.Length, pixel.Instructions.Length, pixel.Samples),
                        Parameters = [.. reader.Parameters]
                    };
                    vertexWork -= cost;
                    retained = true;
                    return candidate;
                }
                catch (NotSupportedException)
                {
                    _compilerUnavailable = true;
                    Report(node, WallpaperSceneLimitations.Material, "Isolated model shader compilation unavailable or failed.");
                }
            }
            catch (Exception ex) when (IsDeclarationError(ex) || ex is ArgumentException)
            {
                string reason = ex is InvalidDataException && ex.Message.StartsWith("Dialect ", StringComparison.Ordinal)
                    ? ex.Message : "Invalid model dialect input.";
                Report(node, failures != _textureBudgetFailures ? WallpaperSceneLimitations.Budget :
                    WallpaperSceneLimitations.Material, reason);
            }
            finally
            {
                if (!retained)
                {
                    ReleaseTextures(checkpoint);
                    _meshTextureCount = count;
                }
            }
            return null;
        }

        private bool InstalledModelShader(string shader)
        {
            if (_installedModelShader.TryGetValue(shader, out bool installed)) return installed;
            string stem = "shaders/" + shader;
            return _installedModelShader[shader] = !assets.Contains(stem + ".frag") &&
                !assets.Contains(stem + ".vert") && !assets.Contains("shaders/base/model_vertex_v1.h") &&
                !assets.Contains("shaders/common.h") && assets.ReadBuiltinShader(stem + ".vert", "") != null &&
                assets.ReadBuiltinShader(stem + ".frag", "") != null;
        }

        private WallpaperPixels MeshTexture(string source, int mip = 0, bool componentMap = false)
        {
            string path = WallpaperScenePackage.Normalize(source);
            if (!path.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)) path = "materials/" + path;
            if (!IsTexture(path)) path += ".tex";
            // Material channels remain straight even where A is zero. Never
            // alias a premultiplied image or a cropped, streamed or mip view.
            string key = path + "\0model" + (char)('A' + mip);
            if (_textures.TryGetValue(key, out var prior)) return prior ?? throw new InvalidDataException();
            if (componentMap)
            {
                key += "\0components";
                if (_textures.TryGetValue(key, out prior)) return prior ?? throw new InvalidDataException();
            }
            if (_meshTextureCount >= WallpaperMesh.MaxTextures || _textures.Count + _images.Count >= 1024 ||
                _remainingTextureReads <= 0 || _remainingPixels <= 0 || _remainingLogical <= 0)
            {
                _textureBudgetFailures++;
                throw new InvalidDataException();
            }
            _remainingTextureReads--;
            var bytes = assets.ReadTexture(path) ??
                (path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                    ? WallpaperBuiltinTextures.Read(path["materials/".Length..^4], cancellation) : null) ??
                throw new FileNotFoundException();
            bool tex = bytes.Length >= 55 && bytes.AsSpan().StartsWith("TEXV"u8);
            int flags = tex ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22)) : 0;
            int format = tex ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(18)) : 0;
            if ((flags & 4) != 0 || mip != 0 && (!tex || format is not (4 or 7)))
                throw new NotSupportedException();
            var result = WallpaperTexture.Decode(bytes, Math.Min(MaxImagePixels, _remainingLogical), cancellation,
                straightAlpha: true, blockCompressed: true, mip: mip) with
            {
                TextureFlags = flags,
                TextureFormat = format,
                StraightAlpha = true
            };
            _remainingLogical -= checked(result.Width * result.Height);
            if (result.Encoded) result = decode?.Invoke(result, cancellation) ?? throw new NotSupportedException();
            if (result.Encoded || result.Atlas != null || result.Stream != null) throw new NotSupportedException();
            if (componentMap && (flags >> 20 & 15) == 8 && result is { BlockCompressed: true, BlockBytes: 16 })
            {
                // BC3's first eight bytes per block are exactly the BC4 data
                // for alpha. The emissive-only mask never reads a color channel.
                byte[] blocks = GC.AllocateUninitializedArray<byte>(result.Data.Length / 2);
                for (int i = 0; i < blocks.Length; i += 8)
                {
                    if ((i & 65535) == 0) cancellation.ThrowIfCancellationRequested();
                    result.Data.AsSpan(i * 2, 8).CopyTo(blocks.AsSpan(i, 8));
                }
                result = result with { Data = blocks, BlockBytes = 8, AlphaBlocks = true };
            }
            if (!ReserveTexture(result)) throw new InvalidDataException();
            _newTextures.Add((key, false));
            _meshTextureCount++;
            return _textures[key] = result;
        }
    }
}
