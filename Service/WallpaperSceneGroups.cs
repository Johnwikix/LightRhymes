using System;
using System.Collections.Generic;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

// Members use indices in the final, expanded layer array. Their local layouts
// share scripts, joints and curves with the world-space hit-test hierarchy.
internal sealed record WallpaperCanvas(int Parent, double Width, double Height,
    double CenterX, double CenterY, WallpaperCanvasMember[] Members);

internal readonly record struct WallpaperCanvasMember(int Index, WallpaperScriptLayout Layout);

internal sealed partial record WallpaperScene
{
    internal WallpaperCanvas[] Groups { get; init; } = [];

    private sealed partial class Loader
    {
        private bool IsGroup(WallpaperObjectIr node) =>
            node.Model is { Source: WallpaperLayerSource.Compose, Texture: null, TextureBinding: null,
                ImageProgram: null, Model.Origin: WallpaperAssetOrigin.Installation,
                Material.Origin: WallpaperAssetOrigin.Installation, Graph.Steps: [{ Shader: "composelayer" }] } model &&
            node.Id is int id && _parentIds.Contains(id) && ReferenceEquals(_objects.GetValueOrDefault(id), node) &&
            Field(node.Instance, "copybackground").ValueKind == JsonValueKind.False &&
            !Enabled(model.Model.Data, "projectlayer") && Empty(Field(node.Instance, "children")) &&
            Empty(Field(node.Instance, "project")) && Empty(Field(node.Instance, "scene")) &&
            Empty(Field(node.Instance, "file"));

        private WallpaperObjectIr? GroupAncestor(WallpaperObjectIr node)
        {
            // ReadPose rejects cycles and longer paths. Keep this independent
            // traversal bounded even for an omitted or malformed controller.
            for (int i = 0; i < 32 && node.ParentId is int id; i++)
            {
                if (_objects.GetValueOrDefault(id) is not { } parent) break;
                if (IsGroup(parent)) return parent;
                node = parent;
            }
            return null;
        }

        private WallpaperCanvas[] PlanGroups(WallpaperLayer[] layers, WallpaperMesh[] meshes,
            WallpaperObjectIr[] objects)
        {
            List<WallpaperCanvas>? groups = null;
            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (layer.Source != WallpaperLayerSource.Group) continue;
                var root = objects[layer.SourceIndex];
                // The isolated surface is shared with immediate snapshots.
                // A second capture, shared depth or runtime reordering would
                // require another lifetime. Leave the original draws intact.
                if (_dynamicPlan != null || meshes.Length != 0 || _cameraTrack != null || layer.Plane.Enabled ||
                    GroupAncestor(root) != null || layer.Layout is not { } layout ||
                    !TryMembers(layers, objects, root, layout.Pose, out var members))
                {
                    Report(root, WallpaperSceneLimitations.UnsupportedObject,
                        "Cannot isolate this composition. Drawing its children in scene space.", skipped: true);
                    continue;
                }
                (groups ??= []).Add(new(i, layout.Width, layout.Height,
                    layout.Width * layout.Anchor.X, layout.Height * layout.Anchor.Y, members));
            }
            return groups?.ToArray() ?? [];
        }

        private bool TryMembers(WallpaperLayer[] layers, WallpaperObjectIr[] objects, WallpaperObjectIr root,
            WallpaperScriptPose boundary, out WallpaperCanvasMember[] members)
        {
            members = [];
            List<WallpaperCanvasMember> ordered = [];
            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if ((uint)layer.SourceIndex >= objects.Length) return false;
                if (!ReferenceEquals(GroupAncestor(objects[layer.SourceIndex]), root)) continue;
                if (layer.Source is not (WallpaperLayerSource.Image or WallpaperLayerSource.Fill) ||
                    layer.Layout is not { } layout || layer.ImageDepth.Enabled || layer.ColorBlendMode != 0 ||
                    layer.Lighting != null || layer.Plane.Enabled || layer.Quad != null ||
                    layer.Particle is { Refract: true } or { DepthTest: true } or { DepthWrite: true } or
                        { Rope.WorldEnd: true } or { Rope.Cursor: true } ||
                    Relative(layout.Pose, boundary, 0) is not { CanTilt: false } pose) return false;
                if (layer.Particle is { } particle)
                    foreach (var point in particle.Attractions)
                        if (point.WorldPoint != null) return false;
                foreach (var pass in layer.Passes)
                    if (pass.Graph is { History: not null } or { Feedback.Length: > 0 }) return false;
                ordered.Add(new(i, layout with { Pose = pose }));
            }
            members = [.. ordered];
            return true;
        }

        private static WallpaperScriptPose? Relative(WallpaperScriptPose pose, WallpaperScriptPose boundary, int depth)
        {
            if (depth >= 32 || pose.Parent == null) return null;
            if (ReferenceEquals(pose.Parent, boundary))
                return pose.Attachment == null ? pose with { Parent = null } : null;
            return Relative(pose.Parent, boundary, depth + 1) is { } parent ? pose with { Parent = parent } : null;
        }
    }
}
