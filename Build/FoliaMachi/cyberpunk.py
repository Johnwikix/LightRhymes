"""Night Shift. Invoke via Blender MCP with -- <scene.machi> <editable.blend>.

All design coordinates are MCH4 metres (+Y up, camera at +Z). The saved
Blender scene uses +Z up, includes the DXR spots and a 55 mm inspection camera.
The train is parked on the viaduct in Blender. Its translation is removed on
export, leaving the runtime free to slide it along the inclined track.
"""

from array import array
from collections import Counter
from functools import lru_cache
from math import acos, atan, cos, pi, radians, sin, tau
from pathlib import Path
from random import Random
from struct import Struct, pack, unpack
import sys

import bpy
from mathutils import Matrix, Vector


X, Y, Z = Vector((1, 0, 0)), Vector((0, 1, 0)), Vector((0, 0, 1))
EXTRACTOR = Vector((-5.96, 4.32, 0.25))
TRAIN = Vector((0, 6.98, -12))
TRACK = -atan(0.22)
CONTACT_HEIGHT = 8.213
CONTACT_RADIUS = .021
ACTORS = [(3, EXTRACTOR, Z), (5, Vector(), X), (6, Vector(), Z)]
SPOTS = [
    ((-3.42, 0.639, -1.92), (-3.41, 0.05, -1.52), "ff2337", 1.32, 1.82),
    ((-5.11, 1.95, 7.33), (-5.24, 0.74, 7.06), "ffb472", 1.5, 2.68),
    ((-4.98, 2.68, 2.48), (-5.5, 0.8, 1.65), "ffa248", 17.0, 5.8),
    ((-4.72, 2.68, 3.64), (-3.76, 0.08, 4.85), "ff5621", 32, 6.9),
    ((4.90, 2.62, 0.42), (5.90, 1.23, -0.41), "54ecff", 11, 4.9),
    ((4.64, 2.69, 1.27), (3.38, 0.12, 4.72), "18dbff", 27, 7.8),
    ((3.81, 0.93, 8.59), (3.76, 0.04, 8.98), "ff1029", 2.72, 2.23),
    ((-3.72, 0.64, 5.41), (-3.68, 0.05, 5.76), "ff1036", 1.48, 1.91),
    ((3.97, 4.51, 12.52), (4.2, 1.01, 8.4), "71bfff", 19.2, 8.5),
    ((-4.19, 4.54, 8.11), (-3.54, 0.94, 4.48), "ff894a", 28, 7.8),
    ((-3.08, 4.67, -11.4), (-2.15, 0.05, -12.22), "ff635a", 37, 8.5),
    ((3.32, 4.64, -10.6), (2.82, 0.19, -10.04), "58baff", 46, 8.1),
    ((-5.64, 4.31, -6.75), (-3.41, 0, -6.13), "f94369", 46.2, 8.3),
    ((5.55, 4.31, -8.18), (3.36, 0, -7.2), "88a2ff", 43.0, 8.8),
    ((-4.13, 4.72, 8.11), (-2.67, 0, 10.85), "ff8b45", 36.7, 8.9),
    ((3.97, 4.72, 12.60), (2.67, 0, 13.85), "38cfff", 25.0, 7.5),
]


def blender(p):
    return p[0], -p[2], p[1]


def machi(p):
    return p[0], p[2], -p[1]


def linear(rgb):
    def convert(c):
        return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4

    return tuple(convert(b / 255) for b in bytes.fromhex(rgb))


def paint(name, rgb, rough, metal=0.0, kind=0, gain=0.0, band=-1, meter=0):
    mat = bpy.data.materials.new(name)
    mat["MCH4 Material"] = kind
    mat["MCH4 Gain"] = gain
    mat["Spectrum Band"] = band
    mat["Spectrum Meter"] = meter
    mat.diffuse_color = (*linear(rgb), 1.0)
    mat.roughness, mat.metallic = rough, metal
    shader = next(node for node in mat.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
    shader.inputs["Base Color"].default_value = mat.diffuse_color
    shader.inputs["Metallic"].default_value = metal
    shader.inputs["Roughness"].default_value = rough
    if kind == 1:
        shader.inputs["Transmission Weight"].default_value = 1.0
        shader.inputs["IOR"].default_value = 1.5
    if kind == 13:
        shader.inputs["Coat Weight"].default_value = 1.0
    if gain:
        shader.inputs["Emission Color"].default_value = mat.diffuse_color
        shader.inputs["Emission Strength"].default_value = gain
    return mat


def palette():
    paint("Indigo steel", "202c43", 0.46, 0.78)
    paint("Armour", "273548", 0.55, 0.24)
    paint("Gasket", "101626", 0.70)
    paint("Terrace", "151c30", 0.68, 0.16)
    paint("Lacquer", "67273d", 0.40, 0.22)
    paint("Mulberry", "38213d", 0.41, 0.21)
    paint("Burnt copper", "a55f47", 0.37, 0.79)
    paint("Brass", "c99568", 0.35, 0.86)
    paint("Rim", "668088", 0.33, 0.88)
    paint("Nickel", "a8c3c6", 0.28, 0.90)
    paint("Zinc", "4b5c72", 0.51, 0.76)
    paint("Patina", "2f5359", 0.42, 0.69)
    paint("Enamel", "275461", 0.36, 0.20)
    paint("Aubergine", "302445", 0.49, 0.14)
    paint("Coach", "a8bfc7", 0.31, 0.35, kind=13)
    paint("Rail turquoise", "11727d", 0.27, 0.32, kind=13)
    paint("Safety glass", "a7c9d2", 0.06, kind=1)
    paint("Car lining", "e7ded2", 0.51)
    paint("Transit moquette", "226071", 0.83)
    paint("Cabin opal", "ffe2ba", 0.42, kind=11, gain=5.8)
    paint("Cabin daylight", "e0f8ff", 0.42, kind=11, gain=4.2)
    paint("Tail lens", "ff293e", 0.29, kind=11, gain=3.65)
    paint("Cab lacquer", "20636a", 0.24, 0.32, kind=13)
    paint("Commuter", "252738", 0.81)
    paint("Camel coat", "996246", 0.77)
    paint("Complexion", "bb8664", 0.69)
    paint("Glass", "111b32", 0.21, 0.36)
    paint("Deck", "344054", 0.58, 0.60, 4)
    paint("Concrete", "282f43", 0.73, 0.04, 9)
    paint("Asphalt", "464653", 0.75, kind=22)
    paint("Resurfaced", "353742", 0.77, kind=22)
    paint("Crack seal", "161b28", 0.70, kind=22)
    paint("Cast", "575559", 0.61, 0.46, 15)
    paint("Stucco", "786e69", 0.79, 0.03, 14)
    paint("Cement", "515465", 0.76, 0.02, 15)
    paint("Tiles", "909799", 0.41, 0.02, 16)
    paint("Putty", "bdb7aa", 0.46, 0.14)
    paint("Ochre", "e19036", 0.41, 0.22)
    paint("Rust", "a93c2d", 0.48, 0.23)
    paint("Jade", "15888a", 0.36, 0.32)
    paint("Taxi", "e9b440", 0.57, kind=4)
    paint("Paint", "c4c3b2", 0.61, kind=4)
    paint("Tyre", "1b1d23", 0.70)
    paint("Vinyl", "79282c", 0.54)
    paint("Ivory", "ffe1a7", 0.4, kind=23, gain=1.65)
    paint("Sodium", "ff782a", 0.4, kind=23, gain=1.70)
    paint("Ruby", "ff1936", 0.4, kind=23, gain=2.2)
    paint("Aqua", "52eaff", 0.4, kind=23, gain=1.85)
    paint("Fluorescent", "b1f7ff", 0.4, kind=23, gain=1.15)
    paint("Amber", "ffc083", 0.40, kind=3, gain=0.50)
    paint("Warm slot", "ffc083", 0.41, kind=3, gain=0.25)
    paint("Brake", "ff3745", 0.42, kind=3, gain=0.38)
    paint("Pilot", "756bff", 0.45, kind=23, gain=0.66)
    paint("Gutter", "26e8de", 0.44, kind=23, gain=0.68)
    paint("Scarlet", "ff465b", 0.41, kind=23, gain=0.81)
    paint("Ice", "6acbff", 0.39, kind=23, gain=0.62)
    paint("Orchid", "df5bff", 0.40, kind=23, gain=0.68)
    paint("Rose", "fc4686", 0.39, kind=23, gain=0.75)
    paint("Beacon", "ff9b52", 0.38, kind=23, gain=0.73)
    paint("Cold window", "69afff", 0.42, kind=23, gain=0.38)
    paint("Rose window", "fd599a", 0.42, kind=23, gain=0.38)
    paint("Distant rib", "427dba", 0.44, kind=23, gain=0.25)
    paint("Fading rib", "365288", 0.44, kind=23, gain=0.19)
    paint("Lyric UV", "000000", 0.45, kind=8)
    # Material 23 has separate band and meter fields. The band determines
    # frequency, the meter selects direct, grouped or total power and row.
    ramp = (
        "ffc075",
        "ffca89",
        "ffd299",
        "ffd9ab",
        "ffe1bc",
        "ffe9d0",
        "fff1e1",
        "f2f2e5",
        "d8f5ef",
        "c2f8fb",
        "a9f9ff",
        "8ef4ff",
        "76eeff",
        "5ee7ff",
        "4adfff",
        "40d6ff",
        "42caff",
        "48bcff",
        "54aeff",
    )
    for i, color in enumerate(ramp):
        paint(f"Diner {i:02}", "ff7327", 0.36, kind=23, gain=0.95, band=i, meter=33)
        paint(f"Swap {i:02}", "38ecff", 0.36, kind=23, gain=1.04, band=i, meter=34)
        for row in range(5):
            paint(f"Rail {i:02}.{row}", color, 0.36, kind=23, gain=1.12, band=i, meter=1 + row)
    for group, color in enumerate(("ff9567", "ffdf97", "95ecff", "82aaff")):
        for row in range(5):
            paint(f"Peak {group}.{row}", color, 0.36, kind=23, gain=1.20, meter=6 + 5 * group + row)
    for k in range(7):
        paint(f"Power {k}", "ffb65c", 0.36, kind=23, gain=1.06, meter=26 + k)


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
        curve.font = bpy.data.fonts.load("C:/Windows/Fonts/NotoSansSC-VF.ttf", check_existing=True)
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


def pavement():
    p = Part("01 - Road works")
    patches = [(-2.61, 7.15, 1.82, 3.2), (2.25, 14.7, 1.37, 2.5), (-2.0, -0.5, 1.84, 2.14)]
    # Inlay the repairs in one shared grid. Raised patch walls stay dark under snow.
    xs = sorted({-30, 30} | {x + s * w / 2 for x, _, w, _ in patches for s in (-1, 1)})
    zs = sorted({-77, 138} | {z + s * h / 2 for _, z, _, h in patches for s in (-1, 1)})
    rows = [p.points((x, 0, z) for x in xs) for z in zs]
    for j, (low, high) in enumerate(zip(rows, rows[1:])):
        cz = (zs[j] + zs[j + 1]) / 2
        for i, (a, b) in enumerate(zip(xs, xs[1:])):
            cx = (a + b) / 2
            repaired = any(abs(cx - x) < w / 2 and abs(cz - z) < h / 2 for x, z, w, h in patches)
            p.face((high[i], high[i + 1], low[i + 1], low[i]), "Resurfaced" if repaired else "Asphalt")
    # Individual slabs, cast kerbs and a recessed loading bay.
    for side in (-1, 1):
        for j in range(-20, 23):
            z = j * 1.2 + 0.6
            if -17 < z < -10:
                continue
            x = 5.75 if side > 0 and 3.6 < z < 10.8 else 4.30
            p.box((side * (x + 0.094), 0.068, z), (0.184, 0.144, 1.188), "Cement", 0.012)
            p.box((side * (x + 9.19) / 2, 0.054, z), (9 - x, 0.166, 1.195), "Concrete")
            if z < 15:
                for k in range(3):
                    p.box((side * (x + 0.48), 0.14, z + (k - 1) * 0.4), (0.39, 0.01, 0.39), "Taxi")
                    for l in range(4):
                        p.box(
                            (side * (x + 0.35 + 0.085 * l), 0.15, z + (k - 1) * 0.4), (0.027, 0.013, 0.32), "Ochre"
                        )
            if j % 3 == 0:
                p.box((side * (x - 0.18), 0.004, z), (0.30, 0.01, 0.58), "Gasket")
                for k in range(12):
                    p.box((side * (x - 0.18), 0.012, z + (k - 5.5) * 0.047), (0.31, 0.016, 0.019), "Cast")
    for z in (3.6, 10.8):
        p.box((5.13, 0.068, z), (1.27, 0.144, 0.185), "Cement", 0.018)
    p.finish("Drain grates, kerbstones and tactile paving")
    rng = Random(71)

    def stripe(x, z, width, length, mat):
        # Missing chips and worn edges in the thermoplastic, visible at grazing incidence.
        count = max(3, int(length / 0.11))
        for k in range(count):
            if rng.random() < 0.055:
                continue
            a = z - length * 0.5 + k * length / count
            b = a + length / count
            inset = width * rng.uniform(0.32, 0.50)
            p.face(
                p.points(
                    [
                        (x - inset, 0.003, b),
                        (x + width * 0.5, 0.003, b),
                        (x + inset, 0.003, a),
                        (x - width * 0.5, 0.003, a),
                    ]
                ),
                mat,
            )

    for s in (-1, 1):
        for j in range(-7, 9):
            stripe(s * 3.09, j * 3.4 + 0.5, 0.088, 2.82, "Taxi")
        for j in range(3):
            stripe(s * (2.02 + 0.81 * j), 11.35, 0.44, 2.02, "Paint")
        for j in range(5):
            stripe(s * (0.42 + 0.81 * j), -7.55, 0.44, 2.26, "Paint")
    for z in (-9, -3.8, 2.25, 7.5, 16.8, 22):
        stripe(0.13, z, 0.082, 1.55, "Paint")
    for x, z in ((-1.98, 13.12), (2.27, 4.58), (-2.5, -5.12), (1.38, 22.9)):
        p.lathe((x, 0, z), Y, [(-0.014, 0.436), (0.008, 0.436), (0.012, 0.401)], "Cast", 40, False)
        p.lathe((x, 0.013, z), Y, [(0, 0.379), (0.006, 0.379)], "Gasket", 40)
        for i in range(-7, 8):
            length = (0.353**2 - (i * 0.046) ** 2) ** 0.5
            p.box((x + i * 0.046, 0.019, z), (0.033, 0.006, length * 2), "Cast")
        for i in range(-3, 4):
            p.box((x, 0.024, z + i * 0.084), (0.44, 0.005, 0.012), "Cast")
    p.finish("Patched road paint and ribbed access covers")
    for x, z, w, h in patches:
        for k in range(4):
            # Flat asphalt ribbons take the same snow cover as the patch.
            # Stagger intersecting runs above the 3 mm road markings.
            start = Vector((x + w * rng.uniform(-0.49, 0.49), 0.004 + 0.0005 * k, z + h * rng.uniform(-0.49, 0.49)))
            edge = X * 0.0065
            left, right = p.points((start - edge, start + edge))
            for j in range(11):
                end = start + Vector((rng.uniform(-0.14, 0.14), 0, rng.uniform(0.04, 0.15)))
                # Z advances monotonically. Shared X sections keep the bends watertight.
                next_left, next_right = p.points((end - edge, end + edge))
                p.face((left, next_left, next_right, right), "Crack seal")
                left, right = next_left, next_right
                start = end
    for j in range(56):
        x = rng.choice((-1, 1)) * rng.uniform(3.35, 4.2)
        z = rng.uniform(-8, 10)
        if x < 0 or z < 3.2:
            p.box(
                (x, 0.009, z),
                (rng.uniform(0.045, 0.14), 0.01, rng.uniform(0.06, 0.19)),
                rng.choice(("Putty", "Rust", "Brass", "Zinc")),
                rotate=Matrix.Rotation(rng.random() * pi, 3, "Y"),
            )
    p.finish("Bitumen seams and discarded paper")


def tenements():
    # Local +Z faces the street on both sides. Behind the retail spaces are
    # separate service entrances and narrow flats with retrofitted AC units.
    rng = Random(923)
    for s in (-1, 1):
        p = Part("02 - Walk ups", (s * 6.48, 0, 0), -s * pi / 2)
        for j, x in enumerate((-6.6, 0, 6.6, 13.2, 19.8)):
            wall = ("Cement", "Stucco", "Tiles", "Cast")[(j + s) % 4]
            if s > 0 and j == 0:
                # The line cuts diagonally past the north-east corner.
                # Step the residential wing back above the rail corridor.
                p.box((x, 14.3, -4.52), (6.57, 10.30, 8.88), wall)
                p.box((x, 4.08, -4.52), (6.57, 1.06, 8.88), wall)
                p.box((x + 0.93, 6.87, -1.26), (4.71, 4.56, 2.36), wall)
            else:
                p.box((x, 11.5, -4.52), (6.57, 15.9, 8.88), wall)
            p.box((x, 1.76, -5.75), (6.57, 3.55, 7.4), "Cement")
            if j != 1:
                p.box((x, 1.82, -0.24), (6.52, 3.62, 0.40), "Armour")
                for k in range(24):
                    p.box(
                        (x - 0.47, 0.27 + k * 0.118, -0.022),
                        (4.63, 0.108, 0.094),
                        "Zinc" if k % 7 else "Armour",
                        0.009,
                    )
                p.box((x + 2.34, 1.3, 0.04), (1.02, 2.36, 0.10), "Patina", 0.035)
                p.box((x + 2.34, 1.66, 0.10), (0.71, 0.77, 0.05), "Glass")
                p.rod((x + 2.66, 0.94, 0.16), (x + 2.66, 1.28, 0.16), 0.019, "Rim")
                p.lens((x + 2.34, 2.66, 0.04), 0.85, 0.062, "Warm slot")
                p.box((x - 0.45, 3.38, 0.09), (5.1, 0.62, 0.24), "Lacquer" if j == 0 else "Gasket")
                label(
                    p,
                    ("FREIGHT", "", "LOCKERS", "MOTEL", "GARAGE")[j],
                    (x - 0.45, 3.38, 0.221),
                    2.7,
                    0.33,
                    "Warm slot" if j % 2 else "Cold window",
                )
            for sign in (-1, 1):
                p.box((x + sign * 3.073, 1.81, -0.02), (0.4, 3.64, 0.53), wall, 0.024)
            p.box((x, 3.62, 0.13), (6.62, 0.25, 0.76), "Concrete")
            for floor in range(4):
                y = 4.96 + floor * 3.04
                for k in range(3):
                    u = x + (k - 1) * 1.97
                    p.box((u, y, -0.037), (1.67, 1.94, 0.18), "Armour")
                    for wing in (-1, 1):
                        tint = rng.choice(("Glass", "Glass", "Glass", "Warm slot", "Cold window"))
                        p.lens((u + wing * 0.393, y, 0.059), 0.744, 1.78, tint, 0)
                        if tint != "Glass":
                            for l in range(rng.randrange(3, 13)):
                                p.box((u + wing * 0.393, y + 0.84 - l * 0.104, 0.078), (0.75, 0.059, 0.05), wall)
                    p.box((u, y - 0.34, 0.091), (1.69, 0.08, 0.091), "Zinc")
                    p.box((u, y - 0.99, 0.101), (1.85, 0.106, 0.29), "Concrete")
                if (floor + j) % 2:
                    p.box((x, y - 0.92, 0.5), (5.72, 0.17, 1.35), "Cement")
                    for k in range(17):
                        p.rod(
                            (x - 2.72 + 0.34 * k, y - 0.86, 1.14),
                            (x - 2.72 + 0.34 * k, y + 0.21, 1.14),
                            0.016,
                            "Rim",
                            6,
                        )
                    p.rod((x - 2.85, y + 0.21, 1.14), (x + 2.85, y + 0.21, 1.14), 0.038, "Rim", 8)
                else:
                    for u in (x - 1.83, x + 1.91):
                        p.box((u, y - 0.62, 0.34), (1.06, 0.65, 0.51), "Putty", 0.05)
                        p.lathe((u + 0.12, y - 0.62, 0.60), Z, [(0, 0.29), (0.035, 0.29)], "Gasket", 16)
                        for n in range(10):
                            p.box((u + 0.12, y - 0.86 + n * 0.052, 0.64), (0.62, 0.016, 0.023), "Rim")
                        p.pipe(
                            [
                                (u - 0.55, y - 0.61, 0.37),
                                (u - 0.77, y - 0.61, 0.37),
                                (u - 0.77, y - 1.25, 0.37),
                                (u - 0.77, y - 1.25, -0.13),
                            ],
                            0.038,
                            "Burnt copper",
                            8,
                            0.095,
                            3,
                        )
            for k in range(3):
                u = x - 3.18 + k * 0.156
                p.rod((u, 0.18, 0.29), (u, 12.5, 0.29), 0.062 if k else 0.084, "Patina" if k else "Cast")
                for m in range(7):
                    p.box((u, 0.55 + 1.67 * m, 0.22), (0.178, 0.065, 0.37), "Rim")
            p.finish(f"Block {s:+d} / lot {j}")
        for k in range(5):
            for j in range(3):
                cable(
                    p,
                    (-9.7 + 6.6 * j, 4.04 + 0.16 * k, 0.341),
                    (-3.1 + 6.6 * j, 4.04 + 0.16 * k, 0.341),
                    0.19 + 0.065 * k,
                    0.018 + 0.005 * (k % 2),
                    segments=12,
                )
                p.beam(
                    (-3.1 + 6.6 * j, 4.04 + 0.16 * k, 0),
                    (-3.1 + 6.6 * j, 4.04 + 0.16 * k, 0.41),
                    0.05,
                    0.06,
                    "Cast",
                )
        p.finish("Armoured service drops")


def canopy(p, warm):
    trim, bulb, bank = ("Vinyl", "Sodium", "Diner") if warm else ("Enamel", "Aqua", "Swap")
    p.box((0, 3.23, 0.19), (4.64, 0.87, 0.35), trim, 0.04, bevel=0.021)
    p.box((0, 2.91, 0.83), (4.73, 0.11, 1.67), "Zinc", 0.025)
    p.box((0, 2.855, 1.64), (4.75, 0.212, 0.13), trim, 0.013)
    p.box((0, 2.828, 1.711), (4.46, 0.103, 0.017), "Gasket")
    for j in range(19):
        p.lens(((j - 9) * 0.23, 2.828, 1.724), 0.211, 0.071, f"{bank} {j:02}", 0.003)
    for s in (-1, 1):
        p.beam((s * 2.23, 2.93, 1.47), (s * 2.23, 3.55, 0.34), 0.042, 0.047, "Rim")
        p.box((s * 2.24, 1.54, 0.134), (0.17, 2.81, 0.38), "Cast")
        p.box((s * 2.24, 0.48, 0.2), (0.22, 0.66, 0.35), trim)
        p.rod((s * 0.14, 2.77, 0.88), (s * 1.95, 2.77, 0.88), 0.033, "Ivory" if warm else "Fluorescent", 8)
    if warm:
        for j in range(29):
            p.box(
                ((j - 14) * 0.161, 3.16, 0.91),
                (0.16, 0.033, 1.63),
                trim if j % 7 not in (1, 2) else "Putty",
                rotate=Matrix.Rotation(0.275, 3, "X"),
            )
    else:
        p.lens((0, 3.57, 0.386), 4.46, 0.03, bulb)
    p.finish("Folded awning" if warm else "Weather hood")


def diner():
    p = Part("03 - Noodle counter", (-6.54, 0, 1.08), 1.06)
    canopy(p, True)
    p.box((0, 1.52, -1.32), (4.35, 2.82, 0.15), "Tiles")
    for s in (-1, 1):
        p.box((s * 2.10, 1.55, -0.67), (0.095, 2.8, 1.5), "Tiles")
    for j in range(3):
        p.box((0, 1.37 + 0.408 * j, -0.87), (3.86, 0.052, 0.59), "Rim")
        p.box((0, 1.331 + 0.408 * j, -0.661), (3.68, 0.02, 0.037), "Amber")
        for k in range(16):
            x = -1.68 + k * 0.22
            h = 0.14 + 0.043 * ((17 * k + j) % 4)
            p.lathe(
                (x, 1.401 + 0.408 * j, -0.81),
                Y,
                [(0, 0.081), (h, 0.081), (h + 0.013, 0.071)],
                ("Vinyl", "Ivory", "Patina", "Ochre", "Putty")[(k + j) % 5],
                10,
            )
    p.box((0, 0.59, -0.02), (4.19, 0.91, 0.77), "Lacquer", 0.044)
    for i in range(33):
        p.box((-2 + i * 0.125, 0.56, 0.38), (0.081, 0.81, 0.061), "Burnt copper")
    p.box((0, 1.06, 0.17), (4.43, 0.103, 1.05), "Brass", 0.016, bevel=0.01)
    p.box((0, 0.978, 0.49), (4.26, 0.038, 0.062), "Sodium")
    for i in range(4):
        x = -1.67 + i * 1.08
        p.lathe(
            (x, 0.14, 1.04), Y, [(0, 0.204), (0.04, 0.185), (0.085, 0.056), (0.58, 0.05), (0.61, 0.15)], "Rim", 16
        )
        p.lathe((x, 0.76, 1.04), Y, [(0, 0.208), (0.081, 0.215), (0.102, 0.193)], "Vinyl", 24)
        p.lathe((x, 0.397, 1.04), Y, [(0, 0.156), (0.025, 0.156), (0.025, 0.14), (0, 0.14)], "Rim", 16, loop=True)
        p.lathe((x, 1.12, 0.36), Y, [(0, 0.077), (0.086, 0.138), (0.094, 0.13), (0.036, 0.07)], "Putty", 16)
        for k in range(3):
            u = x + 0.21 + k * 0.083
            p.lathe(
                (u, 1.113, 0.142), Y, [(0, 0.036), (0.139, 0.038), (0.173, 0.02)], ("Rust", "Ochre", "Glass")[k], 8
            )
    p.finish("Stock, serving bowls, condiments and bolted stools")
    # Split doorway curtain and hand-written specials under the awning.
    for i, c in enumerate("深夜食堂"):
        x = -0.86 + 0.57 * i
        p.box((x, 2.376, 0.31), (0.536, 0.69, 0.035), "Vinyl", 0.015)
        label(p, c, (x, 2.38, 0.333), 0.374, 0.42, "Ivory")
    for i in range(6):
        x = -1.76 + i * 0.666
        p.box((x, 1.831, -0.473), (0.428, 0.568, 0.038), "Putty", 0.01)
        label(p, ("SOBA", "UDON", "MISO", "BEEF", "TEA", "RICE")[i], (x, 1.967, -0.448), 0.32, 0.084, "Lacquer")
        label(p, ("620", "680", "750", "920", "190", "290")[i], (x, 1.77, -0.448), 0.26, 0.105, "Gasket")
    for x in (-1.68, 1.68):
        p.rod((x, 2.51, 1.28), (x, 2.87, 1.28), 0.018, "Gasket")
        profile = [(k * 0.052, 0.115 + 0.102 * sin(k * pi / 12)) for k in range(13)]
        p.lathe((x, 1.91, 1.28), Y, profile, "Sodium", 20)
        for h, r in profile:
            p.lathe((x, 1.91 + h, 1.28), Y, [(-0.005, r + 0.006), (0.005, r + 0.006)], "Lacquer", 20)
        for y in (1.915, 2.54):
            p.lathe((x, y, 1.28), Y, [(-0.025, 0.126), (0.025, 0.126)], "Gasket", 12)
    p.finish("Noren, specials and rice paper lanterns")
    p = Part("03 - Noodle counter")
    p.box((-5.05, 4.155, 2.79), (0.94, 2.09, 0.25), "Lacquer", 0.09, bevel=0.025)
    for y in (3.64, 5.09):
        p.beam((-6.64, y, 2.79), (-5.05, y, 2.79), 0.081, 0.13, "Zinc")
    for j, c in enumerate("夜食"):
        label(p, c, (-5.05, 4.674 - 0.745 * j, 2.926), 0.692, 0.651, "Sodium")
    label(p, "NOODLES", (-5.05, 3.335, 2.928), 0.767, 0.152, "Ivory")
    p.box((-5.483, 4.155, 2.926), (0.024, 1.87, 0.032), "Ruby")
    p.finish("Enamel projecting sign")
    p = Part("03 - Noodle counter", EXTRACTOR)
    p.pipe([(-1.2, -1.07, -0.84), (0, -1.07, -0.84), (0, 0, -0.84), (0, 0, -0.07)], 0.218, "Zinc", 18, 0.45)
    p.lathe(
        (0, 0, 0), Z, [(-0.136, 0.465), (0.123, 0.465), (0.134, 0.403), (-0.146, 0.403)], "Cast", 32, loop=True
    )
    p.lathe((0, 0, 0), Z, [(-0.158, 0.407), (-0.121, 0.407)], "Gasket", 24)
    for j in range(7):
        p.rod((-0.36 + j * 0.12, -0.38, 0.136), (-0.36 + j * 0.12, 0.38, 0.136), 0.009, "Rim", 6)
    p.finish("Grease duct and wire guard")
    p = Part("03 - Noodle counter", EXTRACTOR, actor=3)
    for i in range(7):
        angle = i * tau / 7
        p.arc((0, 0, 0), 0.069, 0.391, angle, angle + 0.54, 0.057, "Rim", 6, 0.012)
    p.lathe((0, 0, 0), Z, [(-0.075, 0.114), (0.058, 0.114), (0.081, 0.08)], "Cast", 20)
    p.finish("Exhaust impeller [3]")


def exchange():
    p = Part("04 - Electric service", (6.67, 0, -0.27), -0.78)
    canopy(p, False)
    label(p, "VOLT", (-1.29, 3.37, 0.374), 1.33, 0.284, "Aqua")
    label(p, "24H", (-0.12, 3.368, 0.374), 0.706, 0.236, "Ivory")
    p.box((0, 1.4, -0.31), (4.35, 2.54, 0.72), "Enamel", 0.082)
    for j in range(6):
        for r in range(4):
            x = -1.117 + j * 0.547
            y = 0.506 + r * 0.54
            p.box((x, y, 0.104), (0.525, 0.517, 0.18), "Zinc", 0.041, bevel=0.014)
            p.lens((x, y, 0.201), 0.436, 0.409, "Gasket", 0.03)
            full = (j + 3 * r) % 7 not in (0, 4)
            if full:
                p.box((x, y - 0.03, 0.211), (0.377, 0.317, 0.106), "Armour", 0.018)
                p.pipe(
                    [(x - 0.11, y, 0.265), (x - 0.11, y, 0.353), (x + 0.11, y, 0.353), (x + 0.11, y, 0.265)],
                    0.018,
                    "Rim",
                    8,
                    0.033,
                    3,
                )
            p.lens((x, y + 0.149, 0.276), 0.226, 0.023, "Gutter" if full else "Brake")
            label(p, f"{j+6*r+1:02}", (x - 0.137, y - 0.134, 0.27), 0.067, 0.049, "Putty")
    p.box((-1.78, 1.35, 0.114), (0.612, 2.36, 0.341), "Putty", 0.03, bevel=0.016)
    p.lens((-1.78, 1.648, 0.292), 0.491, 0.74, "Glass")
    p.lens((-1.78, 1.764, 0.297), 0.32, 0.18, "Gutter")
    label(p, "TAP", (-1.78, 1.491, 0.297), 0.284, 0.112, "Aqua")
    p.box((-1.78, 1.14, 0.351), (0.337, 0.14, 0.18), "Gasket", 0.021)
    p.lens((-1.78, 1.16, 0.449), 0.241, 0.018, "Ice")
    for i in range(8):
        p.box((-1.78, 0.41 + i * 0.052, 0.295), (0.431, 0.021, 0.026), "Cast")
    p.pipe(
        [(-1.89, 0.843, 0.22), (-1.89, 0.36, 0.86), (-1.47, 0.36, 0.86), (-1.47, 1.36, 0.26)],
        0.032,
        "Gasket",
        10,
        0.21,
    )
    for u in (-2.016, 2.016):
        p.lathe((u, 0.14, 0.682), Y, [(0, 0.117), (0.09, 0.117), (0.115, 0.069), (0.85, 0.069)], "Ochre", 12)
        for h in (0.54, 0.748):
            p.lathe((u, h, 0.682), Y, [(0, 0.072), (0.085, 0.072)], "Gasket", 12)
    p.box((2.35, 1.27, 0.142), (0.42, 1.156, 0.56), "Cast", 0.04)
    for i in range(3):
        x = 2.21 + i * 0.096
        p.pipe(
            [
                (x, 1.83, 0.156),
                (x, 2.385 + i * 0.066, 0.156),
                (1.78, 2.385 + i * 0.066, 0.156),
                (1.78, 2.385 + i * 0.066, -0.53),
            ],
            0.026,
            "Zinc",
            8,
            0.081,
        )
    p.finish("Battery drawers, card reader and charging lead")
    p = Part("04 - Electric service", (5.33, 4.252, 3.43))
    p.box((0, 0, 0), (1.09, 2.165, 0.266), "Enamel", 0.12, bevel=0.026)
    for y in (-0.77, 0.87):
        p.box((0.85, y, 0), (1.69, 0.12, 0.12), "Zinc")
    p.arc((0, 0.526, 0.16), 0.381, 0.423, -0.85, 4.98, 0.039, "Aqua", 36)
    for x, y, u, v in [
        (0.074, 1.064, -0.157, 0.727),
        (-0.157, 0.727, 0.157, 0.781),
        (0.157, 0.781, -0.079, 0.433),
    ]:
        p.beam((x, y - 0.23, 0.17), (u, v - 0.23, 0.17), 0.071, 0.062, "Aqua")
    for j, c in enumerate("换电"):
        label(p, c, (0, -0.234 - j * 0.55, 0.146), 0.51, 0.504, "Fluorescent")
    p.box((1.37, 0, 0), (0.138, 2.19, 0.181), "Cast")
    p.finish("Exchange blade sign")
    p = Part("04 - Electric service", (5.83, 0, -4.65), -0.46)
    for x in (-0.77, 0.77):
        for j in range(4):
            p.lathe(
                (x, 0.158 + j * 0.209, 0),
                Y,
                [(0, 0.311), (0.025, 0.35), (0.183, 0.35), (0.201, 0.311), (0.2, 0.215), (0, 0.215)],
                "Tyre",
                20,
                loop=True,
            )
    p.box((0, 1.25, -0.71), (2.46, 2.31, 0.26), "Lacquer")
    for j in range(16):
        p.box((0, 0.27 + j * 0.127, -0.55), (2.33, 0.113, 0.136), "Zinc")
    p.lens((0, 2.17, -0.461), 1.67, 0.039, "Brake")
    p.finish("Tyre shop service hatch")


def wheel(p, center, r):
    p.lathe(
        center,
        X,
        [
            (-0.33 * r, 0.87 * r),
            (-0.27 * r, 0.98 * r),
            (0.23 * r, r),
            (0.33 * r, 0.89 * r),
            (0.33 * r, 0.63 * r),
            (-0.33 * r, 0.63 * r),
        ],
        "Tyre",
        28,
        loop=True,
    )
    p.lathe(center, X, [(-0.3 * r, 0.66 * r), (0.3 * r, 0.66 * r)], "Zinc", 24)
    for s in (-1, 1):
        p.lathe(center, X * s, [(0.3 * r, 0.52 * r), (0.34 * r, 0.52 * r)], "Gasket", 20)
        for j in range(6):
            p.beam(
                Vector(center) + X * (0.36 * s * r),
                Vector(center) + Vector((0.345 * s, sin(j * pi / 3) * 0.53, cos(j * pi / 3) * 0.53)) * r,
                0.108 * r,
                0.06 * r,
                "Rim",
            )
        p.lathe(center, X * s, [(0.3 * r, 0.21 * r), (0.39 * r, 0.19 * r)], "Nickel", 12)


def delivery_van():
    p = Part("05 - Refrigerated delivery", (4.79, 0, 6.30), -0.042)
    # A stepped cab, a separate insulated box and two independent rear doors.
    p.box((0, 0.47, 0), (1.53, 0.34, 4.01), "Gasket", 0.108)
    p.box((0, 1.322, 0.665), (1.845, 1.4, 2.81), "Coach", 0.112, bevel=0.052)
    p.loft(
        [
            [(x, y + h, z) for x, y in chamfer(w, height, 0.086)]
            for z, w, height, h in [
                (-2.1, 1.54, 0.57, 0.786),
                (-1.91, 1.766, 0.715, 0.845),
                (-1.42, 1.84, 0.818, 0.906),
                (-0.91, 1.744, 1.425, 1.18),
                (-0.751, 1.76, 1.45, 1.18),
            ]
        ],
        ["Zinc", "Jade", "Glass", "Jade"],
    )
    for z in (-1.423, 1.29):
        for s in (-1, 1):
            wheel(p, (s * 0.817, 0.344, z), 0.342)
            p.box((s * 0.931, 0.746, z), (0.081, 0.094, 0.95), "Tyre", 0.019)
    for s in (-1, 1):
        p.box((s * 0.816, 1.36, -1.115), (0.075, 0.771, 0.598), "Glass", 0.074)
        p.rod((s * 0.829, 1.126, -1.30), (s * 0.924, 1.278, -1.34), 0.029, "Gasket")
        p.box((s * 0.924, 1.342, -1.36), (0.113, 0.242, 0.122), "Armour", 0.04)
        p.box((s * 0.922, 1.21, 0.69), (0.019, 0.284, 2.64), "Jade")
        for j in range(6):
            p.box((s * 0.924, 1.64, -0.48 + 0.44 * j), (0.022, 0.41, 0.042), "Rim")
        for z in (-0.55, 0.42, 1.78):
            p.box((s * 0.946, 0.826, z), (0.018, 0.043, 0.159), "Amber")
        x = s * 0.412
        p.box((x, 1.362, 2.079), (0.803, 1.202, 0.073), "Putty", 0.042, bevel=0.012)
        p.box((x, 1.572, 2.131), (0.709, 0.558, 0.047), "Gasket", 0.053)
        p.lens((x, 1.572, 2.158), 0.643, 0.5, "Glass", 0.045)
        p.box((x, 1.136, 2.12), (0.809, 0.16, 0.021), "Jade")
        for y in (0.883, 1.718):
            p.box((s * 0.774, y, 2.151), (0.134, 0.078, 0.046), "Cast")
        p.rod((s * 0.112, 0.809, 2.177), (s * 0.112, 1.931, 2.177), 0.023, "Rim")
        p.box((s * 0.153, 1.038, 2.18), (0.167, 0.079, 0.056), "Armour", 0.011)
        p.box((s * 0.851, 0.864, 2.092), (0.144, 0.517, 0.111), "Gasket", 0.036)
        for j in range(6):
            p.lens((s * 0.851, 0.687 + j * 0.069, 2.153), 0.095, 0.049, "Ruby" if j != 1 else "Amber", 0.005)
        p.lens((s * 0.734, 1.977, 2.086), 0.182, 0.037, "Brake")
    p.box((0, 1.993, -0.34), (1.341, 0.39, 0.896), "Coach", 0.085, bevel=0.063)
    p.box((0, 0.476, 2.012), (1.895, 0.25, 0.238), "Armour", 0.061, bevel=0.023)
    p.lens((0, 0.528, 2.14), 0.48, 0.153, "Ochre")
    label(p, "K  67-29", (0, 0.526, 2.145), 0.41, 0.088, "Gasket")
    label(p, "COLD", (-0.44, 1.138, 2.135), 0.416, 0.102, "Putty")
    label(p, "-18 C", (0.438, 1.138, 2.135), 0.436, 0.096, "Putty")
    for s in (-1, 1):
        for y in (0.91, 1.891):
            p.box((s * 0.947, y, 0.587), (0.054, 0.059, 2.497), "Zinc", 0.012)
            p.box((s * 0.978, y, 0.587), (0.017, 0.013, 2.389), "Gasket")
        p.box((s * 0.95, 1.113, -0.437), (0.055, 0.194, 0.071), "Gasket", 0.018)
        for z in (-1.42, 1.29):
            p.box((s * 0.793, 0.254, z + 0.393), (0.312, 0.301, 0.042), "Tyre", 0.011)
        for z in (-0.48, 1.69):
            p.box((s * 0.945, 0.69, z), (0.034, 0.076, 0.167), "Ochre")
        for k in range(17):
            p.bolt((s * 0.931, 1.03, -0.608 + k * 0.152), X * s, 0.012, "Zinc")
    p.finish("Chilled produce van, rear step and door latches")


def scooter():
    p = Part("06 - Delivery bikes", (-3.687, 0, 4.43), -0.378)
    for z in (-0.662, 0.652):
        wheel(p, (0, 0.243, z), 0.242)
        for s in (-1, 1):
            p.rod((s * 0.115, 0.228, z), (s * 0.115, 0.62, z + 0.116), 0.032, "Rim", 10)
    p.box((0, 0.265, 0), (0.374, 0.106, 0.942), "Tyre", 0.036)
    p.box((0, 0.54, 0.38), (0.494, 0.368, 0.766), "Rust", 0.089, bevel=0.057)
    p.box((0, 0.778, 0.333), (0.449, 0.147, 0.773), "Gasket", 0.066, bevel=0.022)
    p.box((0, 0.683, -0.445), (0.459, 0.628, 0.209), "Rust", 0.063, Matrix.Rotation(0.26, 3, "X"), 0.034)
    p.rod((0, 0.669, -0.46), (0, 1.105, -0.357), 0.052, "Cast")
    p.rod((-0.39, 1.105, -0.357), (0.39, 1.105, -0.357), 0.028, "Tyre")
    for s in (-1, 1):
        p.pipe(
            [(s * 0.244, 1.115, -0.356), (s * 0.318, 1.307, -0.416), (s * 0.409, 1.307, -0.416)],
            0.014,
            "Nickel",
            8,
            0.04,
        )
        p.box((s * 0.412, 1.31, -0.414), (0.169, 0.108, 0.053), "Rim", 0.043)
        p.rod((s * 0.144, 0.298, 0.181), (s * 0.251, 0.013, 0.207), 0.016, "Cast", 8)
    p.box((0, 0.872, 0.751), (0.651, 0.076, 0.63), "Cast", 0.03)
    p.box((0, 1.128, 0.751), (0.608, 0.464, 0.597), "Ochre", 0.04, bevel=0.018)
    p.box((0, 1.355, 0.751), (0.639, 0.062, 0.626), "Tyre", 0.019)
    p.lens((0, 1.124, 1.056), 0.553, 0.213, "Lacquer")
    label(p, "RUSH", (0, 1.123, 1.063), 0.435, 0.133, "Putty")
    p.lens((0, 0.604, 0.789), 0.295, 0.074, "Ruby")

    # Folded splash cover draped off one side of the insulated box.
    def fold(i, v):
        z = 0.47 + 0.047 * i
        wave = sin(i * 1.94 + 0.6)
        if v == 0:
            return (0.12 + 0.042 * wave, 1.40, z)
        if v == 1:
            return (0.329, 1.386 + 0.011 * wave, z)
        return (0.341 + 0.025 * wave, 1.141 - 0.118 * sin(i * 0.369), z + 0.014 * wave)

    for k in range(12):
        for h in (0, 1):
            p.face(p.points([fold(k, h), fold(k + 1, h), fold(k + 1, h + 1), fold(k, h + 1)]), "Enamel")
    for z in (-0.66, 0.65):
        for j in range(8):
            a, b = (j - 4) * 0.266, (j - 3) * 0.266
            p.face(
                p.points(
                    [
                        (x, 0.243 + 0.281 * cos(t), z + 0.281 * sin(t))
                        for x, t in ((-0.091, a), (-0.091, b), (0.091, b), (0.091, a))
                    ]
                ),
                "Lacquer",
            )
    p.finish("Scooter with insulated takeaway bag")
    p = Part("06 - Delivery bikes", (-4.88, 0.14, 5.89), 0.225)
    for i in range(3):
        for j in range((2, 3, 1)[i]):
            x, y = 0.599 * (i - 1), j * 0.316
            p.box((x, y + 0.154, 0), (0.565, 0.292, 0.391), "Enamel" if j % 2 else "Rust", 0.026)
            for h in (0.04, 0.231, 0.282):
                p.box((x, y + h, 0), (0.593, 0.028, 0.421), "Patina")
            for n in range(7):
                p.box((x + (n - 3) * 0.073, y + 0.137, 0.198), (0.04, 0.132, 0.016), "Gasket")
    p.finish("Stacked return crates")


def cross_street():
    p = Part("07 - Intersection")
    for x, z in ((-4.55, 8.11), (4.19, 12.6), (-5.95, -6.75), (5.87, -8.18)):
        s = 1 if x > 0 else -1
        p.lathe((x, 0, z), Y, [(0, 0.14), (0.52, 0.14), (0.63, 0.077), (4.93, 0.052)], "Cast", 12)
        p.pipe([(x, 4.36, z), (x, 4.92, z), (x - 0.49 * s, 4.92, z)], 0.05, "Zinc", 10, 0.176)
        p.box((x - 0.3 * s, (4.836 if z > 0 else 4.45), z), (0.85, 0.14, 0.32), "Armour", 0.048)
        p.box(
            (x - 0.3 * s, (4.759 if z > 0 else 4.37), z),
            (0.693, 0.013, 0.255),
            "Ivory" if x < 0 else "Fluorescent",
        )
        p.box((x, 1.85, z), (0.22, 0.319, 0.218), "Ochre", 0.015)
        if z < 0:
            u = x - 0.31 * s
            p.box((u, 3.65, z), (0.388, 1.126, 0.341), "Gasket", 0.052)
            p.box((x - 0.28 * s, 3.65, z), (0.62, 0.096, 0.16), "Zinc")
            for i in range(3):
                y = 3.32 + i * 0.332
                p.lathe((u, y, z + 0.181), Z, [(0, 0.128), (0.016, 0.129)], "Ruby" if i == 2 else "Glass", 16)
                p.arc((u, y, z + 0.251), 0.134, 0.15, 0, pi, 0.181, "Armour", 12)
            p.box((x, 2.457, z), (0.66, 0.79, 0.142), "Enamel", 0.028)
            label(p, "P", (x, 2.491, z + 0.08), 0.333, 0.427, "Putty")
    for s in (-1, 1):
        for j in range(6):
            z = -1.08 - j * 1.47
            p.lathe(
                (s * 4.46, 0.143, z),
                Y,
                [(0, 0.114), (0.044, 0.114), (0.09, 0.062), (0.77, 0.062), (0.81, 0.047)],
                "Cast",
                10,
            )
            p.lathe((s * 4.46, 0.787, z), Y, [(0, 0.067), (0.088, 0.067)], "Ochre", 10)
        for j in range(4):
            z = -15 - j * 7.4
            x = s * (6.94 + j * 0.65) - j * 0.54
            p.box((x, 3.15, z), (4.74, 6.39, 5.95), "Cement")
            for k in range(3):
                p.box((x - 1.34 + k * 1.34, 2.178, z + 3.02), (1.23, 3.76, 0.13), "Glass")
            p.box((x, 4.28, z + 3.34), (4.93, 0.22, 1.06), "Cast")
            p.lens((x, 4.24, z + 3.89), 3.57, 0.059, "Cold window" if s > 0 else "Warm slot")
            p.box((x - s * 2.35, 2.89, z + 1.94), (0.51, 2.48, 0.303), "Lacquer")
            p.lens((x - s * 2.35, 2.89, z + 2.097), 0.146, 2.05, "Rose window" if s > 0 else "Ice")
    p.finish("Street furniture, traffic lights and receding arcades")
    # A late service entrance seen through the viaduct. Separate warm and
    # cold work bays give the dark road beyond the lyrics a second scale.
    for side in (-1, 1):
        p = Part("07 - Intersection", (side * 5.74, 0, -14.25), -side * 0.58)
        p.box((0, 2.48, 0), (4.16, 4.96, 0.87), "Cement", 0.063)
        p.box((0, 1.73, 0.51), (3.85, 3.43, 0.23), "Armour")
        for j in range(21):
            p.box((0, 0.12 + j * 0.143, 0.65), (3.63, 0.129, 0.077), "Cast" if j % 4 else "Zinc")
        for x in (-1.77, 1.77):
            p.box((x, 1.51, 0.79), (0.131, 3.02, 0.23), "Indigo steel")
            p.box((x, 0.39, 0.914), (0.14, 0.66, 0.04), "Ochre")
        p.box((0, 3.69, 0.754), (4.18, 0.201, 0.842), "Concrete")
        p.lens((0, 3.56, 1.16), 3.01, 0.063, "Warm slot" if side < 0 else "Distant rib")
        for j in range(3):
            p.box((-0.88 + j * 0.86, 0.433, 1.04), (0.74, 0.86, 0.68), "Patina" if side < 0 else "Mulberry", 0.039)
            p.lens((-0.88 + j * 0.86, 0.687, 1.396), 0.4, 0.062, "Warm slot" if side < 0 else "Cold window")
        p.finish("Shuttered loading door")
    p = Part("07 - Intersection")
    for x, z in ((-3.08, -11.4), (3.32, -10.6)):
        p.box((x, 4.756, z), (1.27, 0.119, 0.363), "Armour")
        p.box((x, 4.69, z), (1.18, 0.016, 0.221), "Warm slot" if x < 0 else "Cold window")
    for j in range(6):
        z = -19 - j * 3.84
        x = 3.65 - max(0, j - 2) * 0.65
        p.box((x, 0.36, z), (0.24, 0.72, 0.24), "Cast", 0.038)
        p.lens((x, 0.53, z + 0.133), 0.118, 0.066, "Warm slot")
    p.finish("Underpass lights and bend markers")
    # The far bend is seen below the lyrics. Stagger the pools of light
    # instead of filling the dark opening behind the lettering.
    for k, (x, z) in enumerate(((-3.58, -17.2), (3.87, -23.7), (-3.4, -29.3))):
        side = 1 if x > 0 else -1
        arm = x - side * 1.31
        p.pipe([(x, 0, z), (x, 3.62, z), (arm, 3.62, z)], .066, "Zinc", 8, .28, 3)
        p.box((arm, 3.53, z), (1.28, .159, .447), "Armour", .053)
        # A deep forward visor keeps the bright diffuser out of the lyric
        # sightline. Leave the bottom open to illuminate the wet junction.
        p.box((arm, 3.421, z + .219), (1.241, .184, .045), "Armour")
        p.face(p.points((arm + a, 3.44, z + b) for a, b in chamfer(1.13, .34, 0)),
               "Cabin daylight" if side < 0 else "Cabin opal")
        for step in range(3):
            u = x - side * .39
            v = z - step * 1.48
            p.box((u, .356, v), (.136, .712, .14), "Zinc")
            p.lens((u, .604, v + .074), .13, .086, "Scarlet" if k == 0 else "Amber")
    p.finish("Wet underpass • staggered lighting and delineators")
    rng = Random(4459)
    for layer in range(3):
        for i in range(-5, 6):
            x = i * 6.9 + layer * 2.54 - 1.59
            z = -24 - layer * 14 - rng.random() * 6
            w = rng.uniform(4.7, 6.61)
            h = rng.uniform(10, 23) + layer * 6
            if layer == 0 and abs(x) < 5:
                continue
            p.box((x, h * 0.5, z), (w, h, 6.2), "Terrace" if layer else "Cement", 0.13)
            p.box((x + 0.72, h + 0.92, z), (w * 0.54, 1.97, 4.16), "Zinc")
            p.box((x - w * 0.41, h * 0.5, z + 3.18), (0.69, h, 0.63), "Armour")
            p.rod((x, h, z), (x, h + 3.127, z), 0.064, "Cast", 6)
            p.box((x, h + 3.18, z), (0.111, 0.144, 0.111), "Brake")
            for floor in range(1, int(h / 2.75)):
                y = floor * 2.75
                p.box((x, y, z + 3.17), (w, 0.18, 0.465), "Cast")
                for j in range(5):
                    u = x + (j - 1.8) * w * 0.153
                    mat = rng.choice(("Glass", "Glass", "Glass", "Warm slot", "Cold window", "Glass"))
                    if abs(u) < 5.8 and y < 6.5:
                        mat = "Glass"
                    p.lens((u, y + 1.31, z + 3.12), w * 0.127, 1.72, mat, 0)
                    if mat != "Glass":
                        p.lens((u, y + 1.27, z + 3.135), w * 0.127, 0.104, "Armour", 0)
            tower_detail(p, i, layer, x, z, w, h)
            if i % 3 == 0:
                p.lens((x - w * 0.41, h * 0.61, z + 3.51), 0.141, h * 0.67, "Distant rib")
        p.finish(f"Residential skyline / tier {layer+1}")


def viaduct():
    p = Part("08 - Light rail", (0, 0, -12), TRACK)
    p.box((0, 5.35, 0), (84, 0.91, 3.41), "Cement", 0.054)
    for s in (-1, 1):
        p.box((0, 5.835, s * 0.681), (84, 0.121, 0.159), "Rim")
        p.box((0, 5.135, s * 1.649), (84, 0.314, 0.23), "Cast")
        p.box((0, 4.912, s * 1.186), (84, 0.294, 0.342), "Armour")
        for x in (s * 7.68, s * 19.02, s * 30.54):
            p.box((x, 2.327, 0), (1.42, 4.716, 2.19), "Cement", 0.173, bevel=0.093)
            p.box((x, 4.514, 0), (2.919, 0.588, 3.247), "Concrete", 0.12)
            for t in (-1, 1):
                p.beam((x, 3.31, 0), (x + t * 1.52, 4.682, 0), 0.609, 1.966, "Cement")
        for z in (-2, 2):
            p.box((s * 35, 6.847, z), (26, 13.71, 1.34), "Cement")
        p.box((s * 35, 10.983, 0), (26, 4.2, 4.07), "Cement")
    for j in range(-19, 20):
        p.box((j * 1.07, 5.94, 1.573), (0.059, 0.676, 0.077), "Zinc")
        p.box((j * 1.07, 4.83, 0), (0.103, 0.149, 2.71), "Cast")
        if abs(j) > 5:
            p.lens((j * 1.07, 5.57, 1.712), 0.886, 0.074, "Warm slot" if j % 3 else "Brake")
    p.box((0, 6.23, 1.573), (42, 0.057, 0.076), "Zinc")
    for j in range(3):
        cable(p, (-12, 8.77 + 0.15 * j, 1.64), (12, 8.77 + 0.15 * j, 1.64), 0.27 + j * 0.038, 0.023, segments=32)
        if j != 1:
            p.box(((j - 1) * 12, 7.21, 1.64), (0.092, 3.81, 0.106), "Cast")
    p.finish("Drain channels, parapet and bored tunnel mouths")
    p.box((0, 5.543, 1.788), (12.02, 0.876, 0.169), "Armour", 0.039)
    p.lens((0, 5.544, 1.879), 11.886, 0.788, "Gasket")
    for j in range(19):
        for r in range(5):
            p.lens(((j - 9) * 0.522, 5.23 + r * 0.12, 1.891), 0.465, 0.095, f"Rail {j:02}.{r}", 0.006)
    for g, x in enumerate((-5.71, -5.31, 5.31, 5.71)):
        for r in range(5):
            p.lens((x, 5.23 + r * 0.12, 1.891), 0.31, 0.095, f"Peak {g}.{r}", 0.006)
    for k in range(7):
        p.lens(((k - 3) * 0.31, 5.9, 1.891), 0.272, 0.061, f"Power {k}", 0.003)
    for s in (-1, 1):
        label(p, "NIGHT LINE" if s < 0 else "TRACK  02", (s * 3.87, 5.892, 1.892), 1.47, 0.087, "Rim")
    p.finish("Trackside spectrum, group peaks and level meter")


def rail_passenger(p, x, z, facing, coat, standing=False):
    """Slumped seated riders and standing commuters in the aisle, in metres."""
    hip = 0.17 if standing else -0.24
    lean = .09 if standing else .155
    p.loft([
        [(x + u, hip + h, z - v + facing * d) for u, v in chamfer(w, depth, .065)]
        for h, w, depth, d in ((0, .34, .26, 0), (.41, .43, .24, lean * .64),
                              (.48, .36, .23, lean), (.54, .16, .14, lean))
    ], coat, smooth=True)
    neck = z + facing * lean
    p.lathe((x, hip + .51, neck), Y, [(0, .051), (.075, .061), (.104, .091),
            (.194, .101), (.255, .092), (.28, .047)],
            ["Complexion", "Complexion", "Complexion", "Gasket", "Gasket"], 9)
    for s in (-1, 1):
        knee = (x + s * .115, -.24 if standing else -.29, z + facing * (.05 if standing else .39))
        p.pipe([(x + s * .102, hip, z), knee, (x + s * .125, -.64, knee[2] - .045)], .085, "Commuter", 6)
        p.pipe([(x + s * .178, hip + .413, neck), (x + s * .215, hip + .17, neck + facing * .061),
                (x + s * .041, hip + .18, neck + facing * .23)], .06, coat, 6)


def rail_side(p, x, s):
    # Build the shell between the apertures. A closed, 18 mm pane sits
    # inside each reveal, with no opaque wall or emissive card behind it.
    z = s * .98
    p.box((x, .95, z), (5.76, .21, .12), "Coach")
    p.box((x, -.484, z), (5.76, .548, .12), "Coach")
    p.box((x, -.377, s * 1.048), (5.76, .232, .022), "Rail turquoise")
    p.box((x, -.539, s * 1.046), (5.76, .046, .018), "Ochre")
    left = -2.88
    for k in range(-2, 3):
        door = abs(k) == 2
        u = k * 1.13
        width = .80 if door else 1.01
        edge = u - width / 2
        p.box((x + (left + edge) * .5, .3175, z), (edge - left, 1.055, .12), "Indigo steel")
        left = u + width / 2
        p.box((x + u, .3175, z), (width, 1.055, .018), "Safety glass")
        # The folded rubber reveal is open through the centre.
        p.loft([[(x + u + a, .3175 + b, z + d)
                 for a, b in chamfer(width + m, 1.055 + m, .093)]
                for d, m in ((-.068, .016), (-.046, -.074), (.046, -.074), (.068, .016))],
               ["Rim", "Gasket", "Rim"], cap=False)
        if door:
            p.box((x + u, -.472, s * 1.066), (.903, .591, .031), "Zinc")
            p.box((x + u, .139, s * 1.087), (.038, 1.786, .023), "Indigo steel")
            for t in (-1, 1):
                p.box((x + u + t * .45, .138, s * 1.063), (.026, 1.76, .048), "Gasket")
            p.box((x + u, .946, s * 1.046), (.51, .047, .018), "Amber")
            p.box((x + u, -.73, s * 1.073), (.945, .058, .113), "Rim")
        else:
            p.box((x + u, .646, s * 1.025), (width, .029, .027), "Zinc")
    p.box((x + (left + 2.88) * .5, .3175, z), (2.88 - left, 1.055, .12), "Indigo steel")


def rail_end(p, x, s, cab):
    end = x + s * 2.88
    if not cab:
        p.box((end + s * .23, .143, 0), (.46, 1.82, 2.079), "Coach", .052)
        p.box((end + s * .25, .117, 0), (.52, 1.721, 1.112), "Zinc")
        return

    # A stepped prow with a recessed, raked windscreen between the pillars.
    for low, high, mat in ((-.757, -.101, "Rail turquoise"), (.815, 1.095, "Coach")):
        p.loft([[(end + s * v, (low + high) * .5 + s * y, z) for y, z in chamfer(high - low, w, .077)]
                for v, w in ((0, 2.08), (.35, 1.98), (.535, 1.737))], mat)
    for t in (-1, 1):
        p.beam((end, .357, t * .982), (end + s * .498, .357, t * .817), .135, .924, "Indigo steel")
        p.box((end + s * .55, -.295, t * .582), (.07, .122, .339), "Brake" if s < 0 else "Ivory", .022)
    p.box((end + s * .448, .357, 0), (.021, .94, 1.62), "Safety glass", rotate=Matrix.Rotation(s * .119, 3, "Z"))
    p.box((end + s * .196, -.133, 0), (.385, .215, 1.7), "Armour", .034)
    p.box((end - s * .28, .138, -.335), (.141, .774, .446), "Transit moquette", .047)


def monorail():
    p = Part("09 - Light rail [5]", TRAIN, TRACK, actor=5)
    for i in (-1, 0, 1):
        x = 7.08 * i
        p.box((x, -.696, 0), (5.76, .129, 1.846), "Terrace")
        p.box((x, 1.028, 0), (5.76, .094, 1.868), "Car lining")
        p.loft([[(x + u, 1.052 + y, z) for y, z in chamfer(.112, w, .048)]
                for u, w in ((-3.24, 1.93), (-2.84, 2.10), (2.84, 2.10), (3.24, 1.93))], "Coach")
        for s in (-1, 1):
            rail_side(p, x, s)
            rail_end(p, x, s, i == s)
            p.box((x + 1.751 * s, -.799, 0), (1.19, .164, 1.768), "Armour", .039)
            for t in (-1, 1):
                for axle in (-.354, .354):
                    p.lathe((x + 1.751 * s + axle, -.854, t * .681), Z * t,
                            [(-.082, .23), (.082, .23), (.108, .144)], ["Armour", "Rim"], 10)
        if i < 1:
            for j in range(4):
                p.box((x + 3.39 + j * .10, .102, 0), (.085, 1.74, 1.868), "Gasket", .036)
        p.finish(f"Car {i+2} • shell, glazed bays, doors and trucks")

        # Segmented, downward-facing emitters illuminate the actual occupants.
        for s in (-1, 1):
            for k in range(-2, 3):
                u = x + k * 1.12
                p.box((u, .949, s * .58), (1.08, .074, .25), "Car lining")
                p.face(p.points((u + a, .908, s * .58 + b)
                                for a, b in chamfer(1.06, .225, 0)),
                       "Cabin daylight" if i == 0 else "Cabin opal")
            p.box((x, -.404, s * .729), (3.31, .123, .397), "Transit moquette", .034)
            p.box((x, -.131, s * .854), (3.31, .455, .087), "Transit moquette", .036)
            for k in (-1, 1):
                p.rod((x + 1.66 * k, -.631, s * .451), (x + 1.66 * k, .994, s * .451), .026, "Ochre", 8)
            p.rod((x - 1.66, .847, s * .451), (x + 1.66, .847, s * .451), .023, "Nickel", 8)
            for k in range(-2, 3):
                u = x + k * .588
                p.box((u, .764, s * .451), (.049, .158, .025), "Gasket")
                p.pipe([(u, .693, s * .451), (u - .087, .563, s * .451),
                        (u + .087, .563, s * .451), (u, .693, s * .451)], .019, "Ochre", 6)
        riders = {
            -1: [(-1.21, -.61, "Camel coat"), (-.52, -.61, "Commuter"), (1.21, .61, "Enamel")],
            0: [(-1.24, .61, "Vinyl"), (.037, -.61, "Commuter"), (.688, -.61, "Camel coat")],
            1: [(-.644, -.61, "Enamel"), (.014, -.61, "Vinyl"), (1.22, .61, "Commuter")],
        }
        for u, z, coat in riders[i]:
            rail_passenger(p, x + u, z, 1 if z < 0 else -1, coat)
        if i != -1:
            rail_passenger(p, x - 1.965, -.142, 1, "Commuter", standing=True)
        p.finish(f"Car {i+2} • lit saloon, seats, grab rails and commuters")
    # Low-profile contact shoe, sprung up to the underside of both wires.
    contact = CONTACT_HEIGHT - CONTACT_RADIUS - TRAIN.y
    for s in (-1, 1):
        p.beam((-.89, 1.104, s * .436), (-1.261, contact - .049, s * .436), .084, .029, "Rim")
    p.box((-1.261, contact - .0235, 0), (.117, .047, 1.677), "Gasket")
    p.finish("Spring collector")


def refreshment_kiosk():
    p = Part("03 - Noodle counter", (-5.62, 0.14, 6.74), 0.59)
    p.box((0, 0.96, 0), (1.13, 1.91, 0.69), "Vinyl", 0.057, bevel=0.023)
    p.box((0, 1.274, 0.352), (1.046, 1.166, 0.065), "Gasket", 0.027)
    label(p, "SODA", (-0.051, 0.407, 0.349), 0.683, 0.179, "Putty")
    for j in range(4):
        y = 0.77 + j * 0.263
        p.box((-0.104, y, 0.4), (0.774, 0.06, 0.161), "Zinc", 0.012)
        p.lens((-0.104, y - 0.019, 0.487), 0.748, 0.012, "Warm slot")
        for i in range(8):
            x = -0.432 + i * 0.094
            if j == 2 and i in (5, 6):
                continue
            coat = ("Rust", "Enamel", "Jade", "Ochre", "Putty", "Scarlet", "Coach", "Brass")[(j * 3 + i // 2) % 8]
            p.lathe(
                (x, y + 0.03, 0.427),
                Y,
                [(0, 0.033), (0.017, 0.041), (0.149, 0.041), (0.171, 0.032), (0.184, 0.032)],
                ["Rim", coat, coat, "Nickel"],
                12,
            )
            p.lathe((x, y + 0.099, 0.427), Y, [(0, 0.042), (0.039, 0.042)], "Putty" if i % 2 else "Lacquer", 12)
            p.lens((x, y + 0.007, 0.493), 0.061, 0.019, "Amber" if j % 2 else "Cold window")
    p.box((0.382, 1.33, 0.418), (0.226, 0.906, 0.081), "Patina", 0.03)
    p.lens((0.382, 1.59, 0.468), 0.177, 0.239, "Glass")
    label(p, "07", (0.382, 1.59, 0.474), 0.121, 0.117, "Ice")
    for i in range(9):
        p.lens((0.325 + i % 3 * 0.056, 1.17 + i // 3 * 0.046, 0.466), 0.041, 0.031, "Rim", 0.003)
    p.box((0.382, 1.008, 0.461), (0.166, 0.101, 0.05), "Gasket", 0.014)
    p.lens((0.382, 1.017, 0.49), 0.123, 0.013, "Gutter")
    p.box((0, 0.183, 0.336), (0.871, 0.189, 0.102), "Gasket", 0.023)
    p.box((0, 0.226, 0.391), (0.822, 0.069, 0.031), "Cast")
    p.box((0, 1.918, 0.398), (1.177, 0.064, 0.348), "Rim", 0.018)
    p.rod((-0.467, 1.856, 0.504), (0.465, 1.856, 0.504), 0.016, "Ivory")
    for s in (-1, 1):
        p.box((s * 0.54, 0.168, 0.331), (0.046, 0.319, 0.081), "Zinc", 0.012)
        p.rod((s * 0.527, 0.749, 0.407), (s * 0.527, 1.814, 0.407), 0.012, "Ruby", 8)
    p.finish("Chilled drinks, illuminated price keys and coin return")


def cookline():
    p = Part("03 - Noodle counter", (-6.54, 0, 1.08), 1.06)
    for x in (-1.86, -0.707, 0.46, 1.59):
        # Stacked nesting bowls, chopstick jars and soup spoons.
        for j in range(5):
            p.lathe(
                (x, 1.116 + j * 0.027, -0.135),
                Y,
                [
                    (0, 0.065),
                    (0.018, 0.069),
                    (0.035, 0.102),
                    (0.08, 0.128),
                    (0.09, 0.13),
                    (0.09, 0.122),
                    (0.038, 0.081),
                ],
                ["Putty", "Putty", "Putty", "Enamel", "Rim", "Putty"],
                16,
            )
        p.lathe(
            (x + 0.285, 1.111, 0.131),
            Y,
            [(0, 0.065), (0.182, 0.067), (0.185, 0.054), (0.016, 0.053)],
            "Patina",
            14,
        )
        for k in range(11):
            d = Vector((cos(k * 2.4), 0, sin(k * 2.4)))
            p.rod(
                Vector((x + 0.285, 1.153, 0.131)) + d * 0.016,
                Vector((x + 0.285, 1.412 + (k % 5) * 0.009, 0.131)) + d * 0.069,
                0.005,
                "Brass",
                6,
            )
        for j in range(2):
            p.rod((x + 0.105, 1.17, 0.181 + 0.019 * j), (x + 0.332, 1.124, 0.367 + 0.019 * j), 0.005, "Putty", 6)
    p.pipe(
        [(-1.97, 1.16, -0.31), (-1.97, 1.56, -0.31), (-1.681, 1.56, -0.31), (-1.681, 1.473, -0.31)],
        0.018,
        "Nickel",
        12,
        0.069,
    )
    for i in range(7):
        x = -1.455 + i * 0.478
        p.box((x, 2.277, -0.28), (0.033, 0.123, 0.052), "Cast", 0.007)
        p.box(
            (x, 2.121, -0.277), (0.143, 0.26, 0.008), "Putty", rotate=Matrix.Rotation(0.097 * sin(i * 4), 3, "Z")
        )
        for j in range(6):
            p.box((x, 2.038 + j * 0.027, -0.268), (0.084 + 0.027 * cos(i + j), 0.006, 0.003), "Indigo steel")
    p.rod((-2.104, 2.33, -0.28), (2.104, 2.33, -0.28), 0.021, "Rim")
    for x in (-1.74, 1.74):
        p.box((x, 2.602, -0.16), (0.747, 0.264, 1.31), "Cast", 0.032)
        for i in range(12):
            p.box((x - 0.308 + i * 0.056, 2.518, 0.514), (0.019, 0.087, 0.059), "Rim")
    p.finish("Pass, ticket rail, ceramic bowls and chopsticks")
    # Small receipt printer next to the pickup pad.
    p.box((1.913, 1.22, 0.364), (0.267, 0.227, 0.289), "Armour", 0.026, bevel=0.014)
    p.box((1.913, 1.36, 0.314), (0.241, 0.091, 0.071), "Rim", 0.012)
    p.lens((1.913, 1.253, 0.522), 0.21, 0.058, "Glass")
    label(p, "0620", (1.913, 1.254, 0.53), 0.176, 0.044, "Gutter")
    p.box((1.913, 1.467, 0.334), (0.167, 0.19, 0.009), "Putty", rotate=Matrix.Rotation(0.22, 3, "X"))
    p.pipe(
        [(-1.956, 0.29, 0.418), (-1.956, 0.29, 0.646), (1.956, 0.29, 0.646), (1.956, 0.29, 0.418)],
        0.016,
        "Rim",
        10,
        0.054,
    )
    for i in range(4):
        x = -1.67 + i * 1.08
        for j in range(4):
            offset = Vector((0.129 * cos(pi * j * 0.5), 0, 0.129 * sin(pi * j * 0.5)))
            p.bolt(Vector((x, 0.185, 1.04)) + offset, Y, 0.014, "Nickel")
        p.lathe((x, 0.753, 1.04), Y, [(0, 0.218), (0.018, 0.218), (0.029, 0.211)], "Rim", 24)
    p.finish("Counter hardware and receipt printer")


def service_cart():
    p = Part("04 - Electric service", (4.99, 0.14, -2.88), -0.53)
    for x in (-0.378, 0.378):
        for z in (-0.202, 0.202):
            p.lathe((x, 0.066, z), X, [(-0.028, 0.061), (0.028, 0.061)], "Tyre", 12)
            p.box((x, 0.134, z), (0.076, 0.144, 0.052), "Rim")
    p.box((0, 0.545, 0), (0.921, 0.78, 0.518), "Rust", 0.024, bevel=0.012)
    for j in range(6):
        y = 0.25 + j * 0.118
        p.box((0, y, 0.263), (0.816, 0.11, 0.023), "Lacquer", 0.008)
        p.box((0, y + 0.029, 0.307), (0.761, 0.026, 0.057), "Nickel", 0.006)
    p.box((0, 0.964, 0), (1.006, 0.072, 0.572), "Gasket", 0.023)
    p.pipe([(-0.4, 0.883, 0), (-0.595, 0.883, 0), (-0.595, 1.146, 0), (-0.414, 1.146, 0)], 0.018, "Rim", 8, 0.049)
    for i in range(6):
        x = 0.306 - 0.079 * i
        p.lathe((x, 1.005, 0.13), Y, [(0, 0.028), (0.079, 0.026), (0.08, 0.019), (0.023, 0.019)], "Nickel", 8)
    p.box((-0.23, 1.082, -0.04), (0.267, 0.163, 0.201), "Ochre", 0.021)
    p.rod((-0.23, 1.16, -0.04), (-0.23, 1.33, -0.04), 0.061, "Cast")
    p.rod((-0.32, 1.303, -0.04), (-0.134, 1.303, -0.04), 0.054, "Gasket")
    p.pipe(
        [
            (-0.31, 1.309, -0.04),
            (-0.435, 1.309, -0.04),
            (-0.556, 0.315, 0.26),
            (-0.412, 0.292, 0.443),
            (-0.281, 0.574, 0.396),
        ],
        0.013,
        "Tyre",
        8,
        0.084,
    )
    p.finish("Mechanic's rolling tool chest, sockets and inspection torch")
    p = Part("04 - Electric service", (6.67, 0, -0.27), -0.78)
    for j in range(6):
        for r in range(4):
            x = -1.117 + j * 0.547
            y = 0.506 + r * 0.54
            for s in (-1, 1):
                for t in (-1, 1):
                    p.bolt((x + s * 0.213, y + t * 0.215, 0.195), Z, 0.011, "Rim")
                p.box((x + s * 0.163, y - 0.029, 0.272), (0.014, 0.111, 0.027), "Rim", 0.003)
            p.box((x + 0.12, y - 0.133, 0.266), (0.071, 0.041, 0.016), "Cast", 0.004)
            if (j + 3 * r) % 7 not in (0, 4):
                p.lens((x + 0.11, y - 0.134, 0.283), 0.048, 0.018, "Amber", 0.003)
    for u in (-2.016, 2.016):
        for i in range(5):
            p.bolt((u + 0.092 * cos(i * tau / 5), 0.233, 0.682 + 0.092 * sin(i * tau / 5)), Y, 0.013, "Nickel")
    p.finish("Battery locks and frame fixings")


def two_wheeler():
    p = Part("06 - Delivery bikes", (-3.687, 0, 4.43), -0.378)
    for z in (-0.662, 0.652):
        for s in (-1, 1):
            p.lathe(
                (0, 0.243, z),
                X * s,
                [(0.082, 0.13), (0.089, 0.13), (0.089, 0.089), (0.082, 0.089)],
                "Nickel",
                24,
                loop=True,
            )
            for j in range(12):
                a = j * tau / 12
                p.lathe(
                    (s * 0.09, 0.243 + 0.109 * cos(a), z + 0.109 * sin(a)),
                    X * s,
                    [(0, 0.009), (0.004, 0.009)],
                    "Gasket",
                    6,
                )
            p.box((s * 0.094, 0.287, z + 0.098), (0.052, 0.132, 0.069), "Rust", 0.011)
            p.rod((s * 0.10, 0.244, z), (s * 0.10, 0.254, z * 0.31), 0.031, "Cast")
            for j in range(32):
                a = j * tau / 32
                p.beam(
                    (s * 0.008, 0.243 + 0.242 * cos(a), z + 0.242 * sin(a)),
                    (s * 0.054, 0.243 + 0.242 * cos(a + 0.075), z + 0.242 * sin(a + 0.075)),
                    0.017,
                    0.007,
                    "Gasket",
                )
    for s in (-1, 1):
        p.rod((s * 0.154, 0.259, 0.646), (s * 0.154, 0.611, 0.458), 0.019, "Nickel")
        spring = []
        for i in range(85):
            a = i * tau / 12
            spring.append((s * 0.154 + 0.035 * cos(a), 0.345 + i * 0.003, 0.604 - i * 0.0016 + 0.035 * sin(a)))
        p.pipe(spring, 0.008, "Ochre", 6)
        p.pipe(
            [
                (s * 0.181, 0.62, 0.417),
                (s * 0.303, 0.836, 0.657),
                (s * 0.303, 0.836, 0.97),
                (s * 0.17, 0.682, 0.73),
            ],
            0.012,
            "Rim",
            8,
            0.077,
        )
        p.rod((s * 0.273, 1.111, -0.359), (s * 0.391, 1.111, -0.359), 0.038, "Gasket")
        p.rod((s * 0.251, 1.088, -0.376), (s * 0.381, 1.056, -0.446), 0.011, "Nickel")
        p.pipe([(s * 0.271, 1.099, -0.373), (s * 0.145, 0.966, -0.17), (0, 0.711, -0.411)], 0.008, "Tyre", 8, 0.11)
        for j in range(9):
            p.box((s * 0.246, 0.417 + j * 0.025, 0.253), (0.022, 0.012, 0.239), "Cast", 0.004)
        p.box((s * 0.184, 0.655, 0.781), (0.057, 0.064, 0.054), "Amber", 0.017)
        p.box((s * 0.23, 1.129, 1.058), (0.031, 0.432, 0.031), "Gasket")
        p.box((s * 0.23, 1.256, 1.074), (0.069, 0.083, 0.025), "Rim", 0.009)
    p.box((0, 1.119, -0.334), (0.238, 0.126, 0.108), "Armour", 0.02)
    p.lens((0, 1.123, -0.272), 0.198, 0.081, "Glass")
    p.lens((0, 1.138, -0.269), 0.143, 0.018, "Ice")
    p.box((0, 0.471, 0.874), (0.27, 0.142, 0.024), "Ochre", 0.013)
    label(p, "B-906", (0, 0.476, 0.891), 0.224, 0.079, "Gasket")
    p.finish("Disc brakes, springs, brake lines and rack straps")
    # Courier's full-face helmet resting on the saddle.
    p = Part("06 - Delivery bikes", (-3.74, 0.853, 4.594), 0.68)
    p.lathe(
        (0, 0, 0),
        Y,
        [
            (0, 0.121),
            (0.026, 0.151),
            (0.159, 0.183),
            (0.218, 0.168),
            (0.28, 0.121),
            (0.305, 0.045),
            (0.308, 0.019),
        ],
        ["Gasket", "Putty", "Ochre", "Ochre", "Ochre", "Ochre"],
        28,
    )
    p.loft(
        [
            [(r * cos(a), y, r * sin(a)) for a in [j * pi / 20 for j in range(21)]]
            for y, r in ((0.069, 0.17), (0.114, 0.201), (0.189, 0.194), (0.223, 0.179))
        ],
        "Glass",
        True,
        cap=False,
    )
    for s in (-1, 1):
        p.lathe((s * 0.184, 0.144, 0), X * s, [(-0.016, 0.039), (0.013, 0.039), (0.02, 0.029)], "Rim", 12)
    p.finish("Helmet and wraparound visor")


def refrigerated_body():
    p = Part("05 - Refrigerated delivery", (4.79, 0, 6.30), -0.042)
    # Seams, condenser and recessed hardware separate the doors and fenders.
    for s in (-1, 1):
        for z in (-1.423, 1.29):
            for k in range(34):
                t = k * tau / 34
                p.beam(
                    (s * 0.835, 0.344 + 0.341 * cos(t), z + 0.341 * sin(t)),
                    (s * 0.896, 0.344 + 0.336 * cos(t + 0.11), z + 0.336 * sin(t + 0.11)),
                    0.021,
                    0.009,
                    "Gasket",
                )
            for radius, mat in ((0.188, "Nickel"), (0.153, "Rim"), (0.084, "Cast")):
                p.lathe(
                    (s * 0.932, 0.344, z),
                    X * s,
                    [(0, radius), (0.011, radius), (0.011, radius - 0.012), (0, radius - 0.012)],
                    mat,
                    24,
                    loop=True,
                )
            for k in range(6):
                p.bolt(
                    (s * 0.956, 0.344 + 0.066 * sin(k * pi / 3), z + 0.066 * cos(k * pi / 3)),
                    X * s,
                    0.012,
                    "Nickel",
                )
            path = [(s * 0.936, 0.34 + 0.396 * cos(q * 0.089), z + 0.416 * sin(q * 0.089)) for q in range(-19, 20)]
            p.pipe(path, 0.032, "Armour", 10)
            p.pipe([(x, y + 0.023, u) for x, y, u in path], 0.009, "Rim", 6)
        for y in (0.89, 1.743):
            p.lathe((s * 0.799, y, 2.169), Y, [(-0.062, 0.026), (0.062, 0.026)], "Rim", 12)
            for dx in (-0.048, 0.048):
                p.bolt((s * 0.77 + dx, y, 2.178), Z, 0.012, "Nickel")
        for y in (0.867, 1.278, 1.861):
            p.box((s * 0.112, y, 2.174), (0.106, 0.038, 0.076), "Zinc", 0.011, bevel=0.005)
        for i in range(12):
            p.box(
                (s * (0.18 + i * 0.051), 0.739, 2.118),
                (0.043, 0.036, 0.02),
                "Putty" if i % 4 == 0 else "Rust",
                rotate=Matrix.Rotation(-s * 0.33, 3, "Z"),
            )
        p.box((s * 0.404, 1.974, 2.088), (0.499, 0.077, 0.041), "Armour", 0.014)
        for j in range(12):
            p.lens((s * (0.206 + 0.036 * j), 1.975, 2.112), 0.026, 0.042, "Rim", 0.004)
        # Rear glazing has demister wires, seals and wiper arms.
        for j in range(8):
            p.lens((s * 0.412, 1.383 + j * 0.053, 2.164), 0.591, 0.005, "Patina", 0)
        p.lathe((s * 0.58, 1.304, 2.177), Z, [(0, 0.039), (0.021, 0.039)], "Gasket", 12)
        p.rod((s * 0.58, 1.304, 2.196), (s * 0.35, 1.417, 2.196), 0.013, "Armour", 8)
        p.beam((s * 0.159, 1.417, 2.193), (s * 0.645, 1.417, 2.193), 0.023, 0.024, "Tyre")
        for j in range(4):
            p.bolt((s * 0.693, 0.414 + j * 0.046, 2.137), Z, 0.012, "Nickel")
        for j in range(8):
            p.box((s * (0.32 + j * 0.069), 0.614, 2.094), (0.023, 0.021, 0.164), "Rim")
        p.box((s * 0.584, 0.443, 2.14), (0.341, 0.047, 0.015), "Lacquer", 0.008)
        p.box((s * 0.583, 0.448, 2.156), (0.295, 0.019, 0.017), "Brake")
        p.rod((s * 0.65, 2.121, -0.611), (s * 0.65, 2.121, 0.021), 0.021, "Rim", 8)
        for j in range(3):
            p.box((s * 0.956, 1.596, -0.266 + j * 0.67), (0.051, 0.267, 0.41), "Armour", 0.013)
            for m in range(7):
                p.box(
                    (s * 0.989, 1.494 + m * 0.033, -0.266 + j * 0.67),
                    (0.039, 0.017, 0.39),
                    "Cast",
                    rotate=Matrix.Rotation(0.42 * s, 3, "Z"),
                )
    p.box((0, 0.645, 2.102), (0.341, 0.049, 0.064), "Gasket", 0.009)
    p.lens((0, 0.634, 2.141), 0.257, 0.014, "Warm slot")
    p.box((0, 1.991, 2.076), (0.284, 0.066, 0.098), "Gasket", 0.02)
    p.lens((0, 1.991, 2.13), 0.236, 0.021, "Brake")
    for j in range(21):
        p.box(((j - 10) * 0.054, 2.099, 0.096), (0.029, 0.132, 0.026), "Gasket", 0.006)
    p.finish("Mudguards, glazing, demisters, door hinges and cooling fans")


def parked_cab():
    p = Part("07 - Intersection", (-3.30, 0, -4.22), 0.086)
    p.loft(
        [
            [(x, y + h, z) for x, y in chamfer(w, b, 0.136)]
            for z, w, b, h in [
                (-2.18, 1.49, 0.32, 0.501),
                (-1.86, 1.776, 0.47, 0.525),
                (-0.62, 1.824, 0.579, 0.543),
                (0.89, 1.851, 0.547, 0.557),
                (1.833, 1.796, 0.519, 0.574),
                (2.07, 1.68, 0.41, 0.577),
            ]
        ],
        ["Armour", "Cab lacquer", "Cab lacquer", "Cab lacquer", "Cab lacquer"],
    )
    p.loft(
        [
            [(x, h, z) for x, z in reversed(chamfer(w, d, 0.162))]
            for w, d, h in [(1.423, 1.812, 1.272), (1.377, 1.75, 1.316), (1.184, 1.566, 1.355)]
        ],
        ["Gasket", "Cab lacquer"],
    )
    # Closed laminated lights, each swept outwards from its inner face.
    # The rear parcel shelf and head restraints remain visible on the orbit.
    p.box((0, .84, 1.054), (1.399, .044, .55), "Gasket", .019)
    p.box((0, 1.251, -.521), (.333, .047, .164), "Rim")
    p.face(p.points((x, 1.224, z - .52) for x, z in chamfer(.286, .118, 0)), "Cabin opal")
    for s in (-1, 1):
        p.loft([[(s * u, y, s * (z + d)) for u, y, z in (
            (-.694, .79, 1.422), (.694, .79, 1.422), (.55, 1.287, .886), (-.55, 1.287, .886))]
                for d in (-.009, .009)], "Safety glass")
        p.loft([[(s * (x + d), y, -s * u) for u, y, x in (
            (-1.269, .79, .824), (1.269, .79, .824), (.735, 1.287, .677), (-.735, 1.287, .677))]
                for d in (-.009, .009)], "Safety glass")
        p.box((s * .366, .91, .746), (.624, .291, .166), "Commuter", .029)
        p.box((s * .369, 1.061, .765), (.278, .161, .142), "Tyre", .052)
        p.box((s * .371, 1.104, -.135), (.262, .13, .144), "Gasket", .047)
        p.box((s * .371, .893, -.16), (.551, .292, .149), "Commuter", .063)
        for end in (-1, 1):
            p.beam((s * .746, .778, end * 1.332), (s * .59, 1.288, end * .798), .222, .16, "Cab lacquer", .046)
            p.beam((s * .686, .79, end * 1.428), (s * .54, 1.292, end * .889), .045, .037, "Zinc")
        for z in (-1.35, 1.339):
            wheel(p, (s * 0.822, 0.296, z), 0.294)
        for z in (-1, 0, 1):
            p.beam((s * 0.827, 0.765, z * 1.21), (s * 0.669, 1.312, z * 0.74), 0.077, 0.053, "Armour")
        p.rod((s * 0.803, 0.864, -0.89), (s * 1.01, 0.982, -0.83), 0.023, "Armour")
        p.box((s * 1.019, 0.995, -0.834), (0.185, 0.129, 0.149), "Enamel", 0.033)
        p.box((s * .531, .638, 2.067), (.533, .183, .059), "Gasket", .052)
        p.lens((s * .539, .668, 2.099), .451, .051, "Tail lens", .019)
        p.lens((s * .704, .608, 2.10), .119, .046, "Tail lens")
        p.lens((s * .448, .607, 2.10), .254, .047, "Vinyl")
        p.box((s * 0.762, 0.835, 1.824), (0.064, 0.197, 0.052), "Armour")
        p.box((s * 0.59, 0.419, 2.09), (0.27, 0.084, 0.101), "Gasket", 0.033)
        p.lens((s * 0.59, 0.447, 2.151), 0.2, 0.017, "Rust")
    p.box((0, .945, 1.796), (1.796, .056, .216), "Cab lacquer", .015, bevel=.012)
    p.lens((0, .947, 1.906), .512, .023, "Tail lens")
    p.lens((0, 0.576, 2.081), 0.371, 0.124, "Ochre")
    label(p, "08-71", (0, 0.576, 2.094), 0.292, 0.074, "Gasket")
    p.box((0, 1.423, .09), (.615, .153, .218), "Cast", .047)
    p.lens((0, 1.424, .205), .529, .107, "Amber")
    label(p, "TAXI", (0, 1.424, .209), .331, .077, "Indigo steel")
    p.box((0, 0.384, 2.088), (1.591, 0.134, 0.06), "Cast", 0.037)
    for j in range(16):
        p.box(((j - 7.5) * 0.065, 0.39, 2.126), (0.034, 0.094, 0.027), "Gasket", 0.008)
    for j in (-1, 1):
        p.rod((j * 0.607, 0.889, 1.224), (j * 0.552, 1.246, 0.826), 0.017, "Zinc")
    p.finish("Night taxi waiting at the side street")


def kerbside():
    p = Part("01 - Road works")
    rng = Random(622)
    for s, z in ((-1, 8.91), (1, 10.19), (1, 3.28), (-1, -1.07)):
        x = s * (3.993 if s < 0 else 4.123)
        p.box((x, 0.028, z), (0.396, 0.055, 0.396), "Tyre", 0.017, Matrix.Rotation(0.25 * s, 3, "Y"), 0.009)
        p.lathe(
            (x, 0.05, z),
            Y,
            [
                (0, 0.176),
                (0.042, 0.171),
                (0.295, 0.106),
                (0.386, 0.087),
                (0.482, 0.062),
                (0.542, 0.049),
                (0.56, 0.048),
                (0.56, 0.033),
                (0.43, 0.052),
            ],
            ["Tyre", "Rust", "Putty", "Rust", "Putty", "Rust", "Gasket", "Gasket"],
            20,
        )
    p.finish("Traffic cones at the bay and delivery zone")
    for x, z in ((-4.55, 8.11), (4.19, 12.6), (-5.95, -6.75), (5.87, -8.18)):
        for y in (0.666, 1.262, 1.815, 2.033, 3.126, 4.302):
            p.lathe((x, y, z), Y, [(0, 0.081), (0.048, 0.081), (0.054, 0.077)], "Rim", 16)
            p.bolt((x, y + 0.021, z + 0.081), Z, 0.012, "Nickel")
        p.box((x, 1.17, z + 0.087), (0.211, 0.411, 0.069), "Cast", 0.019, bevel=0.008)
        p.lens((x, 1.211, z + 0.128), 0.153, 0.157, "Ochre")
        for j in range(4):
            p.lens((x, 1.149 + j * 0.033, z + 0.131), 0.091 + j * 0.009, 0.011, "Tyre", 0)
        for s in (-1, 1):
            p.pipe(
                [
                    (x + s * 0.067, 1.049, z + 0.089),
                    (x + s * 0.067, 0.945, z + 0.089),
                    (x + s * 0.067, 0.771, z),
                    (x + s * 0.067, 0.391, z),
                ],
                0.012,
                "Gasket",
                8,
                0.041,
            )
            for t in (-1, 1):
                p.bolt((x + s * 0.084, 1.18 + t * 0.171, z + 0.125), Z, 0.009, "Nickel")
        p.lathe((x, 0.143, z), Y, [(0, 0.214), (0.049, 0.214), (0.064, 0.169)], "Cast", 24)
        for k in range(8):
            p.bolt((x + 0.174 * cos(k * pi / 4), 0.202, z + 0.174 * sin(k * pi / 4)), Y, 0.023, "Zinc")
    p.finish("Fused lamp bases and access plates")
    for s in (-1, 1):
        for j in range(5):
            x = s * 4.46
            z = -1.08 - j * 1.47
            for k in range(14):
                # Elliptical utility chain links hang between the bollards.
                u = (k + 0.5) / 14
                center = Vector((x, 0.753 - 0.89 * u * (1 - u), z - u * 1.47))
                tangent = Vector((0, -0.89 * (1 - 2 * u), -1.47)).normalized()
                lateral = X if k % 2 else tangent.cross(X)
                links = [center + 0.071 * a * tangent + 0.032 * b * lateral for a, b in circle(12)]
                p.pipe(links + [links[0]], 0.008, "Zinc", 6)
    p.finish("Pedestrian chains")
    for x, z in ((-1.98, 13.12), (2.27, 4.58), (-2.5, -5.12), (1.38, 22.9)):
        for j in range(12):
            angle = j * pi / 6
            p.bolt((x + 0.396 * cos(angle), 0.012, z + 0.396 * sin(angle)), Y, 0.013, "Nickel")
        for j in range(-6, 7):
            for k in range(-6, 7):
                if j * j + k * k > 42:
                    continue
                p.box(
                    (x + j * 0.047, 0.027, z + k * 0.047),
                    (0.032, 0.005, 0.019),
                    "Cast",
                    rotate=Matrix.Rotation(0.71 * (-1) ** (j + k), 3, "Y"),
                )
    for x, z in ((-3.78, 6.55), (-3.83, 8.16), (3.48, 9.87), (3.78, 11.64), (-2.77, 12.42)):
        for i in range(14):
            angle = rng.uniform(0, tau)
            u = x + rng.uniform(-0.224, 0.224)
            v = z + rng.uniform(-0.35, 0.35)
            length = rng.uniform(0.053, 0.17)
            f = Vector((cos(angle), 0, sin(angle)))
            b = f.cross(Y)
            c = Vector((u, 0.009, v))
            coat = rng.choice(("Brass", "Rust", "Putty", "Burnt copper", "Ochre"))
            for s in (-1, 1):
                p.face(
                    p.points(
                        [c - f * length * 0.58, c + Y * 0.017, c + f * length * 0.52, c + b * s * length * 0.193]
                    ),
                    coat,
                )
    p.finish("Cast anti-slip studs and leaves along runoff")


def apartments():
    rng = Random(864)
    for s in (-1, 1):
        p = Part("02 - Walk ups", (s * 6.48, 0, 0), -s * pi / 2)
        for j, x in enumerate((-6.6, 0, 6.6)):
            # Wall brackets, isolators and a drain header join each outdoor unit.
            for floor in range(3):
                y = 4.96 + floor * 3.04
                if (j + floor) % 2:
                    for u in (x - 1.27, x + 1.74):
                        p.box((u, y - 0.675, 0.78), (0.962, 0.351, 0.432), "Patina", 0.034, bevel=0.014)
                        p.box((u, y - 0.489, 0.78), (1.015, 0.054, 0.491), "Rim", 0.019)
                        for i in range(9):
                            root = Vector(
                                (u + rng.uniform(-0.441, 0.441), y - 0.467, 0.78 + rng.uniform(-0.14, 0.14))
                            )
                            for m in range(5):
                                a = m * tau / 5 + rng.random()
                                f = Vector((cos(a), 0, sin(a)))
                                width = f.cross(Y) * rng.uniform(0.024, 0.056)
                                tip = root + f * rng.uniform(0.12, 0.25) + Y * rng.uniform(0.085, 0.49)
                                mid = root.lerp(tip, 0.53) + Y * 0.067
                                for d in (-1, 1):
                                    p.face(
                                        p.points([root, mid + d * width, tip, mid]),
                                        "Patina" if i % 2 else "Enamel",
                                    )
                    for sign in (-1, 1):
                        u = x + sign * 2.426
                        p.rod((u, y - 0.79, 1.04), (u, y + 1.472, 1.04), 0.027, "Rim", 8)
                    cable(p, (x - 2.43, y + 1.405, 1.04), (x + 2.43, y + 1.405, 1.04), 0.12, 0.012, "Tyre", 16)
                    for n in range(4):
                        u = x - 1.79 + n * 0.916
                        top = y + 1.286 + 0.12 * ((u - x) / 2.43) ** 2
                        h = rng.uniform(0.41, 1.023)
                        coat = ("Enamel", "Lacquer", "Mulberry", "Cast")[(n + j) % 4]
                        for k in range(9):

                            def cloth(a, v):
                                return (u + a * 0.074, top - v * h, 0.993 + 0.038 * sin(a * 2.51) + v * 0.114)

                            p.face(p.points([cloth(k, 0), cloth(k + 1, 0), cloth(k + 1, 1), cloth(k, 1)]), coat)
                        for k in (1, 8):
                            p.box((u + k * 0.074, top, 1.04), (0.024, 0.082, 0.051), "Ochre")
                else:
                    for u in (x - 1.83, x + 1.91):
                        for k in range(5):
                            p.arc(
                                (u + 0.12, y - 0.62, 0.661),
                                0.056 + k * 0.054,
                                0.065 + k * 0.054,
                                0,
                                tau,
                                0.016,
                                "Zinc",
                                20,
                            )
                        for t in (-1, 1):
                            p.beam(
                                (u + t * 0.411, y - 0.99, 0), (u + t * 0.411, y - 0.99, 0.734), 0.049, 0.044, "Rim"
                            )
                            p.beam(
                                (u + t * 0.411, y - 1.37, 0), (u + t * 0.411, y - 0.99, 0.56), 0.044, 0.044, "Zinc"
                            )
                        p.pipe(
                            [
                                (u + 0.426, y - 0.867, 0.266),
                                (u + 0.664, y - 0.867, 0.266),
                                (u + 0.664, 3.83, 0.266),
                                (x + 3.14, 3.83, 0.266),
                            ],
                            0.022,
                            "Cast",
                            8,
                            0.087,
                        )
            p.finish(f"Service brackets, balcony laundry and planters {j}")
        for j in range(3):
            x = -9.64 + j * 6.6
            for k in range(3):
                u = x + k * 0.196
                p.pipe(
                    [(u, 7.73, 0.51), (u, 4.12, 0.51), (u, 3.89, 0.68), (u, 3.29, 0.68)], 0.042, "Cast", 10, 0.082
                )
                for n in range(5):
                    p.lathe((u, 4.23 + 0.61 * n, 0.51), Y, [(-0.029, 0.057), (0.029, 0.057)], "Burnt copper", 10)
            p.box((x + 0.15, 3.61, 0.683), (0.631, 0.581, 0.343), "Zinc", 0.039)
            p.lens((x + 0.15, 3.617, 0.864), 0.539, 0.491, "Armour")
            for n in range(5):
                p.box((x + 0.15, 3.56 + 0.049 * n, 0.877), (0.437, 0.018, 0.059), "Rim")
            p.lens((x + 0.281, 3.433, 0.878), 0.069, 0.033, "Brake")
        p.finish("Distribution boxes and drops")


def track_detail():
    p = Part("08 - Light rail", (0, 0, -12), TRACK)
    for s in (-1, 1):
        for j in range(9):
            x = s * (0.92 + j * 1.81)
            p.beam((x, 4.81, -1.67), (x, 4.81, 1.64), 0.104, 0.122, "Zinc")
            for z in (-1.47, 1.47):
                p.box((x, 4.804, z), (0.273, 0.155, 0.296), "Cast", 0.021)
                for t in (-1, 1):
                    p.bolt((x + 0.084 * t, 4.725, z), -Y, 0.029, "Rim")
            for z in (-0.481, 0.481):
                p.box((x, 4.724, z), (0.054, 0.167, 0.744), "Rim", 0.016)
            for k in range(3):
                p.box((x + (k - 1) * 0.559, 5.955, 1.678), (0.453, 0.032, 0.083), "Rim")
        for z in (-0.714, -0.493, 0.493, 0.714):
            p.rod((0, 4.737, z), (s * 19, 4.737, z), 0.057, "Patina", 10)
        for k in range(7):
            y = 0.38 + k * 0.546
            p.box((s * 7.68, y, 1.115), (1.341, 0.047, 0.127), "Cast")
        p.pipe(
            [(s * 9, 5.42, 1.42), (s * 8.03, 5.42, 1.42), (s * 8.03, 0.246, 1.42), (s * 8.42, 0.246, 1.42)],
            0.102,
            "Zinc",
            12,
            0.203,
        )
        for n in range(9):
            p.lathe((s * 8.03, 0.467 + n * 0.548, 1.42), Y, [(-0.031, 0.136), (0.031, 0.136)], "Rim", 12)
    for k in range(21):
        x = (k - 10) * 0.556
        p.box((x, 5.074, 1.758), (0.21, 0.071, 0.216), "Rim", 0.012)
        for s in (-1, 1):
            p.bolt((x + s * 0.061, 5.072, 1.873), Z, 0.018, "Cast")
    p.finish("Bridge conduits, clamp rails, downpipes and display clips")


def tower_detail(p, i, layer, x, z, w, h):
    """Vary the service core, sunshades and roof plant by building age."""
    if abs(x) > 19:
        return
    rng = Random(1703 + i + layer * 101)
    front = z + 3.1
    core = x - w * 0.41
    for floor in range(1, int(h / 2.75)):
        y = floor * 2.75
        # Recessed banks of windows sit behind mullions and external shades.
        for j in range(6):
            u = x + (j - 2.3) * w * 0.153
            p.box((u, y + 1.31, front + 0.087), (0.053, 2.64, 0.143), "Zinc")
        p.box((x + 0.27, y + 2.22, front + 0.178), (w * 0.79, 0.126, 0.379), "Armour")
        p.box((x + 0.27, y + 0.364, front + 0.121), (w * 0.79, 0.117, 0.267), "Rim")
        for k in range(5):
            u = x + (k - 1.8) * w * 0.153
            for n in range(rng.randrange(1, 8)):
                p.box((u, y + 2.11 - n * 0.124, front + 0.112), (w * 0.132, 0.071, 0.087), "Cast")
            if rng.random() < 0.37:
                p.box((u + w * 0.032, y + 1.34, front + 0.085), (w * 0.06, 1.71, 0.064), "Armour")
        if (i + layer) % 3 == 0:
            for u in (x - w * 0.25, x + w * 0.347):
                p.box((u, y + 0.278, front + 0.479), (1.12, 0.703, 0.644), "Zinc", 0.048)
                for n in range(8):
                    p.box((u, y + 0.051 + n * 0.068, front + 0.821), (0.898, 0.032, 0.039), "Gasket")
                p.pipe(
                    [
                        (u + 0.448, y + 0.183, front + 0.434),
                        (u + 0.688, y + 0.183, front + 0.434),
                        (u + 0.688, y + 0.852, front + 0.434),
                        (u + 0.688, y + 0.852, front - 0.086),
                    ],
                    0.033,
                    "Rim",
                    8,
                    0.142,
                    3,
                )
        elif (i + layer) % 3 == 1:
            p.box((x + 0.32, y + 0.136, front + 0.42), (w * 0.793, 0.138, 1.19), "Concrete")
            p.rod(
                (x - w * 0.34, y + 1.16, front + 0.948), (x + w * 0.45, y + 1.16, front + 0.948), 0.038, "Rim", 8
            )
            for n in range(13):
                u = x - w * 0.34 + w * 0.79 * n / 12
                p.rod((u, y + 0.155, front + 0.948), (u, y + 1.16, front + 0.948), 0.019, "Cast", 6)
        else:
            p.lens((core, y + 1.39, front + 0.414), 0.104, 2.49, "Cold window" if floor % 3 else "Distant rib")
            for k in range(6):
                p.box((core, y + 0.43 + k * 0.361, front + 0.491), (0.614, 0.072, 0.114), "Rim")
        if layer == 0:
            for side in (-1, 1):
                for k in range(4):
                    p.box(
                        (x + side * w * 0.5, y + 1.32, z - 2.13 + 1.41 * k),
                        (0.094, 1.51, 1.108),
                        "Glass" if rng.random() < 0.76 else "Warm slot",
                    )
    for s in (-1, 1):
        p.rod((core + s * 0.284, 1, front + 0.481), (core + s * 0.284, h + 0.07, front + 0.481), 0.047, "Zinc", 8)
        for j in range(3):
            u = x + s * (w * 0.32 + j * 0.229)
            p.lathe(
                (u, h, z + 0.84),
                Y,
                [(0, 0.094), (0.169, 0.094), (0.221, 0.067), (0.976, 0.067), (1.01, 0.106)],
                "Rim",
                8,
            )
    p.box((x, h + 0.09, z), (w + 0.25, 0.171, 6.486), "Zinc")
    for n in range(11):
        p.box((x + 0.716, h + 0.386 + 0.127 * n, z + 2.127), (w * 0.447, 0.071, 0.117), "Armour")
    for j in range(4):
        y = h + 1.252 + j * 0.454
        p.beam((x - 0.527, y, z), (x + 0.527, y, z), 0.056, 0.071, "Zinc")
        p.beam((x - 0.449, y, z), (x + 0.449, y + 0.449, z), 0.047, 0.052, "Cast")
    if abs(x) < 10:
        label(p, f"{13+layer*3+i:02}", (core, 7.977, front + 0.397), 0.615, 0.843, "Putty")


def skywalk():
    # A glazed pedestrian link between the upper floors behind the moving train.
    p = Part("10 - Transfer concourse", (-1.37, 0, -21.08), 0.105)
    for y in (8.57, 10.916):
        p.box((0, y, 0), (16.49, 0.177, 2.405), "Cast", 0.053)
        p.box((0, y + 0.04, 1.218), (16.56, 0.049, 0.115), "Rim")
    for j in range(15):
        x = (j - 7) * 1.046
        p.box((x, 9.73, 0.036), (0.977, 2.117, 0.084), "Glass")
        p.box((x, 9.005, 1.107), (1.029, 0.672, 0.121), "Armour")
        p.box((x - 0.519, 9.736, 1.141), (0.061, 2.14, 0.08), "Zinc")
        if j % 5 != 0:
            p.lens((x, 10.563, 0.093), 0.903, 0.041, "Warm slot" if j < 6 else "Cold window")
        if j % 4 == 1:
            p.lens((x, 9.731, 0.105), 0.36, 1.07, "Distant rib")
        p.box((x, 9.691, 1.061), (1.041, 0.041, 0.069), "Rim")
        if j % 2 == 0:
            p.beam((x - 0.513, 8.703, 1.237), (x + 0.513, 10.819, 1.237), 0.087, 0.096, "Zinc")
        else:
            p.beam((x - 0.513, 10.819, 1.237), (x + 0.513, 8.703, 1.237), 0.087, 0.096, "Zinc")
        p.box((x, 8.389, 0.04), (0.121, 0.199, 2.317), "Armour")
    for j in range(4):
        p.rod((-8.31, 8.32, -0.719 + j * 0.368), (8.31, 8.32, -0.719 + j * 0.368), 0.062, "Patina", 10)
    for s in (-1, 1):
        p.box((s * 7.64, 6.48, 0), (1.329, 12.961, 3.044), "Cement", 0.119)
        p.box((s * 7.64, 9.74, 1.578), (0.691, 5.767, 0.276), "Armour")
        for j in range(11):
            p.lens((s * 7.64, 7.051 + j * 0.528, 1.739), 0.395, 0.276, "Distant rib" if s > 0 else "Warm slot")
    p.finish("Upper station walkway and lift towers")


def line_equipment():
    p = Part("08 - Light rail", (0, 0, -12), TRACK)
    # The power rail is on the opposite side of the parapet. Access gates,
    # insulators and signals stay outside the moving vehicle's swept volume.
    for side in (-1, 1):
        for x in (side * 5.983, side * 12.14, side * 18.32):
            p.box((x, 7.467, 1.491), (0.137, 3.114, 0.153), "Zinc", 0.018)
            p.box((x, 8.719, 0.033), (0.163, 0.154, 3.411), "Cast", 0.016)
            p.beam((x, 8.046, 1.493), (x, 8.751, 0.916), 0.087, 0.092, "Rim")
            p.beam((x, 8.046, -1.493), (x, 8.751, -0.916), 0.087, 0.092, "Rim")
            p.box((x, 7.467, -1.491), (0.137, 3.114, 0.153), "Zinc", 0.018)
            for sign in (-1, 1):
                p.box((x, 6.154, sign * 1.487), (0.285, 0.458, 0.28), "Cast", 0.022)
                for k in range(4):
                    p.lathe(
                        (x, 8.457 + k * 0.05, sign * 0.55),
                        Y,
                        [(0, 0.066), (0.023, 0.084), (0.032, 0.058)],
                        "Patina",
                        10,
                    )
            for j in range(6):
                p.box((x, 6.503 + 0.321 * j, 1.586), (0.186, 0.044, 0.093), "Rim")
        x = side * 5.983
        p.box((x, 7.11, 1.625), (0.373, 0.94, 0.231), "Gasket", 0.056)
        for j in range(3):
            p.lathe(
                (x, 6.828 + j * 0.283, 1.75),
                Z,
                [(0, 0.119), (0.022, 0.119), (0.043, 0.103)],
                ("Gutter" if side < 0 else "Amber") if j == 1 else "Armour",
                16,
            )
        p.lens((x, 6.433, 1.711), 0.302, 0.175, "Ochre")
        label(p, "B2" if side < 0 else "B3", (x, 6.433, 1.724), 0.216, 0.105, "Tyre")
        for j in range(10):
            u = side * (0.53 + j * 1.072)
            p.box((u, 6.091, 1.559), (0.051, 0.409, 0.063), "Rim")
            p.box((u, 6.033, 1.546), (1.067, 0.026, 0.032), "Zinc")
            p.box((u, 5.931, -1.261), (0.171, 0.207, 0.166), "Putty")
        p.rod((0, 6.044, -1.261), (side * 21, 6.044, -1.261), 0.048, "Rim")
        for j in range(11):
            u = side * (6.671 + j * 1.05)
            p.box((u, 5.41, 1.781), (0.859, 0.45, 0.092), "Armour", 0.016)
            for t in range(4):
                p.box((u, 5.26 + t * 0.096, 1.842), (0.734, 0.03, 0.052), "Rim")
            for v in (-1, 1):
                p.bolt((u + v * 0.394, 5.417, 1.829), Z, 0.016, "Rim")
    for k in range(2):
        z = -0.772 + 1.536 * k
        cable(p, (-12, 8.504, z), (12, 8.504, z), 0.191, 0.017, "Gasket", 32)
        for j in range(23):
            u = j - 11
            p.rod((u, CONTACT_HEIGHT, z), (u, 8.313 + 0.191 * (u / 12) ** 2, z), 0.009, "Zinc", 6)
        p.rod((-12, CONTACT_HEIGHT, z), (12, CONTACT_HEIGHT, z), CONTACT_RADIUS, "Cast", 8)
    p.finish("Conductor supports, blocks and insulated feeders")


def shop_services():
    # Retrofitted fire escape on the exposed gable, with boxed steel landings.
    p = Part("02 - Walk ups", (6.44, 0, -5.93), -pi / 2)
    # Recess the stair into the gable to keep the end meters visible.
    p.rotation @= Matrix.Diagonal((1.0, 1.0, 0.68))
    for storey in range(3):
        y = 3.87 + storey * 3.04
        sign = (-1) ** storey
        for t in (-1, 1):
            p.box((t * 2.3, y, 0.92), (1.22, 0.177, 1.921), "Cast", 0.019)
            p.beam((t * 2.3, y - 1.276, 0.018), (t * 2.3, y - 0.089, 1.76), 0.087, 0.087, "Zinc")
            p.rod((t * 2.84, y, 1.794), (t * 2.84, y + 3.04, 1.794), 0.069, "Cast")
            for k in range(5):
                p.rod((t * (1.8 + k * 0.246), y, 1.815), (t * (1.8 + k * 0.246), y + 1.11, 1.815), 0.018, "Rim", 8)
            p.rod((t * 1.74, y + 1.11, 1.815), (t * 2.89, y + 1.11, 1.815), 0.036, "Rim", 8)
        for k in range(16):
            u = sign * (-1.67 + 0.221 * k)
            step = y + 0.19 * (k + 1)
            p.box((u, step, 1.196), (0.269, 0.061, 1.133), "Zinc", 0.012)
            p.box((u - sign * 0.119, step + 0.031, 1.196), (0.029, 0.013, 1.13), "Ochre")
            p.rod((u, step, 1.727), (u, step + 1.061, 1.727), 0.018, "Cast", 8)
        for z in (0.653, 1.727):
            p.beam((-sign * 1.79, y - 0.016, z), (sign * 1.792, y + 3.026, z), 0.137, 0.083, "Cast")
            p.rod((-sign * 1.79, y + 1.157, z), (sign * 1.792, y + 4.214, z), 0.039, "Rim", 10)
        p.box((-sign * 2.37, y + 1.27, 0), (1.11, 2.31, 0.131), "Enamel")
        p.lens((-sign * 2.37, y + 2.57, 0.117), 0.721, 0.069, "Cold window")
        p.finish(f"Emergency stair and landing {storey+1}")
    # Independent downpipes and insulated heating lines, clipped to masonry.
    for side in (-1, 1):
        p = Part("02 - Walk ups", (side * 6.48, 0, 0), -side * pi / 2)
        for x in (-8.994, -3.135, 3.03, 9.174):
            for i in range(3):
                u = x + 0.119 * i
                p.pipe(
                    [
                        (u, 12.238, 0.527),
                        (u, 3.823, 0.527),
                        (u, 3.392, 0.786),
                        (u, 0.571, 0.786),
                        (u, 0.328, 1.221),
                    ],
                    0.048 if i else 0.061,
                    ("Zinc", "Burnt copper", "Patina")[i],
                    10,
                    0.128,
                    4,
                )
                for j in range(7):
                    y = 0.729 + 1.417 * j
                    z = 0.786 if y < 3.7 else 0.527
                    p.lathe(
                        (u, y, z), Y, [(-0.041, 0.068), (-0.036, 0.079), (0.03, 0.079), (0.041, 0.068)], "Cast", 10
                    )
                    p.box((u, y, z * 0.49), (0.077, 0.074, z), "Zinc")
            p.box((x + 0.096, 0.219, 1.244), (0.48, 0.174, 0.419), "Gasket", 0.029)
            for j in range(6):
                p.box((x - 0.089 + j * 0.071, 0.312, 1.244), (0.034, 0.024, 0.409), "Rim")
        p.finish("Rainwater outlets, pipe collars and wall clamps")
    p = Part("04 - Electric service", (5.62, 0.14, 2.788), -0.454)
    p.box((0, 0.838, 0), (0.651, 1.671, 0.485), "Zinc", 0.051, bevel=0.033)
    p.box((0, 1.137, 0.248), (0.551, 0.83, 0.068), "Enamel", 0.044, bevel=0.021)
    p.lens((0, 1.271, 0.287), 0.415, 0.29, "Glass")
    label(p, "02", (0, 1.291, 0.294), 0.273, 0.181, "Fluorescent")
    for i in range(4):
        p.lens((-0.15 + i * 0.101, 1.064, 0.289), 0.064, 0.023, "Gutter" if i < 3 else "Brake")
    for i in range(9):
        p.box((0, 0.177 + 0.047 * i, 0.259), (0.513, 0.021, 0.066), "Armour", 0.009)
    for s in (-1, 1):
        p.pipe(
            [
                (s * 0.281, 0.439, 0),
                (s * 0.446, 0.439, 0.055),
                (s * 0.446, 0.279, 0.255),
                (s * 0.322, 0.279, 0.449),
                (s * 0.241, 0.818, 0.342),
            ],
            0.026,
            "Gasket",
            10,
            0.101,
        )
        p.box((s * 0.224, 0.849, 0.342), (0.063, 0.17, 0.094), "Rim", 0.014)
    p.finish("Kerbside slow charger and docked connectors")


def track_access():
    # Service bays at the two ends of the crossing. Their open-backed route
    # plates face the waiting street, clear of the spectrum's end columns.
    p = Part("08 - Light rail", (0, 0, -12), TRACK)
    for s in (-1, 1):
        x = s * 6.979
        p.box((x, 6.57, 1.804), (1.922, 1.029, 0.229), "Armour", 0.087, bevel=0.031)
        p.lens((x, 6.57, 1.929), 1.801, 0.906, "Enamel")
        label(p, "02", (x - 0.404, 6.582, 1.946), 0.771, 0.614, "Cold window")
        label(p, "LOCAL", (x + 0.413, 6.746, 1.946), 0.735, 0.191, "Putty")
        for j in range(3):
            u = x + 0.199 + j * 0.229
            for t in (-1, 1):
                p.beam((u, 6.345 + t * 0.119, 1.953), (u + 0.122, 6.345, 1.953), 0.047, 0.036, "Warm slot")
        for k in (-1, 1):
            p.box((x + k * 0.691, 6.122, 1.717), (0.121, 0.911, 0.223), "Cast")
        p.box((x, 4.262, 1.279), (1.918, 0.883, 0.216), "Cast", 0.053)
        for k in range(12):
            p.box(
                (x + (k - 5.5) * 0.145, 4.258, 1.405),
                (0.081, 0.542, 0.084),
                "Ochre" if k % 2 else "Gasket",
                rotate=Matrix.Rotation(-0.267 * s, 3, "Z"),
            )
        for t in (-1, 1):
            p.rod((x + t * 0.43, 0.318, 1.693), (x + t * 0.43, 4.813, 1.693), 0.043, "Rim", 8)
        for k in range(15):
            y = 0.448 + k * 0.296
            p.rod((x - 0.434, y, 1.697), (x + 0.434, y, 1.697), 0.026, "Zinc", 8)
            if k % 3 == 1:
                for t in (-1, 1):
                    p.beam((x + t * 0.43, y, 1.072), (x + t * 0.43, y, 1.697), 0.071, 0.066, "Cast")
        for j in range(10):
            u = s * (j + 0.5) * 0.59
            p.box((u, 4.838, 1.567), (0.537, 0.105, 0.208), "Armour", 0.011)
            p.lens((u, 4.824, 1.681), 0.414, 0.033, "Rim")
            for k in (-1, 1):
                p.bolt((u + k * 0.237, 4.842, 1.68), Z, 0.012, "Nickel")
        for j in range(7):
            u = s * (6.625 + 0.559 * j)
            p.box((u, 6.336, -1.461), (0.52, 0.904, 0.074), "Glass", 0.021)
            p.box((u, 6.877, -1.466), (0.558, 0.055, 0.077), "Rim")
    p.finish("Route numbers, access ladders and bridge bearing covers")


def dress_street():
    refreshment_kiosk()
    cookline()
    service_cart()
    two_wheeler()
    refrigerated_body()
    parked_cab()
    kerbside()
    apartments()
    track_detail()
    skywalk()
    line_equipment()
    shop_services()
    track_access()


def lyrics():
    p = Part("11 - Transparent lettering [6]", actor=6)
    for title, width, height, cy, cz, row, rows in [
        ("Lead", 8.4, 1.85, 2.42, 0, 0.5, 319),
        ("Translation", 7.4, 0.5, 1.155, 0.12, 320.5, 79),
    ]:
        uv = []
        for i in range(33):
            u = i / 32
            q = 2 * u - 1
            p.points([(q * width / 2, cy + (0.5 - v) * height, cz - 0.32 * q * q) for v in (0, 1)])
            uv.extend([((0.5 + 1023 * u) / 1024, (row + rows * v) / 560) for v in (0, 1)])
            if i:
                start = 2 * i - 2
                face = [start, start + 1, start + 3, start + 2]
                p.face(face, "Lyric UV", True, [uv[index] for index in face])
        obj = p.finish(title)
        obj["Strip Width"] = width
        # Leave the guides selectable in Blender, but never render a blank panel.
        obj.display_type = "WIRE"
        obj.hide_render = True


def inspection_rig():
    scene = bpy.context.scene
    group = bpy.data.collections.new("12 - Camera and spot lights")
    scene.collection.children.link(group)
    lens = bpy.data.cameras.new("55 mm - vertical fit")
    lens.sensor_fit = "VERTICAL"
    lens.sensor_height, lens.lens = 24, 55
    lens.clip_start, lens.clip_end = 0.10, 200
    camera = bpy.data.objects.new("Night Shift", lens)
    group.objects.link(camera)
    # Match the static 16:9 view in CreateTidegateCamera.
    camera.location = blender((-.18, 1.16, 4.93 * 55 / 12))
    target = Vector(blender((-.0162, 1.56, 0)))
    camera.rotation_euler = (target - camera.location).to_track_quat("-Z", "Y").to_euler()
    scene.camera = camera
    scene.render.resolution_x, scene.render.resolution_y = 1920, 1080
    scene.world = bpy.data.worlds.new("Night")
    scene.world.color = linear("27234a")
    for pos, target, color, intensity, reach in SPOTS:
        light = bpy.data.lights.new("Service spot", "SPOT")
        light.color = linear(color)
        light.energy = intensity * 4 * pi
        light.spot_size = 2 * acos(0.62)
        light.spot_blend = 1 - acos(0.90) / acos(0.62)
        light.use_custom_distance = True
        light.cutoff_distance = reach
        obj = bpy.data.objects.new(light.name, light)
        group.objects.link(obj)
        obj.location = blender(pos)
        direction = Vector(blender(Vector(target) - Vector(pos)))
        obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()


def pack_material(mat):
    def srgb(c):
        return round(255 * (12.92 * c if c <= 0.0031308 else 1.055 * c ** (1 / 2.4) - 0.055))

    kind = mat["MCH4 Material"]
    gain = round(16 * mat["MCH4 Gain"])
    rgb = [srgb(c) for c in mat.diffuse_color[:3]]
    surface = (round(mat.roughness * 15) << 4) | round(mat.metallic * 15)
    band = mat["Spectrum Band"]
    # A type 11 area light uses binary16 radiance in U, V and overlay U.
    if kind == 11:
        energy = [c * mat["MCH4 Gain"] for c in mat.diffuse_color[:3]]
        red, green, blue = unpack("<3H", pack("<3e", *energy))
        return (kind, 16, *rgb, surface, blue, 0), (red, green)
    return (kind, gain, *rgb, surface, band + 1, mat["Spectrum Meter"]), None


def export(path):
    vertex = Struct("<3f3h2H6B2H")
    vertices = bytearray()
    indices = array("I")
    counts = Counter()
    actors = []
    scene = bpy.context.scene
    objects = [ob for ob in scene.objects if ob.type == "MESH"]
    for obj in objects:
        obj.data.calc_loop_triangles()
        counts[obj.users_collection[0].name] += len(obj.data.loop_triangles)
    print("Blender tessellation:", sorted(counts.items()), flush=True)
    if not 0 < sum(counts.values()) < 600_000:
        raise ValueError(f"Triangle budget exceeded: {sum(counts.values())}")

    def append(obj):
        mesh = obj.data
        materials = [pack_material(m) for m in mesh.materials]
        matrix = obj.matrix_world.copy()
        if obj["MCH4 Actor"] == 5:
            matrix.translation -= Vector(blender(TRAIN))
        normal_matrix = matrix.to_3x3().inverted().transposed()
        uv = mesh.uv_layers.active.data if mesh.uv_layers.active else None
        strip_width = obj.get("Strip Width")
        # Split packed vertices only at material, UV and normal boundaries.
        shared = {}
        corners = mesh.corner_normals
        for tri in mesh.loop_triangles:
            if not tri.area > 0:
                raise ValueError(f"Degenerate triangle in {obj.name}: {tri.polygon_index}")
            mat, radiance = materials[tri.material_index]
            phase = (mat[6] - 1) / 18 if mat[0] == 23 and mat[6] else 0
            for vi, loop in zip(tri.vertices, tri.loops):
                u, v = uv[loop].uv if uv else (phase, 0)
                if strip_width:
                    q = 2 * mesh.vertices[vi].co.x / strip_width
                    normal = Vector((1.28 * q / strip_width, 0, 1)).normalized()
                else:
                    normal = machi((normal_matrix @ corners[loop].vector).normalized())
                nx, ny, nz = (round(c * 32767) for c in normal)
                a, b = radiance or (round(u * 65535), round(v * 65535))
                key = vi, nx, ny, nz, a, b, tri.material_index
                index = shared.get(key)
                if index is None:
                    index = shared[key] = len(vertices) // vertex.size
                    xyz = machi(matrix @ mesh.vertices[vi].co)
                    vertices.extend(vertex.pack(*xyz, nx, ny, nz, a, b, *mat))
                indices.append(index)

    for obj in objects:
        if obj["MCH4 Actor"] == 0:
            append(obj)
    static_count = len(indices)
    for kind, pivot, axis in ACTORS:
        start = len(indices)
        for obj in objects:
            if obj["MCH4 Actor"] == kind:
                append(obj)
        if len(indices) == start:
            raise ValueError(f"Missing actor {kind}")
        actors.append(pack("<3I6f", kind, start, len(indices) - start, *pivot, *axis))
    if len(indices) != sum(counts.values()) * 3:
        raise ValueError("Unassigned mesh")
    if sys.byteorder != "little":
        indices.byteswap()
    with path.open("wb") as out:
        out.write(
            pack(
                "<4s5I4f3I",
                b"MCH4",
                len(vertices) // vertex.size,
                len(indices),
                1,
                1,
                1,
                0,
                0,
                1,
                14,
                len(actors),
                static_count,
                len(SPOTS),
            )
        )
        out.write(pack("<3f", 0, 2.42, 0))
        for actor in actors:
            out.write(actor)
        for pos, target, color, intensity, reach in SPOTS:
            direction = (Vector(target) - Vector(pos)).normalized()
            out.write(pack("<13f", *pos, *direction, *linear(color), intensity, reach, 0.90, 0.62))
        out.write(vertices)
        out.write(indices)
        out.write(bytes(4))  # 1x1 transparent Sign texture


def build(raw, blend):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.context.preferences.filepaths.save_version = 0
    bpy.context.preferences.filepaths.file_preview_type = "NONE"
    palette()
    pavement()
    tenements()
    diner()
    exchange()
    delivery_van()
    scooter()
    cross_street()
    viaduct()
    monorail()
    dress_street()
    lyrics()
    inspection_rig()
    bpy.context.view_layer.update()
    export(raw)
    bpy.data.orphans_purge(do_recursive=True)
    bpy.ops.wm.save_as_mainfile(filepath=str(blend), compress=True)


if __name__ == "__main__":
    build(*map(Path, sys.argv[sys.argv.index("--") + 1 :]))
