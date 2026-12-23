"""Blender assemblies shared by the street sets. All inputs use Y-up metres."""

from functools import lru_cache
from math import cos, sin, tau
import os
from pathlib import Path

import bpy
from mathutils import Matrix, Vector


X, Y, Z = Vector((1, 0, 0)), Vector((0, 1, 0)), Vector((0, 0, 1))


def blender(p):
    return p[0], -p[2], p[1]


@lru_cache(None)
def circle(n):
    return [(cos(tau * i / n), sin(tau * i / n)) for i in range(n)]


def chamfer(w, h, c):
    """Counterclockwise section with 45 degree strokes."""
    x, y = w / 2, h / 2
    if not c:
        return [(-x, -y), (x, -y), (x, y), (-x, y)]
    c = min(c, 0.95 * x, 0.95 * y)
    return [(-x + c, -y), (x - c, -y), (x, -y + c), (x, y - c), (x - c, y), (-x + c, y), (-x, y - c), (-x, -y + c)]


def basis(axis):
    z = Vector(axis).normalized()
    x = (Y if abs(z.y) < 0.96 else Z).cross(z).normalized()
    return x, z.cross(x), z


def rounded_path(path, radius, steps=6):
    """Round elbows with tangent quadratic segments, preserving both endpoints."""
    points = list(map(Vector, path))
    yield points[0]
    for a, b, c in zip(points, points[1:], points[2:]):
        radius_here = min(radius, 0.45 * (b - a).length, 0.45 * (c - b).length)
        start = b + (a - b).normalized() * radius_here
        end = b + (c - b).normalized() * radius_here
        for i in range(steps + 1):
            t = i / steps
            yield start.lerp(b, t).lerp(b.lerp(end, t), t)
    yield points[-1]


class Part:
    """A named editable mesh per mechanical assembly, sharing ring vertices."""

    def __init__(self, group, origin=(0, 0, 0), yaw=0.0, actor=0):
        self.group = group
        self.origin = Vector(origin)
        self.actor = actor
        self.rotation = Matrix.Rotation(yaw, 3, "Y")
        self.reset()

    def reset(self):
        self.vertices, self.faces, self.slots = [], [], {}
        self.ids, self.smooth, self.uv = [], [], {}

    def points(self, positions):
        start = len(self.vertices)
        self.vertices.extend(blender(self.rotation @ Vector(p)) for p in positions)
        return range(start, len(self.vertices))

    def face(self, indices, mat, smooth=False, uv=None):
        if uv is not None:
            self.uv[len(self.faces)] = uv
        self.faces.append(tuple(indices))
        self.ids.append(self.slots.setdefault(mat, len(self.slots)))
        self.smooth.append(smooth)

    def finish(self, name):
        group = self.group
        if isinstance(group, str):
            scene = bpy.context.scene
            group = scene.collection.children.get(self.group)
            if group is None:
                group = bpy.data.collections.new(self.group)
                scene.collection.children.link(group)
        mesh = bpy.data.meshes.new(name)
        mesh.from_pydata(self.vertices, [], self.faces)
        for slot in self.slots:
            mesh.materials.append(bpy.data.materials[slot])
        mesh.polygons.foreach_set("material_index", self.ids)
        mesh.polygons.foreach_set("use_smooth", self.smooth)
        if self.uv:
            data = mesh.uv_layers.new(name="Atlas", do_init=False).data
            for face, corners in self.uv.items():
                for loop, uv in zip(mesh.polygons[face].loop_indices, corners):
                    data[loop].uv = uv
        mesh.update()
        obj = bpy.data.objects.new(name, mesh)
        obj.location = blender(self.origin)
        obj["MCH4 Actor"] = self.actor
        group.objects.link(obj)
        self.reset()
        return obj

    def loft(self, rings, mat, smooth=False, cap=True, loop=False):
        # Each contour is wound towards the next station of the sweep.
        sections = [self.points(points) for points in rings]
        n = len(sections[0])
        if loop:
            sections.append(sections[0])
        for j, (a, b) in enumerate(zip(sections, sections[1:])):
            coat = mat[j] if isinstance(mat, list) else mat
            for i in range(n):
                self.face((a[i - 1], a[i], b[i], b[i - 1]), coat, smooth)
        if cap and not loop:
            self.face(reversed(sections[0]), mat[0] if isinstance(mat, list) else mat)
            self.face(sections[-1], mat[-1] if isinstance(mat, list) else mat)

    def box(self, center, size, mat, cut=0, rotate=None, bevel=0):
        w, h, d = size
        # Small polished edges catch the practical lights in the foreground.
        # Keep signage, thin sheets and the distant building stock planar.
        if (
            not bevel
            and min(size) >= 0.038
            and max(size) >= 0.19
            and isinstance(self.group, str)
            and self.group.startswith(("02", "03", "04", "05", "06", "08"))
            and mat not in ("Glass", "Gasket", "Amber", "Warm slot", "Brake", "Ice", "Ruby", "Ivory")
        ):
            bevel = min(0.012, 0.12 * min(size))
        if bevel:
            bevel = min(bevel, 0.25 * min(size))
            cut = max(cut, bevel)
            profile = [(-d / 2, bevel), (-d / 2 + bevel, 0), (d / 2 - bevel, 0), (d / 2, bevel)]
        else:
            profile = [(-d / 2, 0), (d / 2, 0)]
        rings = []
        for z, inset in profile:
            outline = chamfer(w - 2 * inset, h - 2 * inset, cut - 0.55 * inset)
            ring = [Vector((x, y, z)) for x, y in outline]
            if rotate is not None:
                ring = [rotate @ p for p in ring]
            rings.append([Vector(center) + p for p in ring])
        self.loft(rings, mat)

    def beam(self, a, b, width, depth, mat, cut=0):
        a, b = Vector(a), Vector(b)
        x, y, _ = basis(b - a)
        outline = chamfer(width, depth, cut)
        self.loft([[p + x * u + y * v for u, v in outline] for p in (a, b)], mat)

    def lens(self, center, width, height, mat, bevel=0.012):
        # Flush luminous insert facing +Z. Avoid adding hidden luminous
        # back faces or side walls to the DXR emitter distribution.
        x, y, z = center
        self.face(self.points((x + u, y + v, z) for u, v in chamfer(width, height, bevel)), mat)

    def lathe(self, center, axis, profile, mat, sides=24, smooth=True, loop=False):
        # Ordered pairs are (axial station, radius). A closed profile winds
        # from back to front on the outer skin and returns through the bore.
        x, y, z = basis(axis)
        spokes = [x * u + y * v for u, v in circle(sides)]
        self.loft([[Vector(center) + z * s + p * r for p in spokes] for s, r in profile], mat, smooth, loop=loop)

    def rod(self, a, b, radius, mat, sides=12):
        a, b = Vector(a), Vector(b)
        self.lathe(a, b - a, [(0, radius), ((b - a).length, radius)], mat, sides)

    def bolt(self, p, axis, radius=0.025, mat="Brass"):
        self.lathe(
            p,
            axis,
            [(-0.1 * radius, radius), (0.55 * radius, radius), (0.72 * radius, 0.78 * radius)],
            mat,
            6,
            smooth=False,
        )

    def pipe(self, path, radius, mat, sides=12, bend=0.0, steps=6):
        path = list(rounded_path(path, bend, steps)) if bend else list(map(Vector, path))
        # Parallel transport the cross-section to avoid twisting at vertical bends.
        x = basis(path[1] - path[0])[0]
        rings = []
        for i, p in enumerate(path):
            tangent = (path[min(i + 1, len(path) - 1)] - path[max(0, i - 1)]).normalized()
            y = tangent.cross(x).normalized()
            x = y.cross(tangent)
            rings.append([p + radius * (x * u + y * v) for u, v in circle(sides)])
        self.loft(rings, mat, True)

    def arc(self, center, inner, outer, a, b, thickness, mat, steps, bevel=0):
        # The axial and radial axes span a section facing increasing angle.
        ring = chamfer(thickness, outer - inner, bevel)
        rings = []
        for j in range(steps + 1):
            t = a + (b - a) * j / steps
            radial = Vector((cos(t), sin(t), 0))
            rings.append([Vector(center) + radial * ((inner + outer) / 2 + r) + Z * z for z, r in ring])
        self.loft(rings, mat)


def cable(part, a, b, sag, radius, mat="Gasket", segments=24):
    path = []
    for i in range(segments + 1):
        t = i / segments
        path.append(Vector(a).lerp(Vector(b), t) - Y * (4 * sag * t * (1 - t)))
    part.pipe(path, radius, mat, 8)


@lru_cache(None)
def lettering(text, chinese):
    """Flatten the shop's own lettering into outlines once, offline."""
    curve = bpy.data.curves.new("Shop type", "FONT")
    curve.body = text
    curve.resolution_u = 3
    curve.space_character = 1.08
    if chinese:
        candidates = [
            os.environ.get("FOLIA_CJK_FONT"),
            "C:/Windows/Fonts/NotoSansSC-VF.ttf",
            "C:/Windows/Fonts/msyh.ttc",
            "C:/Windows/Fonts/simhei.ttf",
            "C:/Windows/Fonts/simsun.ttc",
        ]
        font_path = next((p for p in candidates if p and Path(p).is_file()), None)
        if not font_path:
            raise FileNotFoundError("No CJK font found. Set FOLIA_CJK_FONT or install a Windows CJK font.")
        curve.font = bpy.data.fonts.load(font_path, check_existing=True)
    obj = bpy.data.objects.new("Typeset", curve)
    bpy.context.scene.collection.objects.link(obj)
    mesh = bpy.data.meshes.new_from_object(obj.evaluated_get(bpy.context.evaluated_depsgraph_get()))
    mesh.calc_loop_triangles()
    coords = [v.co.xy.copy() for v in mesh.vertices]
    lo, hi = [Vector(tuple(f(c[k] for c in coords) for k in (0, 1))) for f in (min, max)]
    mid = (hi + lo) * 0.5
    result = [((v.x - mid.x) / (hi.x - lo.x), (v.y - mid.y) / (hi.y - lo.y)) for v in coords]
    tris = [tuple(tri.vertices) for tri in mesh.loop_triangles if tri.area > 1e-9]
    bpy.data.objects.remove(obj, do_unlink=True)
    bpy.data.meshes.remove(mesh)
    bpy.data.curves.remove(curve)
    return result, tris


def label(p, text, center, width, height, coat):
    x, y, z = center
    coords, triangles = lettering(text, not text.isascii())
    vs = p.points((x + u * width, y + v * height, z) for u, v in coords)
    for face in triangles:
        p.face([vs[i] for i in face], coat)
