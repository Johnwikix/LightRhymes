"""Neon Tidegate. Invoke via Blender MCP with -- <scene.machi> <editable.blend>.

All design coordinates are MCH4 metres (+Y up, camera at +Z). The saved
Blender scene uses +Z up, includes the DXR spots and a 55 mm inspection camera.
The train is parked over the canal in Blender. Its translation is removed on
export, leaving the runtime free to slide it along the inclined track.
"""

from array import array
from collections import Counter
from functools import lru_cache
from math import acos, atan, cos, pi, radians, sin, tau
from pathlib import Path
from random import Random
from struct import Struct, pack
import sys

import bpy
from mathutils import Matrix, Vector


X, Y, Z = Vector((1, 0, 0)), Vector((0, 1, 0)), Vector((0, 0, 1))
WHEEL = Vector((-6.90, 2.18, -2.0))
TRAIN = Vector((0, 6.30, -12))
TRACK = -atan(.22)
ACTORS = [(3, WHEEL, Z), (5, Vector(), X), (6, Vector(), Z)]
SPOTS = [
    ((-4.95, 3.55, -1.40), (-5.85, .30, -.50), "26e8de", 4.6, 5.4),
    ((5.00, 3.80, .15), (5.85, .25, 1.25), "ff465b", 4.4, 5.6),
    ((4.90, 1.30, 3.0), (3.50, .10, 4.40), "ffc083", 2.3, 4.1),
    ((-5.10, 1.50, 3.2), (-3.60, .10, 4.80), "756bff", 2.8, 4.3),
]


def blender(p):
    return p[0], -p[2], p[1]


def machi(p):
    return p[0], p[2], -p[1]


def linear(rgb):
    def convert(c):
        return c / 12.92 if c <= .04045 else ((c + .055) / 1.055) ** 2.4

    return tuple(convert(b / 255) for b in bytes.fromhex(rgb))


def paint(name, rgb, rough, metal=0., kind=0, gain=0., band=-1, meter=0):
    mat = bpy.data.materials.new(name)
    mat["MCH4 Material"] = kind
    mat["MCH4 Gain"] = gain
    mat["Spectrum Band"] = band
    mat["Spectrum Meter"] = meter
    mat.diffuse_color = (*linear(rgb), 1.)
    mat.roughness, mat.metallic = rough, metal
    shader = next(node for node in mat.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
    shader.inputs["Base Color"].default_value = mat.diffuse_color
    shader.inputs["Metallic"].default_value = metal
    shader.inputs["Roughness"].default_value = rough
    if gain:
        shader.inputs["Emission Color"].default_value = mat.diffuse_color
        shader.inputs["Emission Strength"].default_value = gain
    return mat


def palette():
    paint("Indigo steel", "202c43", .46, .78)
    paint("Armour", "273548", .55, .24)
    paint("Gasket", "101626", .70)
    paint("Terrace", "151c30", .68, .16)
    paint("Lacquer", "67273d", .40, .22)
    paint("Mulberry", "38213d", .41, .21)
    paint("Burnt copper", "a55f47", .37, .79)
    paint("Brass", "c99568", .35, .86)
    paint("Rim", "668088", .33, .88)
    paint("Nickel", "a8c3c6", .28, .90)
    paint("Zinc", "4b5c72", .51, .76)
    paint("Patina", "2f5359", .42, .69)
    paint("Enamel", "275461", .36, .20)
    paint("Aubergine", "302445", .49, .14)
    paint("Coach", "98acb7", .39, .31)
    paint("Glass", "111b32", .21, .36)
    paint("Deck", "344054", .58, .60, 4)
    paint("Concrete", "282f43", .73, .04, 9)
    paint("Canal", "16222c", .045, kind=22)
    paint("Amber", "ffc083", .40, kind=3, gain=.50)
    paint("Warm slot", "ffc083", .41, kind=3, gain=.25)
    paint("Brake", "ff3745", .42, kind=3, gain=.38)
    paint("Pilot", "756bff", .45, kind=23, gain=.66)
    paint("Gutter", "26e8de", .44, kind=23, gain=.68)
    paint("Scarlet", "ff465b", .41, kind=23, gain=.81)
    paint("Ice", "6acbff", .39, kind=23, gain=.62)
    paint("Orchid", "df5bff", .40, kind=23, gain=.68)
    paint("Rose", "fc4686", .39, kind=23, gain=.75)
    paint("Beacon", "ff9b52", .38, kind=23, gain=.73)
    paint("Cold window", "69afff", .42, kind=23, gain=.38)
    paint("Rose window", "fd599a", .42, kind=23, gain=.38)
    paint("Distant rib", "427dba", .44, kind=23, gain=.25)
    paint("Fading rib", "365288", .44, kind=23, gain=.19)
    paint("Lyric UV", "000000", .45, kind=8)
    # Material 23 has separate band and meter fields. The band determines
    # frequency, the meter selects direct, grouped or total power and row.
    ramp = ("26e8c7", "26e8de", "36e6f1", "49dfff", "59d4ff", "60caff", "71bdff",
            "72abff", "7899ff", "8682ff", "956bff", "a56cff", "bc6bff", "cf65ff",
            "de62fc", "ef5fea", "ff5abd", "ff549e", "ff4a84")
    for i, color in enumerate(ramp):
        paint(f"Arc {i:02}", "26e8de", .36, kind=23, gain=.95, band=i, meter=33)
        paint(f"Fin {i:02}", "ff465b", .36, kind=23, gain=1.04, band=i, meter=34)
        for row in range(5):
            paint(f"Arch {i:02}.{row}", color, .36, kind=23, gain=1.12, band=i, meter=1+row)
    for group, color in enumerate(("78ffeb", "91dcff", "e093ff", "ff9ba8")):
        for row in range(5):
            paint(f"Peak {group}.{row}", color, .36, kind=23, gain=1.20, meter=6+5*group+row)
    for k in range(7):
        paint(f"Power {k}", "ffb65c", .36, kind=23, gain=1.06, meter=26+k)


@lru_cache(None)
def circle(n):
    return [(cos(tau * i / n), sin(tau * i / n)) for i in range(n)]


def chamfer(w, h, c):
    """Counterclockwise section with 45 degree strokes."""
    x, y = w / 2, h / 2
    if not c:
        return [(-x, -y), (x, -y), (x, y), (-x, y)]
    c = min(c, .95 * x, .95 * y)
    return [(-x+c, -y), (x-c, -y), (x, -y+c), (x, y-c),
            (x-c, y), (-x+c, y), (-x, y-c), (-x, -y+c)]


def basis(axis):
    z = Vector(axis).normalized()
    x = (Y if abs(z.y) < .96 else Z).cross(z).normalized()
    return x, z.cross(x), z


def rounded_path(path, radius, steps=6):
    """Round elbows with tangent quadratic segments, preserving both endpoints."""
    points = list(map(Vector, path))
    yield points[0]
    for a, b, c in zip(points, points[1:], points[2:]):
        radius_here = min(radius, .45 * (b-a).length, .45 * (c-b).length)
        start = b + (a-b).normalized() * radius_here
        end = b + (c-b).normalized() * radius_here
        for i in range(steps+1):
            t = i / steps
            yield start.lerp(b, t).lerp(b.lerp(end, t), t)
    yield points[-1]


class Part:
    """A named editable mesh per mechanical assembly, sharing ring vertices."""

    def __init__(self, group, origin=(0, 0, 0), yaw=0., actor=0):
        self.group = group
        self.origin = Vector(origin)
        self.actor = actor
        self.rotation = Matrix.Rotation(yaw, 3, 'Y')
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
                self.face((a[i-1], a[i], b[i], b[i-1]), coat, smooth)
        if cap and not loop:
            self.face(reversed(sections[0]), mat[0] if isinstance(mat, list) else mat)
            self.face(sections[-1], mat[-1] if isinstance(mat, list) else mat)

    def box(self, center, size, mat, cut=0, rotate=None, bevel=0):
        w, h, d = size
        if bevel:
            bevel = min(bevel, .25 * min(size))
            cut = max(cut, bevel)
            profile = [(-d/2, bevel), (-d/2+bevel, 0), (d/2-bevel, 0), (d/2, bevel)]
        else:
            profile = [(-d/2, 0), (d/2, 0)]
        rings = []
        for z, inset in profile:
            outline = chamfer(w-2*inset, h-2*inset, cut-.55*inset)
            ring = [Vector((x, y, z)) for x, y in outline]
            if rotate is not None:
                ring = [rotate @ p for p in ring]
            rings.append([Vector(center) + p for p in ring])
        self.loft(rings, mat)

    def beam(self, a, b, width, depth, mat, cut=0):
        a, b = Vector(a), Vector(b)
        x, y, _ = basis(b-a)
        outline = chamfer(width, depth, cut)
        self.loft([[p + x*u + y*v for u, v in outline] for p in (a, b)], mat)

    def lens(self, center, width, height, mat, bevel=.012):
        # Flush luminous insert facing +Z. Avoid adding hidden luminous
        # back faces or side walls to the DXR emitter distribution.
        x, y, z = center
        self.face(self.points((x+u, y+v, z) for u, v in chamfer(width, height, bevel)), mat)

    def lathe(self, center, axis, profile, mat, sides=24, smooth=True, loop=False):
        # Ordered pairs are (axial station, radius). A closed profile winds
        # from back to front on the outer skin and returns through the bore.
        x, y, z = basis(axis)
        spokes = [x*u + y*v for u, v in circle(sides)]
        self.loft([[Vector(center) + z*s + p*r for p in spokes] for s, r in profile],
                  mat, smooth, loop=loop)

    def rod(self, a, b, radius, mat, sides=12):
        a, b = Vector(a), Vector(b)
        self.lathe(a, b-a, [(0, radius), ((b-a).length, radius)], mat, sides)

    def bolt(self, p, axis, radius=.025, mat="Brass"):
        self.lathe(p, axis, [(-.1*radius, radius), (.55*radius, radius),
                            (.72*radius, .78*radius)], mat, 6, smooth=False)

    def pipe(self, path, radius, mat, sides=12, bend=0., steps=6):
        path = list(rounded_path(path, bend, steps)) if bend else list(map(Vector, path))
        # Parallel transport the cross-section to avoid twisting at vertical bends.
        x = basis(path[1]-path[0])[0]
        rings = []
        for i, p in enumerate(path):
            tangent = (path[min(i+1, len(path)-1)] - path[max(0, i-1)]).normalized()
            y = tangent.cross(x).normalized()
            x = y.cross(tangent)
            rings.append([p + radius*(x*u + y*v) for u, v in circle(sides)])
        self.loft(rings, mat, True)

    def arc(self, center, inner, outer, a, b, thickness, mat, steps, bevel=0):
        # The axial and radial axes span a section facing increasing angle.
        ring = chamfer(thickness, outer-inner, bevel)
        rings = []
        for j in range(steps+1):
            t = a + (b-a) * j / steps
            radial = Vector((cos(t), sin(t), 0))
            rings.append([Vector(center) + radial*((inner+outer)/2 + r) + Z*z for z, r in ring])
        self.loft(rings, mat)


def cable(part, a, b, sag, radius, mat="Gasket", segments=24):
    path = []
    for i in range(segments+1):
        t = i / segments
        path.append(Vector(a).lerp(Vector(b), t) - Y*(4*sag*t*(1-t)))
    part.pipe(path, radius, mat, 8)


def flywheel():
    frame = Part("01 - Sluice drum", WHEEL)
    # A stepped casting with exposed race, rebate and rear retaining lips.
    frame.lathe((0, 0, 0), Z, [(-.27, 1.90), (-.22, 1.97), (.17, 1.97), (.21, 1.92),
                              (.21, 1.66), (.16, 1.62), (-.23, 1.62), (-.27, 1.66)],
                ["Zinc", "Indigo steel", "Rim", "Armour", "Patina", "Gasket", "Zinc", "Armour"],
                192, smooth=False, loop=True)
    for r, z, mat in [(1.65, .218, "Rim"), (1.605, .155, "Burnt copper"),
                      (1.50, .062, "Rim"), (1.49, -.24, "Zinc"), (1.95, -.16, "Rim")]:
        frame.lathe((0, 0, z), Z, [(-.024, r+.026), (.017, r+.026), (.025, r+.014),
                                   (.025, r-.024), (-.024, r-.024)], mat, 144, smooth=False, loop=True)
    for i in range(96):
        a = tau * i / 96
        radial = Vector((cos(a), sin(a), 0))
        # Bronze rollers behind the inner gear teeth.
        frame.rod(radial*1.554 - Z*.15, radial*1.554 + Z*.13, .043, "Burnt copper", 12)
        frame.bolt(radial*1.554 + Z*.13, Z, .021, "Rim")
        if i % 16 not in (13, 14):
            frame.arc((0, 0, .06), 1.375, 1.505, a-.018, a+.018, .17,
                      "Patina" if i % 3 else "Zinc", 2, .019)
    frame.finish("Split bearing - races, rollers and teeth")

    for i in range(48):
        a = tau * i / 48
        c = cos(a)
        mat = "Enamel" if i % 6 else "Rim"
        frame.arc((0, 0, .03), 1.945, 2, a-.061, a+.061, .41, mat, 4, .018)
        frame.arc((0, 0, .229), 1.692, 1.962, a-.061, a+.061, .066,
                  "Patina" if i % 4 else "Armour", 4, .012)
        for radius in (1.721, 1.933):
            p = Vector((c, sin(a), 0))*radius + Z*.262
            frame.bolt(p, Z, .026, "Brass" if i % 4 else "Nickel")
        if c < .19:
            for t in (a-.032, a, a+.032):
                frame.arc((0, 0, .263), 1.77, 1.89, t-.007, t+.007, .01, "Gasket", 1)
    frame.finish("Forty-eight keyed rim shoes")
    for i in range(19):
        a = radians(-72 + 8*i)
        frame.arc((0, 0, .266), 1.747, 1.910, a-.063, a+.063, .048, "Gasket", 6, .011)
        frame.arc((0, 0, .290), 1.773, 1.875, a-.058, a+.058, .020, f"Arc {i:02}", 6, .006)
        frame.arc((0, 0, .293), 1.885, 1.898, a-.050, a+.016, .013, "Nickel", 4)
    for a in (2.08, pi, 4.21):
        frame.arc((0, 0, .270), 1.81, 1.85, a-.056, a+.056, .018, "Warm slot", 5)
    frame.finish("Cyan arc - nineteen diffusers")
    # The second ring runs inside the exposed bearing race. Leave a service
    # break above the lower saddle and a dark sector over the counterweight.
    for i in range(14):
        a = radians(-107+16*i)
        if i not in (1, 9):
            frame.arc((0, 0, .194), 1.478, 1.543, a-.128, a+.128, .046, "Gasket", 9, .009)
            frame.arc((0, 0, .219), 1.490, 1.533, a-.117, a+.117, .018, "Pilot", 9)
        for s in (-1, 1):
            t = a+s*.087
            frame.bolt((1.58*cos(t), 1.58*sin(t), .168), Z, .021, "Patina")
    for i in range(-14, 16):
        a = (i+.5)*tau/48
        direction = Vector((cos(a), sin(a), 0))
        rot = Matrix.Rotation(a, 3, 'Z')
        frame.box(direction*1.967+Z*.216, (.159, .067, .107), "Armour", .014, rot, .012)
        frame.box(direction*1.98+Z*.274, (.108 if i % 3 else .141, .032, .016),
                  "Ice" if i % 5 else "Beacon", .008, rot)
    frame.finish("Indigo race lighting and key markers")
    for t in (-.97, -.32, .49, 1.18, 1.87):
        radial = Vector((cos(t), sin(t), 0))
        tangent = Z.cross(radial)
        # Loop from the stationary field to the visible crown. Retain the
        # clearance of the blades and leave the spindle unlit.
        for j in (-1, 1):
            wheel_feed = [radial*r + tangent*j*.044 + Z*z for r, z in
                          [(1.46, -.74), (1.54, -.48), (1.88, -.39), (2.18, -.31),
                           (2.19, -.05), (2.026, .08)]]
            frame.pipe(wheel_feed, .031, "Burnt copper" if j == 1 else "Rim", 12, .14)
        frame.box(radial*2.177-Z*.123, (.095, .157, .105), "Zinc", .016,
                  Matrix.Rotation(t, 3, 'Z'), .014)
    frame.finish("Paired winding returns")
    # The castellated shoulders, service screws and feed tails catch glancing
    # reflections at the outside edge. Leave the front diffuser uninterrupted.
    for i in range(24):
        a = i*tau/24
        radial = Vector((cos(a), sin(a), 0))
        tangent = Z.cross(radial)
        turn = Matrix.Rotation(a, 3, 'Z')
        frame.box(radial*1.993, (.073, .19, .33), "Indigo steel", .023, turn, .013)
        for dz in (-.092, .092):
            seat = radial*2.024 + Z*dz
            frame.lathe(seat, radial, [(0, .059), (.018, .059), (.029, .041)], "Rim", 14)
            frame.bolt(seat+radial*.029, radial, .033, "Burnt copper")
        tail = [radial*2.011 - .12*tangent + .12*Z, radial*2.032 - .12*tangent - .15*Z,
                radial*2.10 - .16*tangent - .26*Z, radial*1.90 - .19*tangent - .39*Z,
                radial*1.48 - .19*tangent - .40*Z, radial*1.37 - .19*tangent - .96*Z]
        frame.pipe(tail, .022, "Burnt copper" if i % 3 else "Patina", 12, .11)
        for j in range(4):
            angle = a-.046+.028*j
            frame.arc((0, 0, .247), 1.646, 1.678, angle-.006, angle+.006,
                      .016, "Zinc" if j else "Brass", 2, .004)
    frame.finish("Rear feed tails and external tensioners")

    # The lower saddles carry the stationary housing. The motor and its
    # coaxial cooling fins sit behind the moving vane envelope.
    for sign in (-1, 1):
        frame.box((sign*1.32, -1.99, -.08), (.90, .23, 1.08), "Indigo steel", .065, bevel=.023)
        frame.beam((sign*1.43, -1.98, -.08), (sign*1.15, -1.39, -.08),
                   .64, .46, "Patina", .075)
        for x in (.99, 1.64):
            for z in (-.51, .36):
                frame.bolt((sign*x, -1.875, z), Y, .053)
    frame.lathe((0, 0, 0), Z, [(-1.6, 1.65), (-1.01, 1.56), (-.87, 1.25),
                              (-.73, 1.25), (-.71, .82), (-.65, .54)],
                ["Indigo steel", "Patina", "Armour", "Gasket", "Zinc"], 96, smooth=False)
    for i in range(44):
        a = tau*i/44
        frame.arc((0, 0, -.69), .63, 1.21, a-.02, a+.02, .087, "Enamel", 2, .02)
    frame.finish("Trunnions and ribbed motor shroud")

    rotor = Part("02 - Runner [3]", WHEEL, actor=3)
    rotor.lathe((0, 0, 0), Z, [(-.75, .29), (-.32, .29), (-.28, .40), (.04, .40),
                              (.09, .35), (.09, .27), (.13, .27), (.17, .21)],
                ["Zinc", "Rim", "Enamel", "Rim", "Gasket", "Brass", "Burnt copper"], 72, smooth=False)
    rotor.arc((0, 0, .12), .27, .38, -.75, 1.15, .10, "Burnt copper", 28, .018)
    for i in range(12):
        a = i*tau/12
        rotor.bolt((.17*cos(a), .17*sin(a), .17), Z)
    rotor.finish("Eccentric counterweight and hub")
    for i in range(7):
        foil, edge = [], []
        for j in range(24):
            t = j/23
            a = tau*i/7 + .41*t**1.4
            radial = Vector((cos(a), sin(a), 0))
            tangent = Z.cross(radial)
            base = radial*(.35 + .95*t) - Z*(.09 + .10*t)
            width = .18 + .32*t + .05*sin(pi*t)
            twist = -.72 + .40*t
            chord = tangent*cos(twist) + Z*sin(twist)
            normal = radial.cross(chord)
            # A cambered closed foil with a separate leading-edge wear strip.
            foil.append([base + chord*(u*width) + normal*(v + .06*(1-4*u*u))
                         for u, v in chamfer(1, .057, .022)])
            edge.append(base - chord*(.5*width))
        rotor.loft(foil, "Patina" if i % 2 else "Enamel")
        rotor.pipe(edge, .022, "Nickel", 12)
        for k in (4, 5):
            rib = [ring[k] for ring in foil]
            rotor.pipe(rib, .011, "Zinc", 8)
        for j in (2, 6, 11, 17, 21):
            rotor.bolt(foil[j][5], Z, .017, "Brass")
        rotor.finish(f"Cambered vane {i+1}")


def ram_tower():
    p = Part("03 - Hydraulic tower", (6.12, 0, -.65))
    p.box((0, .235, 0), (2.34, .29, 1.82), "Indigo steel", .085, bevel=.04)
    p.box((0, .45, -.06), (2.23, .17, 1.57), "Rim", .043, bevel=.022)
    for x, width, top, depth, mat in [(-.85, .48, 5.48, .92, "Mulberry"),
                                     (-.20, .74, 6.4, .74, "Aubergine"),
                                     (.68, .85, 5.96, 1.11, "Lacquer")]:
        p.box((x, (top+.43)/2, -.22), (width, top-.43, depth), mat, .11, bevel=.045)
        for i in range(5):
            y = .50 + (i+.5)*(top-.55)/5
            p.box((x, y, depth/2-.203), (width-.059, (top-.55)/5-.055, .089), mat,
                  .052, bevel=.012)
            for s in (-1, 1):
                p.bolt((x+s*(width/2-.098), y+.31, depth/2-.1585), Z, .021, "Zinc")
    for side in (-1, 1):
        for z in (-.64, .60):
            p.beam((side*1.02, .46, z), (side*.52, 1.75, z), .19, .14, "Lacquer", .037)
        for j in range(8):
            p.bolt((side*1.05, .38, -.70+j*.20), Y, .038)
    p.finish("Stepped housings and gussets")
    for x, z, radius, top in [(-.33, .54, .217, 5.89), (.48, .61, .132, 5.46)]:
        p.lathe((x, 0, z), Y, [(.43, radius), (.73, radius), (.82, 1.12*radius),
                                (2.25, 1.12*radius), (2.31, radius), (2.35, .64*radius),
                                (top-.33, .64*radius), (top-.21, radius), (top, radius)],
                ["Zinc", "Rim", "Lacquer", "Burnt copper", "Gasket", "Nickel", "Zinc", "Lacquer"],
                48, smooth=False)
        for y in (.74, .91, 1.93, 2.19, 2.30, top-.14):
            r = radius+.055
            p.lathe((x, y, z), Y, [(-.057, r-.022), (-.032, r), (.032, r), (.057, r-.022)],
                    ["Rim", "Burnt copper", "Rim"], 36, smooth=False)
            for i in range(6):
                a = tau*i/6
                normal = Vector((cos(a), 0, sin(a)))
                p.bolt(Vector((x, y, z)) + normal*r, normal, .025, "Brass")
        p.box((x, top-.07, .19), (.46, .25, .92), "Lacquer", .064, bevel=.022)
    for i in range(4):
        x = .765 + i*.084
        p.pipe([(x, .44, 0), (x, .79+i*.19, 0), (x, .79+i*.19, .76),
                (x, 4.8-i*.24, .76), (x, 4.8-i*.24, -.24)], .035,
               ("Rim", "Gasket", "Burnt copper", "Gasket")[i], 16, .19)
    for y in (1.58, 2.61, 3.81):
        p.box((.898, y, .69), (.48, .083, .27), "Zinc", .02, bevel=.014)
    p.finish("Telescoping cylinders, collars and return lines")

    for x, lo, hi, w in [(-1.055, .63, 5.13, .046), (-.966, 1.08, 5.37, .021)]:
        p.box((x, (lo+hi)/2, .391), (w+.045, hi-lo+.04, .20), "Gasket", .016)
        p.box((x, (lo+hi)/2, .494), (w, hi-lo, .012), "Scarlet", .005)
    p.box((-.747, 2.58, .379), (.32, 3.74, .11), "Gasket", .048)
    tilt = Matrix.Rotation(-.38, 3, 'X')
    for i in range(19):
        y = 4.31 - i*.193
        p.box((-.744, y, .501), (.31, .073, .286), "Lacquer", .024, tilt, .012)
        p.box((-.744, y+.053, .636), (.275, .043, .022), f"Fin {i:02}", .011, tilt)
        p.bolt((-.895, y, .51), -X, .021, "Burnt copper")
    p.finish("Vermilion slots and nineteen active vanes")

    for x in (.07, .61):
        p.pipe([(x, .68, .54), (x, .68, 1.66), (x, 5.13, 1.66),
                (x, 5.13, .73)], .038, "Rim", 16, .19)
        for y in (1.2, 3.48, 4.83):
            p.beam((x, y, 1.66), (x, y-.27, .74), .077, .065, "Zinc", .012)
    for j in range(15):
        y = .87+.28*j
        p.rod((.07, y, 1.66), (.61, y, 1.66), .031, "Burnt copper")
        for x in (.07, .61):
            p.bolt((x, y, 1.69), Z, .027)
    for y in (2.55, 3.54, 4.53):
        p.pipe([(.34+.40*cos(i*pi/18), y, 1.55+.36*sin(i*pi/18)) for i in range(19)],
               .029, "Lacquer", 12)
    p.finish("Service ladder and hoops")
    # Test manifold on the exposed inner cheek. These valves can still be
    # read in silhouette where the tower is cropped by a long lens.
    for j, y in enumerate((.86, 2.48, 4.26)):
        center = Vector((-1.197, y, -.20))
        p.box(center+X*.082, (.17, .54, .59), "Mulberry", .05, bevel=.026)
        p.lathe(center, -X, [(-.015, .24), (.049, .24), (.067, .21),
                              (.078, .12), (.173, .12), (.207, .071), (.30, .071)],
                ["Armour", "Rim", "Zinc", "Burnt copper", "Nickel", "Lacquer"], 36, smooth=False)
        hub = center-X*.282
        p.lathe(hub, X, [(-.03, .263), (-.014, .277), (.014, .277), (.03, .263),
                         (.03, .235), (.014, .223), (-.014, .223), (-.03, .235)],
                "Lacquer", 48, smooth=False, loop=True)
        for i in range(8):
            angle = (i+.48*j)*pi/4
            radial = Y*cos(angle)+Z*sin(angle)
            p.bolt(center-X*.078+radial*.184, -X, .021)
            if i % 2 == 0:
                p.rod(hub, hub+radial*.241, .019, "Burnt copper")
        p.bolt(hub-X*.021, -X, .046, "Brass")
        for sign in (-1, 1):
            bend = center+Y*sign*.36
            p.pipe([center+Y*sign*.16, bend, bend-Z*.58,
                    bend-Z*.58+Y*sign*.26, bend-Z*.58+Y*sign*.26+X*.64],
                   .048, "Rim", 16, .135)
    p.finish("Manual bypass valves and pressure taps")
    for side in (-1, 1):
        for j in range(3):
            x = side*(.166+j*.04)
            path = [(x, 2.12, .65), (x, 2.48, .85+j*.06), (x-.10, 2.91, .91+j*.06),
                    (x-.10, 3.18+.04*j, .91+j*.06), (x+.092, 3.41+.11*j, .78),
                    (x+.092, 3.41+.11*j, .12)]
            p.pipe(path, .018, ("Gasket", "Burnt copper", "Gasket")[j], 10, .19)
            for y in (2.11, 2.22):
                p.rod((x, y, .66), (x, y+.049, .696), .026, "Brass", 10)
    for i in range(19):
        y = 4.31 - i*.193
        for x in (-.882, -.607):
            p.rod((x, y, .479), (x, y+.06, .62), .014, "Rim", 10)
            p.bolt((x, y+.056, .630), Z, .012)
        p.beam((-.91, y-.066, .511), (-.575, y-.066, .511), .032, .023, "Burnt copper")
    p.finish("Control hoses and fin pivots")
    # Two folded light guides follow separate hydraulic lines. Their lower
    # shoulders frame the valves, leaving the broad lacquered faces dark.
    for path, lamp in [
            ([(.855, .83, .882), (.855, 3.95, .882), (.732, 4.12, .882),
              (.732, 5.46, .882), (.732, 5.61, .251)], "Rose"),
            ([(1.032, 1.29, .874), (1.032, 2.54, .874), (.95, 2.78, .874),
              (.95, 3.41, .874), (.95, 3.54, .32)], "Beacon")]:
        p.pipe([(x, y, z-.04) for x, y, z in path], .043, "Gasket", 10, .091, 4)
        p.pipe(path, .023, lamp, 10, .091, 4)
        for x, y, z in path[1:-1]:
            p.box((x, y, z-.071), (.15, .042, .147), "Zinc", .012, bevel=.008)
    for j in range(3):
        y = .86+j*1.7
        p.box((.34, y-.071, 1.24), (.74, .093, .956), "Indigo steel", .029, bevel=.012)
        p.box((.34, y-.113, 1.706), (.662, .039, .054), "Beacon", .011)
        for x in (.012, .669):
            p.beam((x, y-.09, 1.6), (x, y-.49, .75), .065, .076, "Rim", .011)
        for i in range(7):
            p.box((.34, y-.026, .95+.098*i), (.658, .014, .043), "Zinc")
    for j, y in enumerate((.86, 2.48, 4.26)):
        for i in range(4):
            a = (i+.5)*pi/2 + .33*j
            points = [(-1.516, y+.25*sin(t), -.2+.25*cos(t))
                      for t in (a-.56+.112*k for k in range(11))]
            p.pipe(points, .017, "Rose" if i % 2 else "Beacon", 8)
    for y in (.91, 1.93, 2.30, 5.75):
        p.lathe((-.33, y, .54), Y, [(-.011, .278), (.011, .278), (.011, .27), (-.011, .27)],
                "Orchid", 32, smooth=False, loop=True)
    p.finish("Ram guide lights, platforms and valve sectors")


def canal():
    p = Part("04 - Floodway")
    # A single quad so that even a long-lens portrait camera sees no water seams.
    p.face(p.points([(-3.20, 0, 136), (3.20, 0, 136), (3.20, 0, -32), (-3.20, 0, -32)]), "Canal")
    p.finish("Continuous water film")
    for side in (-1, 1):
        # Deck and sill travel the length of the camera track. In the distance
        # leave the edge unlit so that the seams converge into the tunnel.
        p.box((side*6.74, -.16, 52), (7.08, .34, 168), "Concrete")
        p.box((side*6.91, .047, 52), (5.90, .074, 168), "Concrete")
        for z, length in [(-19, 26), (75, 122)]:
            p.box((side*3.58, .055, z), (.76, .09, length), "Deck", .021)
            p.box((side*3.26, .105, z), (.10, .030, length), "Zinc", .005)
        p.box((side*3.42, .026, 4), (.20, .027, 20), "Gasket")
        p.box((side*3.68, .051, 4), (.46, .073, 20), "Deck", .013)
        p.finish("West embankment" if side < 0 else "East embankment")
        for i in range(20):
            z = i - 5.5
            p.box((side*3.26, .067, z), (.12, .106, .978), "Deck", .019, bevel=.009)
            length = (.72, .21, .21)[i % 3]
            p.box((side*3.227, .090, z), (.060, .038, length+.066), "Gasket", .007)
            # Recessed light directed toward the river, with a thinner top lip.
            coat = ("Gutter" if side < 0 else "Scarlet") if i % 3 == 0 else "Pilot"
            p.box((side*3.197, .089, z), (.009, .022, length), coat)
            p.box((side*3.234, .120, z), (.019, .004, length*.72), coat)
            p.box((side*3.516, .065, z), (.033, .078, .994), "Rim", .007)
            # Separate diagonal slats with actual open gaps onto the drain pan.
            for j in range(16):
                pos = z-.466 + j/16
                p.beam((side*3.317, .085, pos-.038), (side*3.502, .085, pos+.038),
                       .033, .028, "Zinc" if j % 4 else "Rim", .004)
            for j in range(3):
                pos = z-.33+.33*j
                p.box((side*3.741, .094, pos), (.41, .013, .313), "Deck", .005)
                for k in range(6):
                    p.box((side*3.741, .101, pos-.12+.048*k), (.249, .0025, .016), "Gasket")
            for dx in (3.57, 3.91):
                for dz in (-.445, .445):
                    p.bolt((side*dx, .10, z+dz), Y, .016)
            # Skewed expansion joint and separate nosing between dry panels.
            for dz in (-.016, .016):
                p.beam((side*3.95, .090, z-.47+dz), (side*4.95, .090, z-.11+dz),
                       .017, .010, "Gasket" if dz < 0 else "Zinc")
        p.finish("Scuppers - cast grating and embedded lights")
        # The low blades of light face back against the stream. Nothing
        # rises above the 122 mm sill on the river side of the grating.
        for i in range(16):
            z = i-3.6
            if i % 5 == 1:
                continue
            lamp = ("Ice", "Pilot", "Gutter") if side < 0 else ("Rose", "Orchid", "Scarlet")
            for k in range(3):
                dz = z+k*.137
                a = (side*3.57, .111, dz)
                b = (side*(3.87-.045*k), .111, dz-.171)
                p.beam(a, b, .089, .019, "Gasket", .005)
                p.beam(Vector(a)+Y*.014, Vector(b)+Y*.014, .049, .015, lamp[(k+i) % 3], .004)
            if i % 3:
                p.box((side*3.983, .127, z+.61), (.045, .085, .434), "Armour", .014)
                p.box((side*3.956, .132, z+.61), (.012, .044, .382), lamp[(i+1) % 3])
        p.finish("Retrograde deck chevrons and sill lights")
        # The service strip nearest the camera has flush hinged hatches.
        # Recessed pulls and a pair of exposed pipes run along the wet edge.
        for i in range(11):
            z = i-2.15
            p.box((side*4.28, .094, z), (.49, .022, .486), "Deck", .008, bevel=.004)
            p.box((side*4.29, .105, z), (.32, .012, .34), "Indigo steel", .005)
            p.pipe([(side*4.29, .105, z-.11), (side*4.29, .145, z-.11),
                    (side*4.29, .145, z+.11), (side*4.29, .105, z+.11)], .013,
                   "Rim", 10, .034, 4)
            for dz in (-.16, .16):
                p.rod((side*4.047, .118, z+dz-.06), (side*4.047, .118, z+dz+.06),
                      .025, "Burnt copper", 12)
                p.bolt((side*4.483, .104, z+dz), Y, .019, "Brass")
            for j in range(2):
                x = side*(4.563+.102*j)
                p.rod((x, .127, z-.50), (x, .127, z+.50), .037,
                      "Zinc" if j else "Burnt copper")
                p.lathe((x, .127, z), Z, [(-.048, .037), (-.035, .046),
                                        (.035, .046), (.048, .037)], "Rim", 12)
            p.box((side*4.612, .163, z), (.274, .026, .063), "Indigo steel", .009)
        p.finish("Flush inspection hatches and cooling lines")
        x, z = (-3.60, 3.50) if side < 0 else (3.80, 2.35)
        p.lathe((x, 0, z), Y, [(.092, .128), (.142, .128), (.15, .109), (.18, .105),
                               (.18, .082), (.109, .082)],
                ["Indigo steel", "Rim", "Burnt copper", "Brass", "Gasket", "Zinc"],
                40, smooth=False, loop=True)
        for j in range(8):
            a = tau*j/8
            p.bolt((x+.116*cos(a), .144, z+.116*sin(a)), Y, .011)
        for j in range(-3, 4):
            p.rod((x+.02*j, .152, z-.08), (x+.02*j, .152, z+.08), .005, "Zinc", 8)
        p.lathe((x, .166, z), Y, [(-.009, .111), (.009, .111), (.009, .102), (-.009, .102)],
                "Beacon", 36, smooth=False, loop=True)
        p.finish("Steam vent")


def gallery(side):
    p = Part("05 - West works" if side < 0 else "06 - East works")
    roof = 2.56 if side < 0 else 3.22
    upper, lower = ("Gutter", "Pilot") if side < 0 else ("Scarlet", "Orchid")
    x = side*5.24
    # XZ [-7.80,-4.92] or [4.92,7.80] x [1.25,8.75].
    p.box((side*6.36, roof-.055, 5), (2.88, .11, 7.50), "Armour", .023)
    p.box((side*4.966, roof-.087, 5), (.092, .061, 7.50), "Rim", .013)
    p.box((side*6.53, .101, 5), (3.23, .035, 7.50), "Deck")
    for i in range(6):
        z = 1.39 + i*1.446
        p.box((x, (roof-.12)/2, z), (.14, roof-.12, .17), "Indigo steel", .018)
        p.box((x, .22, z), (.32, .22, .38), "Zinc", .034, bevel=.019)
        p.beam((x, roof-.63, z), (side*6.37, roof-.13, z), .10, .10, "Zinc", .016)
        p.beam((side*4.99, roof-.18, z), (side*7.69, roof-.18, z), .126, .136, "Rim", .015)
        if i < 5:
            for j in range(5):
                p.beam((side*5.43, roof-.149, z+.27*j), (side*7.70, roof-.149, z+.27*j),
                       .06, .024, "Patina")
            if i != (3 if side < 0 else 2):
                # Inboard-facing eave channels. An occasional vertical return
                # leads the eye from the roof to the guardrail and its reflection.
                p.box((side*4.914, roof-.045, z+.71), (.033, .051, 1.349), upper, .009)
                p.box((side*4.968, roof-.18, z+.71), (.15, .114, 1.405), "Indigo steel", .018)
                p.box((side*4.891, roof-.181, z+.71), (.03, .036, .935), lower, .007)
                for dz in (.155, 1.17):
                    p.box((side*4.89, roof-.18, z+dz), (.04, .041, .112), "Ice" if side < 0 else "Beacon")
                p.box((side*5.199, .942, z+.71), (.032, .035, 1.17), upper, .009)
                p.box((side*5.201, .489, z+.45), (.037, .022, .62), lower, .006)
                p.box((side*5.204, .934, z+.094), (.14, .146, .107), "Patina", .024, bevel=.015)
                if i % 2 == 0:
                    path = [(side*4.921, roof-.16, z+.068), (side*5.15, roof-.31, z+.068),
                            (side*5.15, 1.27, z+.068), (side*5.15, 1.03, z+.27)]
                    p.pipe(path, .028, lower, 10, .107)
            for dz in (0, .076, .152):
                p.box((side*4.935, roof-.102, z+dz), (.147, .224, .035), "Rim", .012)
            p.box((side*5.073, .20, z), (.023, .056, .29), "Beacon", .007)
            p.box((side*5.141, .65, z), (.059, .247, .125), "Gasket", .016)
            p.box((side*5.109, .65, z), (.019, .183, .054), upper, .006)
        for dx in (-.107, .107):
            for dz in (-.132, .132):
                p.bolt((x+dx, .33, z+dz), Y)
    for y in (.49, .945):
        p.pipe([(x, y-.25, 1.34), (x, y, 1.34), (x, y, 8.66), (x, y-.25, 8.66)],
               .037, "Rim", 12, .11)
    p.finish("Maintenance canopy, knee braces and guardrails")
    for i in range(4):
        z = 2.05 + i*1.68
        h = roof-.77 + .13*sin(i*2)
        p.box((side*6.3, h/2+.1, z), (1.02, h, 1.56), "Armour", .075, bevel=.035)
        p.box((side*5.78, h/2+.1, z), (.09, h-.19, 1.23), "Indigo steel", .036)
        for k in range(12):
            p.box((side*5.72, .31+.041*k, z), (.05, .021, .93), "Zinc", .007)
        for j in range(3):
            p.box((side*5.724, h-.08, z+.074*j), (.04, .045, .034),
                  "Amber" if j == 1 else "Gasket")
        for j in range(2):
            cable(p, (side*4.884, roof-.09, z-.69), (side*4.891, roof-.10, z+.86),
                  .27+.14*j+.03*i, .017+.007*j, ("Gasket", "Burnt copper")[j])
    p.finish("Switch cabinets and service loops")

    # Keep tall services outboard of x=4.85. The pipes dive behind the
    # machine, with their elbows and unions visible through the side gap.
    for i, (mat, r) in enumerate([("Zinc", .135), ("Burnt copper", .088),
                                  ("Patina", .104), ("Rim", .057)]):
        y = .34 + .32*i
        x = side*(5.50 + .022*i)
        end_z = -4.56 - i*.37
        p.pipe([(side*7.2, y, 9.8), (x, y, 8.73), (x, y, 1.18),
                (side*8.31, y, .86), (side*8.31, y, end_z), (side*4.71, y, end_z),
                (side*4.71, y+1.56, end_z), (side*9.03, y+1.56, end_z)], r, mat, 18, .32)
        for z in (1.81, 3.74, 5.96, 8.12):
            p.lathe((x, y, z), Z, [(-.084, r), (-.054, r+.038), (.054, r+.038), (.084, r)],
                    ["Rim", "Armour", "Rim"], 16, smooth=False)
            for angle in range(4):
                a = pi*angle/2 + .36
                normal = Vector((cos(a), sin(a), 0))
                p.bolt(Vector((x, y, z)) + normal*(r+.035), normal, .021)
    p.finish("Flanged supply and return mains")
    # Overhead cable ladder. Keep the large loops distinct from the thin
    # catenaries over the bridge to give a scale cue at wide angles.
    for j in range(5):
        x = side*(5.52+.095*j)
        p.pipe([(x, roof-.38, 8.68), (x, roof-.38, 1.19), (x, roof-.34, .53),
                (x+side*.45, roof-.82, .53), (x+side*.45, .42, .53)],
               .032, ("Patina", "Gasket", "Burnt copper", "Gasket", "Gasket")[j],
               12, .26)
    for j in range(18):
        z = 1.42+.42*j
        p.box((side*5.713, roof-.439, z), (.58, .054, .069), "Zinc", .016)
        for dx in (5.462, 5.96):
            p.rod((side*dx, roof-.44, z), (side*dx, roof-.105, z), .021, "Rim", 8)
            p.bolt((side*dx, roof-.466, z), -Y, .027)
    p.finish("Ceiling cable tray")
    # A perforated fan guard and guide vanes on the end of the first
    # compressor. Its louvres stay fixed; only the floodgate impeller spins.
    for j in range(3):
        center = Vector((side*5.68, roof-.91, 2.15+j*1.68))
        p.lathe(center, -X*side, [(-.09, .398), (.011, .398), (.055, .351), (.055, .303),
                                   (.031, .285), (-.081, .285)],
                ["Armour", "Patina", "Rim", "Burnt copper", "Gasket", "Armour"], 48, smooth=False, loop=True)
        for i in range(12):
            a = tau*i/12
            radial = Z*cos(a) + Y*sin(a)
            p.bolt(center-X*side*.052+radial*.334, -X*side, .018)
            p.beam(center-X*side*.041, center+radial*.312-X*side*.041,
                   .017, .018, "Zinc")
        p.rod(center+X*side*.07, center-X*side*.079, .076, "Armour", 20)
        for i in range(7):
            z = (i-3)*.072
            h = 2*(.295**2-z**2)**.5
            p.box(center+X*side*.021+Z*z, (.072, h, .043),
                  "Indigo steel", .014, Matrix.Rotation(.38, 3, 'Y'))
        for radius in (.12, .18, .24):
            p.lathe(center, -X*side, [(.048, radius+.006), (.058, radius+.006),
                                      (.058, radius-.006), (.048, radius-.006)],
                    "Rim", 36, smooth=False, loop=True)
        for q in range(3):
            a = q*tau/3 + j*.41
            p.pipe([center-X*side*.066 + .295*(Z*cos(t)+Y*sin(t))
                    for t in (a+.089*n for n in range(17))],
                   .015, "Beacon" if q == 2 else upper, 8)
        p.box((side*5.687, .627, 2.05+j*1.68), (.043, .029, .675), "Warm slot")
    p.finish("Guarded compressor intakes")
    # A thin feed runs in front of the horizontal pipe joints, but behind
    # the rail. The mechanical collars periodically occlude the guide.
    for i, (height, color) in enumerate(((.327, lower), (.961, upper), (1.284, "Warm slot"))):
        x = side*(5.363+.053*i)
        for j in range(3):
            z = 1.53+2.27*j
            p.rod((x, height, z), (x, height, z+1.84-.117*i), .016, color, 8)
            p.lathe((x, height, z), Z, [(-.052, .043), (.014, .043), (.031, .019)],
                    "Zinc", 12, smooth=False)
        for y in (height, height+1.56):
            p.rod((side*8.26, y, -4.42-.37*i), (side*5.98, y, -4.42-.37*i), .022, color, 10)
            for mount in (6.06, 6.81, 7.94):
                p.box((side*mount, y, -4.47-.37*i), (.093, .129, .164), "Zinc", .016)
    p.finish("Pipeline marker tubes")


def spectrum_arch():
    """Suspended power distribution cassettes on the leading arch."""
    p = Part("13 - Spectrum gantry")
    face_z = -6.25

    def cassette(x, top, width, labels, rim):
        y = top-.29
        p.box((x, y, face_z-.107), (width+.079, .685, .164), "Armour", .041, bevel=.014)
        p.box((x, y, face_z-.025), (width+.046, .626, .041), "Gasket", .018)
        for row, label in enumerate(labels):
            p.lens((x, top-.53+.12*row, face_z), width, .10, label)
        for s in (-1, 1):
            # Metal lips sit just below the light surface to keep the bottom
            # cell visible from the lowest point of the moving camera.
            sx = x+s*(width/2+.021)
            p.box((sx, y, face_z-.024), (.022, .556, .044), rim, .007)
            p.box((x, y+s*.318, face_z-.023), (width+.011, .026, .029), rim, .009)
            p.bolt((sx-s*.018, y+s*.318, face_z-.007), Z, .013, "Nickel")
        # Alternate high and low mounting lugs. The truss follows the real
        # portal, while the illuminated rows describe a shallower parabola.
        back_y = 1.03 + 4.39*(1-(x/7.83)**2)**.41
        for s in (-1, 1):
            pivot = (x+s*.073, y+.203*s, face_z-.183)
            socket = (x+s*.073, back_y+s*.10, -7.13)
            p.beam(pivot, socket, .061, .077, "Zinc", .013)
            p.box(socket, (.126, .212, .21), "Patina", .027, bevel=.018)
        p.pipe([(x, y-.22, face_z-.13), (x, y-.22, -6.63), (x, y-.34, -6.81),
                (x, back_y-.18, -7.02)], .022, "Burnt copper", 10, .11, 4)

    for band in range(19):
        x = (band-9)*.51
        cassette(x, 5.06-.008*x*x, .39, [f"Arch {band:02}.{r}" for r in range(5)], "Zinc")
        p.finish(f"Frequency {band:02}")
    for group, x in enumerate((-5.57, -5.18, 5.18, 5.57)):
        cassette(x, 5.24-.02*x*x, .24, [f"Peak {group}.{r}" for r in range(5)], "Burnt copper")
    p.finish("Four shoulder peak meters")

    p.box((0, 5.286, face_z-.112), (2.29, .184, .197), "Indigo steel", .056, bevel=.013)
    p.box((0, 5.286, face_z-.016), (2.16, .126, .024), "Gasket", .017)
    for k in range(7):
        p.lens(((k-3)*.31, 5.286, face_z), .256, .085, f"Power {k}")
    for side in (-1, 1):
        p.bolt((side*1.107, 5.286, face_z-.014), Z, .022)
        p.beam((side*.89, 5.286, face_z-.19), (side*.89, 5.392, -7.13), .12, .084, "Zinc")
    p.finish("Seven-cell power indicator")
    for offset, material in ((-.20, "Burnt copper"), (.175, "Zinc")):
        bus = []
        for i in range(-32, 33):
            x = i*.202
            y = 1.03 + 4.39*(1-(x/7.83)**2)**.41
            bus.append((x, y+offset, -7.007))
        p.pipe(bus, .048, material, 14)
        for i in range(2, 64, 4):
            center = Vector(bus[i])
            axis = Vector(bus[i+1])-Vector(bus[i-1])
            p.lathe(center, axis, [(-.063, .050), (-.045, .072), (.045, .072), (.063, .050)],
                    ["Rim", "Armour", "Rim"], 12, smooth=False)
    p.finish("Arched bus ducts and insulated couplers")


def spillway():
    p = Part("07 - Spillway vaults")
    # Broad superelliptic shoulders with a shallow crown, progressively
    # receding deeper into the floodway. No flat wall behind the type.
    for j, z in enumerate((-7.42, -15.36, -23.50)):
        crown = 5.42 - j*.17
        span = 7.83 + j*.21
        for offset, width, depth, mat in [(0, .35, .49, "Indigo steel"),
                                          (.28, .43, .08, "Zinc"),
                                          (.35, .21, .06, "Terrace")]:
            sections = []
            for i in range(65):
                t = pi*i/64
                pt = Vector((span*cos(t), 1.03+(crown-1.03)*sin(t)**.82, z+offset))
                normal = Vector((cos(t)/span, sin(t)/(crown-1.03), 0)).normalized()
                sections.append([pt + Z*u + normal*v for u, v in chamfer(depth, width, .018)])
            p.loft(sections, mat)
        for side in (-1, 1):
            p.box((side*span, .58, z), (1.07, 1.16, 1.52), "Concrete", .12, bevel=.034)
            p.beam((side*span, .86, z), (side*(span+.49), 5.02, z), .61, .71, "Armour", .14)
            # Side sectors recede in value as well as in scale. Keep the
            # rear crowns dark where they would cross the lyric silhouette.
            for k in range(4):
                angles = [.105+.129*k+.013*n for n in range(9)]
                rib = [(side*span*cos(t), 1.03+(crown-1.03)*sin(t)**.82, z+.39) for t in angles]
                p.pipe(rib, .038, ("Cold window", "Distant rib", "Fading rib")[j], 9)
            for k in range(3):
                y = 1.22+.78*k
                p.beam((side*(span+.12), y, z), (side*(span+.97), y+.31, z), .11, .13, "Patina")
                p.box((side*(span+.56), y+.16, z+.081), (.26, .05, .049), "Distant rib")
            for i in range(10):
                t = .21+.086*i
                pt = (side*span*cos(t), 1.03+(crown-1.03)*sin(t)**.82, z+.39)
                p.bolt(pt, Z, .047, "Patina")
        p.finish(f"Portal rib {j+1}")
    for side in (-1, 1):
        p.box((side*10.34, 2.69, -20), (3.36, 5.4, 26), "Terrace", .26)
        p.box((side*8.34, 2.36, -19.57), (1.54, .23, 24.50), "Armour", .047)
        for y in (2.92, 3.38):
            p.rod((side*7.73, y, -7.46), (side*7.73, y, -31.54), .037, "Zinc")
        for i in range(14):
            z = -7.63-1.79*i
            p.beam((side*7.73, 2.42, z), (side*7.73, 3.38, z), .061, .061, "Patina")
            p.beam((side*7.79, 2.25, z), (side*8.68, 1.28, z), .19, .16, "Indigo steel", .021)
            if i % 4 == 0:
                p.box((side*8.17, 2.19, z-.68), (.082, .043, .49), "Rim")
        # Varied cutwaters on the bend. Stagger their leading edges to
        # avoid a fence-like row, especially through the translation strip.
        for i in range(7):
            z = -10.16 - 3.61*i - side*.57
            x = side*(6.21 - .39*i) - .09*i
            h = .43 + (i*7 % 5)*.073
            p.box((x, h/2, z), (.86, h, 1.48), "Concrete", .118, bevel=.079)
            p.box((x, h, z), (.78, .075, 1.16), "Patina", .02)
    p.finish("Inspection level and staggered cutwaters")
    # The channel ends before the uneven foundations. Seal the bottom
    # of the sump so that grazing rays cannot see the sky under the city.
    p.box((0, -.24, -34.85), (18.87, .38, 6.7), "Indigo steel")
    p.box((0, .06, -32.28), (12.5, .39, .42), "Terrace", .09)
    # Deep, offset foundations hide the horizon under the flyover without
    # closing the daylight slit overhead. The bundled utilities turn left.
    for i in range(7):
        x = -12 + 4*i
        z = -35.70 + 2.21*sin(i*1.22)
        p.box((x, 3.8, z), (4.26, 7.65, 2.99), "Terrace" if i % 2 else "Indigo steel", .21)
        for dx in (-1.55, -.81, 1.76):
            p.box((x+dx, 3.84, z+1.6), (.18, 7.66, .41), "Indigo steel")
    p.box((0, 5.66, -22.49), (18.90, .44, 21.2), "Terrace", .077)
    for i in range(9):
        z = -13.47-i*2.22
        p.box((0, 5.19, z), (16.81, .58, .29), "Indigo steel", .06)
        for side in (-1, 1):
            p.beam((side*4.56, 5.17, z), (side*7.79, 3.44, z), .27, .18, "Armour")
    p.finish("Pump hall footings and soffit")
    for bank in (0, 1):
        for j in range(4):
            z = -18.02 - j*.63 - bank*5.02
            y = 3.93-bank*2.31-.067*j
            r = .225 if not j else .155
            x = 3.40 - j*.56
            p.pipe([(9.3, y, -12.34), (7.12, y, -12.34), (7.12, y, z),
                    (x, y, z), (x-1.33, y+.42, z-3.5), (-6.17, y+.42, z-6),
                    (-6.17, y+.42, -35)], r, ("Armour", "Zinc", "Indigo steel", "Patina")[j], 16, .95)
            for f in (.28, .74):
                center = Vector((x-1.33, y+.42, z-3.50)).lerp(Vector((-6.17, y+.42, z-6)), f)
                p.lathe(center, Vector((-4.84-x, 0, -2.50)), [(-.13, r), (-.09, r+.05),
                        (.09, r+.05), (.13, r)], "Patina", 16, smooth=False)
        p.finish(f"Rear manifold level {bank+1}")


def bridge():
    p = Part("08 - Skyrail", (0, 5.65, -12), TRACK)
    for lane in (-.46, .46):
        p.box((0, -.018, lane), (84, .21, .32), "Indigo steel", .027)
        p.box((0, .109, lane), (84, .055, .16), "Rim")
        p.box((0, -.41, lane), (84, .084, .17), "Armour")
    for i in range(84):
        x = i-41.5
        p.beam((x, -.158, -.672), (x, -.158, .672), .109, .088, "Zinc")
        for s in (-1, 1):
            p.beam((x-.50, -.122, s*.461), (x, -.418, s*.461), .075, .072, "Zinc")
            p.beam((x+.50, -.122, s*.461), (x, -.418, s*.461), .075, .072, "Zinc")
        if i % 4 == 1:
            # Tall ribs set just outside the vehicle clearance envelope.
            for s in (-1, 1):
                p.beam((x, -.22, s*.78), (x, 1.37, s*.91), .098, .119, "Patina", .019)
            p.beam((x, 1.37, -.97), (x, 1.37, .97), .142, .12, "Armour")
            if abs(x) > 7:
                p.box((x, -.131, .718), (.42, .039, .047), "Warm slot")
            p.box((x, 1.06, .914), (.144, .43, .117), "Armour", .031)
            p.lens((x, 1.06, .976), .056, .34, "Ice" if x < 0 else "Orchid")
        if 6.2 < abs(x) < 20:
            p.box((x, -.26, .594), (.95, .099, .073), "Armour", .017)
            p.lens((x, -.26, .636), .77 if i % 3 else .31, .048, "Pilot" if x < 0 else "Rose")
        for s in (-1, 1):
            p.beam((x-.27, -.426, s*.46), (x+.27, -.426, -s*.46), .049, .047, "Indigo steel")
    p.finish("Twin tracks and pierced truss")
    for s in (-1, 1):
        for x in (s*13.5, s*25.1):
            p.box((x, -3.36, 0), (1.62, 5.24, 2.77), "Terrace", .27, bevel=.097)
            for lane in (-1.0, 1.0):
                p.beam((x, -1.06, lane), (x+s*.78, 4.52, lane), .38, .38, "Armour", .061)
                for reach in (1.48, 2.69):
                    p.rod((x+s*.78, 4.26, lane), (x-s*reach, -.25, lane*.66), .048, "Zinc")
                p.beam((x, -1.45, lane), (x-s*1.44, -.24, lane*.63), .37, .36, "Indigo steel")
        # Hollow station mouths conceal the train at both ends of its run.
        for lane in (-1.70, 1.70):
            p.box((s*36.52, 1.85, lane), (12.80, 15.52, 1.27), "Terrace", .29)
        p.box((s*36.52, 3.72, 0), (12.80, 3.47, 3.52), "Armour", .24)
    for j in range(3):
        cable(p, (-12.24, 2.40+.31*j, -.39), (12.36, 2.01+.31*j, .10),
              .67+.15*j, .014+.004*j, segments=48)
    p.finish("Stay pairs and viaduct portals")


def monorail():
    p = Part("09 - Maglev [5]", TRAIN, TRACK, actor=5)
    for i in (-1, 0, 1):
        x = 3.54*i
        # Cross sections face +X. Taper the outer cab ends above the skirt.
        sections = []
        for station, w, h, lift in [(-1.71, .75, .59, -.06), (-1.57, .94, .78, 0),
                                    (-1.28, .99, .86, 0), (1.28, .99, .86, 0),
                                    (1.57, .94, .78, 0), (1.71, .75, .59, -.06)]:
            if station*i <= 0:
                w, h, lift = .99, .86, 0
            sections.append([(x+station, lift+y, z) for y, z in chamfer(h, w, .128)])
        p.loft(sections, ["Zinc", "Coach", "Coach", "Coach", "Zinc"])
        for s in (-1, 1):
            p.box((x, .052, s*.50), (2.56, .341, .025), "Glass", .061)
            p.box((x, -.217, s*.496), (2.54, .041, .014), "Lacquer")
            for j in range(7):
                pos = x+(j-3)*.35
                p.box((pos, .069, s*.518), (.269, .188, .023),
                      ("Warm slot", "Amber", "Glass", "Warm slot")[(i+j) % 4], .039)
                p.box((pos, .064, s*.531), (.017, .19, .011), "Zinc")
            for j in (-1, 1):
                pivot = x+.833*j
                p.box((pivot, -.412, s*.25), (.63, .119, .36), "Indigo steel", .042)
                p.box((pivot, -.438, s*.387), (.67, .103, .21), "Armour", .024, bevel=.012)
                for dx in (-.224, 0, .224):
                    p.bolt((pivot+dx, -.432, s*.488), Z*s, .023, "Rim")
                # Sliding door seams and a narrow sill below the glazing.
                p.box((x+1.044*j, -.157, s*.508), (.271, .031, .044), "Rim", .012)
                for dx in (-.15, .15):
                    p.box((x+1.044*j+dx, -.176, s*.506), (.012, .237, .018), "Gasket")
            for j in range(7):
                p.box((x-.284+.094*j, -.256, s*.498), (.046, .075, .016),
                      "Zinc", .006, Matrix.Rotation(-.31, 3, 'Z'))
            p.rod((x-1.23, .269, s*.505), (x+1.23, .269, s*.505), .014, "Rim", 8)
        for j in (-1, 1):
            p.box((x+j*.59, .433, 0), (.83, .082, .67), "Zinc", .031, bevel=.011)
            for k in range(8):
                p.box((x+j*.59-.323+k*.092, .48, 0), (.057, .028, .46), "Armour", .009)
        if i:
            p.box((x+i*1.71, .049, 0), (.034, .202, .612), "Glass", .013)
            for s in (-1, 1):
                p.box((x+i*1.72, -.17, s*.195), (.046, .068, .16), "Brake" if i < 0 else "Amber")
        if i < 1:
            for j in range(4):
                p.box((x+1.725+.03*j, 0, 0), (.022, .68, .81), "Gasket", .008)
        p.finish(f"Cabin {i+2}")


def skyline():
    rng = Random(4927)
    # The skyline steps down around the narrow slot of sky above the viaduct.
    towers = [(-26, -30, 19), (-18, -34, 17), (-11, -26, 9), (-7, -42, 12),
              (-22, -22, 16), (-13, -49, 24), (-30, -47, 26), (-17, -21, 11),
              (10, -36, 13), (16, -26, 8), (19, -41, 19), (26, -23, 15),
              (26, -34, 22), (12, -48, 21), (34, -48, 26), (9, -24, 7)]
    for i, (x, z, top) in enumerate(towers):
        p = Part("10 - Skyline", (x, 0, z))
        width = rng.uniform(3.94, 5.91)
        depth = rng.uniform(3.66, 5.31)
        wall = ("Terrace", "Indigo steel", "Aubergine")[i % 3]
        edge = ("Cold window", "Pilot", "Rose window", "Ice")[i % 4]
        cx, base = 0, 0
        for j, fraction in enumerate((.54, .88, 1)):
            end = top*fraction
            y = (base+end)/2
            p.box((cx, y, 0), (width, end-base, depth), wall, .18, bevel=.07)
            p.box((cx, end-.16, 0), (width+.23, .19, depth+.29), "Armour", .053)
            for k in range(5):
                pos = cx+(k-2)*width*.19
                p.box((pos, y, depth/2+.031), (.117, end-base-.08, .15),
                      "Armour" if k % 3 else "Zinc")
            for k in range(int((end-base)/.56)):
                at = base+.29+k*.56
                if at < 6.92 or rng.random() < .37:
                    continue
                for col in range(4):
                    pos = cx+(col-1.5)*width*.19
                    length = width*rng.uniform(.055, .143)
                    tint = rng.random()
                    coat = ("Glass" if tint < .59 else "Warm slot" if tint < .85
                            else "Cold window" if tint < .95 else "Rose window")
                    p.lens((pos, at, depth/2+.021), length, .111, coat, .015)
                    if (k+col) % 3 == 0:
                        p.box((pos, at-.112, depth/2+.048), (width*.16, .056, .23), "Armour")
            # A vertical lift shaft carries the roof accent through successive
            # setbacks. It stops above the bridge to protect the low horizon.
            sx = cx + (.439 if i % 2 else -.439)*width
            p.box((sx, y, depth/2+.136), (.39, end-base, .411), "Indigo steel", .062)
            start = max(6.94, base+.13)
            if end-start > .55:
                p.lens((sx, (start+end-.25)/2, depth/2+.347), .067, end-start-.25, edge)
                for k in range(int((end-start)/1.36)):
                    p.box((sx, start+.55+1.36*k, depth/2+.34), (.427, .139, .16), "Armour")
            if end > 7.58:
                # Stepped strips return around the corner, with dark breaks
                # between the mechanical floor and the residential windows.
                ex = cx-.39*width
                ez = depth/2+.168
                p.lens((ex+.159*width, end-.16, ez), .318*width, .065, edge)
                p.lens((cx+.193*width, end-.16, ez), .41*width, .065, edge)
                p.box((cx+.50*width+.12, end-.16, depth*.23), (.044, .073, depth*.49), edge)
                for k in range(4):
                    p.box((cx+width*(k-1.42)*.217, end+.24, depth*.426),
                          (.28, .46, .35), "Patina", .043)
            cx += rng.uniform(-.31, .31)
            base, width, depth = end, width*.78, depth*.81
        if i % 3:
            for k in range(2):
                p.rod((cx+.72*k, top-.32, 0), (cx+.72*k, top+1.28+k*.86, 0),
                      .062 if k else .085, "Zinc", 8)
            p.box((cx+.72, top+2.17, 0), (.086, .145, .086), "Brake")
        else:
            p.lathe((cx, top, 0), Y, [(0, .81), (.25, .77), (1.14, .49), (1.67, .54),
                                      (2.18, .68), (2.28, .68), (2.28, .59), (1.84, .53)],
                    "Armour", 20, smooth=False, loop=True)
            p.lathe((cx, top+2.21, 0), Y, [(-.04, .701), (.04, .701), (.04, .675), (-.04, .675)],
                    edge, 24, smooth=False, loop=True)
            for k in range(12):
                a = k*tau/12
                p.rod((cx+.775*cos(a), top+.13, .775*sin(a)),
                      (cx+.531*cos(a), top+1.17, .531*sin(a)), .039, "Zinc", 7)
        p.finish(f"Stepped block {i+1:02}")

    for side in (-1, 1):
        p = Part("10 - Skyline")
        for j in range(3):
            # Separate silhouettes behind the front row. Pairs of cold
            # obstruction lights break the occasional warm window group.
            x = side*(4.18+7.53*j)
            z = -47+3.02*j
            h = (12.28, 16.4, 13.84)[j] + side*.73
            p.box((x, h/2, z), (3.6, h, 3.22), "Terrace", .31, bevel=.08)
            p.box((x+.43, h+.36, z), (2.13, .826, 2.27), "Indigo steel", .19)
            p.box((x+.43, h+.62, z+1.14), (1.82, .091, .064), "Cold window")
            p.rod((x-.69, h, z), (x-.69, h+2.18, z), .068, "Zinc", 8)
            p.box((x-.69, h+2.18, z), (.14, .16, .14), "Rose window")
            for k in range(6):
                p.box((x+.63, h-.38-.39*k, z+1.63), (1.27, .092, .052),
                      "Warm slot" if k % 3 == 0 else "Glass")
        for level in range(2):
            h = 7.38 + 1.69*level
            z = -21.31-5.42*level
            p.box((side*14, h, z), (13.58, .942, 1.46), "Indigo steel", .082)
            for k in range(15):
                x = side*(7.73+.874*k)
                p.box((x, h, z+.747), (.076, 1.134, .174), "Rim")
                p.lens((x+side*.392, h+.21, z+.741), .64, .16,
                       "Cold window" if k % 5 == 0 else "Glass" if k % 3 else "Warm slot")
                p.beam((x, h-.46, z), (x, h-1.14, z), .084, .103, "Zinc")
                p.beam((x, h-1.14, z-.11), (x, h-1.14, z+.75), .084, .11, "Zinc")
            for lane in (0, 1):
                p.rod((side*7.45, h-.91, z+.21+.31*lane), (side*20.74, h-.91, z+.21+.31*lane),
                      .129, "Patina" if lane else "Zinc", 10)
        p.finish("Transfer galleries, hanging utilities and rear crowns")


def lyrics():
    p = Part("11 - Transparent lettering [6]", actor=6)
    for title, width, height, cy, cz, row, rows in [
            ("Lead", 8.4, 1.85, 1.85, 0, .5, 319),
            ("Translation", 7.4, .5, .585, .12, 320.5, 79)]:
        uv = []
        for i in range(33):
            u = i/32
            q = 2*u-1
            p.points([(q*width/2, cy+(.5-v)*height, cz-.32*q*q) for v in (0, 1)])
            uv.extend([((.5+1023*u)/1024, (row+rows*v)/560) for v in (0, 1)])
            if i:
                start = 2*i-2
                face = [start, start+1, start+3, start+2]
                p.face(face, "Lyric UV", True, [uv[index] for index in face])
        obj = p.finish(title)
        obj["Strip Width"] = width
        # Leave the guides selectable in Blender, but never render a blank panel.
        obj.display_type = 'WIRE'
        obj.hide_render = True


def inspection_rig():
    scene = bpy.context.scene
    group = bpy.data.collections.new("12 - Camera and spot lights")
    scene.collection.children.link(group)
    lens = bpy.data.cameras.new("55 mm - vertical fit")
    lens.sensor_fit = 'VERTICAL'
    lens.sensor_height, lens.lens = 24, 55
    lens.clip_start, lens.clip_end = .10, 200
    camera = bpy.data.objects.new("Tidegate", lens)
    group.objects.link(camera)
    camera.location = blender((0, .56, 4.40*55/12))
    camera.rotation_euler = (pi/2, 0, 0)
    scene.camera = camera
    scene.render.resolution_x, scene.render.resolution_y = 1920, 1080
    scene.world = bpy.data.worlds.new("Night")
    scene.world.color = linear("27234a")
    for pos, target, color, intensity, reach in SPOTS:
        light = bpy.data.lights.new("Service spot", 'SPOT')
        light.color = linear(color)
        light.energy = intensity * 4 * pi
        light.spot_size = 2*acos(.62)
        light.spot_blend = 1-acos(.90)/acos(.62)
        light.use_custom_distance = True
        light.cutoff_distance = reach
        obj = bpy.data.objects.new(light.name, light)
        group.objects.link(obj)
        obj.location = blender(pos)
        direction = Vector(blender(Vector(target)-Vector(pos)))
        obj.rotation_euler = direction.to_track_quat('-Z', 'Y').to_euler()


def pack_material(mat):
    def srgb(c):
        return round(255*(12.92*c if c <= .0031308 else 1.055*c**(1/2.4)-.055))

    kind = mat["MCH4 Material"]
    gain = round(16*mat["MCH4 Gain"])
    rgb = [srgb(c) for c in mat.diffuse_color[:3]]
    surface = (round(mat.roughness*15) << 4) | round(mat.metallic*15)
    band = mat["Spectrum Band"]
    return kind, gain, *rgb, surface, band+1, mat["Spectrum Meter"]


def export(path):
    vertex = Struct("<3f3h2H6B2H")
    vertices = bytearray()
    indices = array("I")
    counts = Counter()
    actors = []
    scene = bpy.context.scene
    objects = [ob for ob in scene.objects if ob.type == 'MESH']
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
            mat = materials[tri.material_index]
            phase = (mat[6]-1)/18 if mat[0] == 23 and mat[6] else 0
            for vi, loop in zip(tri.vertices, tri.loops):
                u, v = uv[loop].uv if uv else (phase, 0)
                if strip_width:
                    q = 2*mesh.vertices[vi].co.x/strip_width
                    normal = Vector((1.28*q/strip_width, 0, 1)).normalized()
                else:
                    normal = machi((normal_matrix @ corners[loop].vector).normalized())
                nx, ny, nz = (round(c*32767) for c in normal)
                a, b = round(u*65535), round(v*65535)
                key = vi, nx, ny, nz, a, b, tri.material_index
                index = shared.get(key)
                if index is None:
                    index = shared[key] = len(vertices)//vertex.size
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
        actors.append(pack("<3I6f", kind, start, len(indices)-start, *pivot, *axis))
    if len(indices) != sum(counts.values())*3:
        raise ValueError("Unassigned mesh")
    if sys.byteorder != "little":
        indices.byteswap()
    with path.open("wb") as out:
        out.write(pack("<4s5I4f3I", b"MCH4", len(vertices)//vertex.size, len(indices),
                       1, 1, 1, 0, 0, 1, 14, len(actors), static_count, len(SPOTS)))
        out.write(pack("<3f", 0, 1.85, 0))
        for actor in actors:
            out.write(actor)
        for pos, target, color, intensity, reach in SPOTS:
            direction = (Vector(target)-Vector(pos)).normalized()
            out.write(pack("<13f", *pos, *direction, *linear(color), intensity, reach, .90, .62))
        out.write(vertices)
        out.write(indices)
        out.write(bytes(4))  # 1x1 transparent Sign texture


def build(raw, blend):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.context.preferences.filepaths.save_version = 0
    palette()
    flywheel()
    ram_tower()
    canal()
    gallery(-1)
    gallery(1)
    spectrum_arch()
    spillway()
    bridge()
    monorail()
    skyline()
    lyrics()
    inspection_rig()
    bpy.context.view_layer.update()
    export(raw)
    bpy.ops.wm.save_as_mainfile(filepath=str(blend), compress=True)


if __name__ == "__main__":
    build(*map(Path, sys.argv[sys.argv.index("--")+1:]))

