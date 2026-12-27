using System;

namespace WinExSpectrumTest.Service;

internal sealed partial record WallpaperScene
{
    internal bool MixedDepth => CameraTrack == null && SharesDepth(Layers, Meshes, DynamicPlan);

    // Intermediates never bind D32. A 3D scene has only one projection.
    // Even on a 2D canvas the standard fixed-function path is sufficient
    // unless one projection can test a value written by the other.
    private static bool SharesDepth(ReadOnlySpan<WallpaperLayer> layers, WallpaperMesh[] meshes, WallpaperDynamicPlan? dynamicPlan)
    {
        bool testOrtho = false, writeOrtho = false, testPerspective = false, writePerspective = false;
        void Include(bool test, bool write, bool perspective, bool variable = false)
        {
            if (!perspective || variable)
            {
                testOrtho |= test;
                writeOrtho |= write;
            }
            if (perspective || variable)
            {
                testPerspective |= test;
                writePerspective |= write;
            }
        }
        foreach (var layer in layers)
            if (layer.Particle is { } particle)
                Include(particle.DepthTest, particle.DepthWrite, particle.FocalScale > 0);
            else
                Include(layer.ImageDepth.Test, layer.ImageDepth.Write, layer.Plane.Enabled);
        if (dynamicPlan is { Limit: > 0 } plan)
            foreach (var template in plan.Templates)
                if (template.Particle is { } particle)
                    Include(particle.DepthTest, particle.DepthWrite, particle.FocalScale > 0, particle.FocalScale == 0);
                else
                    Include(template.ImageDepth.Test, template.ImageDepth.Write, false, variable: true);
        foreach (var mesh in meshes)
            foreach (var part in mesh.Parts)
                Include(part.Material.DepthTest, part.Material.DepthWrite, mesh.Perspective, mesh.PerspectiveInput != null);
        return testOrtho && writePerspective || testPerspective && writeOrtho;
    }

    private sealed partial class Loader
    {
        private void PrepareCanvasDepth(WallpaperLayer[] layers, WallpaperMesh[] meshes)
        {
            if (_cameraTrack != null || !SharesDepth(layers, meshes, _dynamicPlan)) return;
            PrepareCanvasMeshDepth(meshes);

            // Compile only the final image operator, never a pass that
            // produces a local texture (including a lit source read).
            foreach (var layer in layers)
            {
                if (!layer.ImageDepth.Enabled || layer.Passes.Length == 0) continue;
                var terminal = layer.Passes[^1];
                if (terminal is WallpaperSequence sequence) terminal = sequence.Operators[^1];
                if (terminal is WallpaperDialect shader) PrepareCanvasImage(shader);
            }
            if (_dynamicPlan is { Limit: > 0 } dynamicPlan)
                foreach (var template in dynamicPlan.Templates)
                    if (template.ImageDepth.Enabled && template.Shader != null)
                        PrepareCanvasImage(template.Shader);
        }

        private void PrepareCanvasImage(WallpaperDialect shader)
        {
            if (shader.CanvasProgram != null || _compilerUnavailable) return;
            try
            {
                shader.CanvasProgram = WallpaperDialectCompiler.Compile(shader.Instructions, shader.Constants.Length,
                    shader.TextureMask, shader.Samples, cancellation, WallpaperDialectStage.CanvasImage);
            }
            catch (Exception error) when (error is NotSupportedException or System.IO.InvalidDataException)
            {
                _compilerUnavailable = true;
                Record(-1, null, -1, "", WallpaperSceneLimitations.Material,
                    "Canvas depth shader unavailable.", stage: WallpaperDiagnosticStage.Lowering);
            }
        }
    }
}
