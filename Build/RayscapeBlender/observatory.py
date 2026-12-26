"""Build the editable example and its package in a fresh, headless Blender."""

import argparse
from functools import lru_cache
from math import cos, pi, radians, sin, tau
from pathlib import Path
import random
import sys
import tempfile

import bmesh
import bpy
from mathutils import Matrix, Vector
import numpy as np

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
import rayscape_export as exporter


IDENTIFIER = "community.lightrhymes.observatory"
SCRIPT = """// Actor indices follow the exported manifest. Rotations are in radians.
let phase = 0;
let bass = 0;
function onFrame(frame, scene) {
    const dt = Math.min(0.1, frame.delta);
    const decay = Math.exp(-6 * dt);
    bass = bass * decay + Math.min(1, frame.band(3)) * (1 - decay);
    phase = (phase + dt * frame.param(0) * (0.18 + 0.45 * bass)) % (2 * Math.PI);
    scene.rotate(0, phase);
    const lift = frame.param(1) * (0.12 * Math.sin(frame.time * 1.3) + 0.20 * bass);
    scene.translate(1, 0, lift, 0);  // Runtime Y is Blender Z.
}
"""


def group(name):
    global collection
    collection = bpy.data.collections.new(name)
    scene.collection.children.link(collection)


def create(name, data, pos, parent=None):
    obj = bpy.data.objects.new(name, data)
    collection.objects.link(obj)
    obj.location = pos
    if parent:
        obj.parent = parent  # positions are local in the moving assemblies
    return obj


def material(name, color, kind=0, gain=0, metal=0.0, rough=0.4, image=None):
    mat = bpy.data.materials.new(name)
    if bpy.app.version < (5, 0, 0):
        mat.use_nodes = True
    mat.rayscape.kind = str(kind)
    mat.rayscape.gain = gain
    mat.diffuse_color = (*color, 1)
    nodes = mat.node_tree.nodes
    shader = nodes.get("Principled BSDF")
    shader.inputs["Base Color"].default_value = mat.diffuse_color
    shader.inputs["Metallic"].default_value = metal
    shader.inputs["Roughness"].default_value = rough
    if gain:
        shader.inputs["Emission Color"].default_value = mat.diffuse_color
        shader.inputs["Emission Strength"].default_value = gain
    if image:
        texture = nodes.new("ShaderNodeTexImage")
        texture.location = (-400, 300)
        texture.image = image
        mat.node_tree.links.new(texture.outputs["Color"], shader.inputs["Base Color"])
        mat.node_tree.links.new(texture.outputs["Color"], shader.inputs["Emission Color"])
    return mat


@lru_cache(maxsize=None)
def primitive(kind, mat, sides=24):
    data = bpy.data.meshes.new(f"{kind} · {mat.name}")
    if kind == "Orb":
        # Stable latitude ordering avoids a different BMesh face order and
        # package hash each time an author rebuilds an unchanged globe.
        rows = sides // 2
        points = [(0, 0, -1)]
        faces = []
        for j in range(1, rows):
            a = pi * j / rows - pi / 2
            for i in range(sides):
                b = tau * i / sides
                points.append((cos(a) * cos(b), cos(a) * sin(b), sin(a)))
        top = len(points)
        points.append((0, 0, 1))
        for i in range(sides):
            left, right = 1 + i, 1 + (i + 1) % sides
            faces.append((0, right, left))
            for j in range(rows - 2):
                faces.append((left, right, right + sides, left + sides))
                left += sides
                right += sides
            faces.append((left, right, top))
        data.from_pydata(points, [], faces)
    else:
        bm = bmesh.new()
        if kind == "Block":
            bmesh.ops.create_cube(bm, size=1)
        else:
            bmesh.ops.create_cone(bm, cap_ends=True, cap_tris=False, segments=sides,
                                  radius1=1, radius2=1, depth=1)
        bm.to_mesh(data)
        bm.free()
    data.materials.append(mat)
    for poly in data.polygons:
        poly.use_smooth = kind == "Orb" or (kind == "Tube" and len(poly.vertices) == 4)
    return data


def box(name, pos, size, mat, bevel=0, parent=None):
    obj = create(name, primitive("Block", mat), pos, parent)
    obj.scale = size
    if bevel:
        # Keep the bevel in metres even on a shallow equipment bezel.
        obj.data = obj.data.copy()
        obj.data.transform(Matrix.Diagonal(Vector((*size, 1))))
        obj.scale = (1, 1, 1)
        modifier = obj.modifiers.new("Milled edges", "BEVEL")
        modifier.width, modifier.segments = bevel, 2
    return obj


def tube(name, start, end, radius, mat, sides=24, parent=None):
    a, b = Vector(start), Vector(end)
    obj = create(name, primitive("Tube", mat, sides), (a + b) / 2, parent)
    obj.scale = (radius, radius, (b - a).length)
    obj.rotation_euler = (b - a).to_track_quat("Z", "Y").to_euler()
    return obj


def ball(name, pos, radius, mat, parent=None, sides=24):
    obj = create(name, primitive("Orb", mat, sides), pos, parent)
    obj.scale = (radius,) * 3
    return obj


def node(name, pos, rotation=(0, 0, 0), parent=None):
    obj = create(name, None, pos, parent)
    obj.rotation_euler = rotation
    obj.empty_display_size = 0.1
    return obj


def polar(radius, a, z):
    return (radius * cos(a), radius * sin(a), z)


def surface(name, points, faces, mat, parent=None, uv=None, smooth=False):
    data = bpy.data.meshes.new(name)
    data.from_pydata(points, [], faces)
    data.materials.append(mat)
    if smooth:
        data.polygons.foreach_set("use_smooth", np.ones(len(faces), dtype=bool))
    if uv is not None:
        layer = data.uv_layers.new(name="Chart")
        layer.uv.foreach_set("vector", np.asarray(uv, dtype=np.float32).ravel())
    return create(name, data, (0, 0, 0), parent)


def path(name, points, wire, mat, parent=None, loop=False):
    data = bpy.data.curves.new(name, "CURVE")
    data.dimensions = "3D"
    data.bevel_depth = wire
    data.bevel_resolution = 1 if wire > 0.03 else 0
    data.materials.append(mat)
    line = data.splines.new("POLY")
    line.points.add(len(points) - 1)
    for p, co in zip(line.points, points):
        p.co = (*co, 1)
    line.use_cyclic_u = loop
    return create(name, data, (0, 0, 0), parent)


def ring(name, pos, radius, wire, mat, parent=None, tilt=(0, 0, 0), sides=None):
    n = sides or (144 if radius >= 2 else 80 if radius >= 0.6 else 32)
    obj = path(name, [polar(radius, tau * i / n, 0) for i in range(n)], wire, mat, parent, True)
    obj.location = pos
    obj.rotation_euler = tilt
    return obj


def lathe(name, profile, mat, parent=None, sides=96, start=0, span=tau):
    # Split each change of profile to preserve crisp machined edges.
    vertices, faces = [], []
    closed = span == tau
    n = sides if closed else sides + 1
    for (r0, z0), (r1, z1) in zip(profile, profile[1:] + profile[:1]):
        k = len(vertices)
        for i in range(n):
            a = start + i * span / sides
            vertices.extend((polar(r0, a, z0), polar(r1, a, z1)))
        for i in range(sides):
            v = k + 2 * i
            w = k + 2 * ((i + 1) % n)
            faces.append((v, w, w + 1, v + 1))
    if not closed:
        for end in (0, sides):
            k = len(vertices)
            vertices.extend(polar(r, start + span * end / sides, z) for r, z in profile)
            cap = tuple(range(k, k + len(profile)))
            faces.append(cap if not end else cap[::-1])
    obj = surface(name, vertices, faces, mat, parent, smooth=True)
    if not closed:
        obj.data.polygons[-1].use_smooth = False
        obj.data.polygons[-2].use_smooth = False
    return obj


def band(name, parent, r, z, width, depth, mat, sides=96, bevel=0):
    a, b = r - width * 0.5, r + width * 0.5
    u, v = z - depth * 0.5, z + depth * 0.5
    contour = [(a, u), (b, u), (b, v), (a, v)]
    if bevel:
        contour = [(a, u), (b, u), (b, v - bevel), (b - bevel, v), (a + bevel, v), (a, v - bevel)]
    return lathe(name, contour, mat, parent, sides)


def segment(name, parent, r0, r1, z0, z1, mat, start, span, sides=10):
    return lathe(name, [(r0, z0), (r1, z0), (r1, z1), (r0, z1)], mat, parent, sides, start, span)


def spindle(name, parent, r, z0, z1, mat, sides=48):
    return tube(name, (0, 0, z0), (0, 0, z1), r, mat, sides, parent)


def radial(name, parent, angle, radius, z, dimensions, mat, bevel=0):
    obj = box(name, polar(radius, angle, z), dimensions, mat, bevel, parent)
    obj.rotation_euler.z = angle
    return obj


def text(body, pos, size, mat, parent=None, angle=0):
    data = bpy.data.curves.new(body, "FONT")
    data.body = body
    data.size = size
    data.align_x, data.align_y = "CENTER", "CENTER"
    data.space_character = 1.1
    data.resolution_u = 4
    data.materials.append(mat)
    obj = create(body, data, pos, parent)
    obj.rotation_euler.z = angle
    return obj


def panel(name, parent, pos, w, h, mat):
    obj = surface(name, [(-w/2, -h/2, 0), (w/2, -h/2, 0), (w/2, h/2, 0), (-w/2, h/2, 0)],
                  [(0, 1, 2, 3)], mat, parent, [(0, 0), (1, 0), (1, 1), (0, 1)])
    obj.location = pos
    return obj


def lamp(name, pos, color, energy, target=None):
    data = bpy.data.lights.new(name, "SPOT" if target else "POINT")
    data.energy = energy
    data.color = color
    data.use_custom_distance, data.cutoff_distance = True, 16
    data.shadow_soft_size = 0.24
    obj = create(name, data, pos)
    if target:
        obj.rotation_euler = (Vector(target) - Vector(pos)).to_track_quat("-Z", "Y").to_euler()
        data.spot_size, data.spot_blend = radians(90), 0.75
    return obj


def pigment(name, rgb):
    h, w = rgb.shape[:2]
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[:, :, :3] = np.clip(rgb, 0, 1)
    image = bpy.data.images.new(name, width=w, height=h, alpha=True)
    image.pixels.foreach_set(rgba.ravel())
    image.update()
    image.pack()
    return image


def turbulence(x, y, seed, octaves=6):
    # Rotate each octave to keep strata from lining up with the UV axes.
    table = np.random.default_rng(seed).uniform(-1, 1, (256, 256))
    result = np.zeros_like(x)
    for i in range(octaves):
        a, b = np.floor(x).astype(int), np.floor(y).astype(int)
        u, v = x - a, y - b
        u, v = u*u*(3 - 2*u), v*v*(3 - 2*v)
        bottom = (1-u)*table[b % 256, a % 256] + u*table[b % 256, (a+1) % 256]
        top = (1-u)*table[(b+1) % 256, a % 256] + u*table[(b+1) % 256, (a+1) % 256]
        result += ((1-v)*bottom + v*top) * 0.56**i
        x, y = 1.79*x + 0.94*y, -0.94*x + 1.79*y
    return result


def chart():
    # Polar map printed on the astrolabe, with a smaller copy on the console.
    y, x = np.mgrid[-1:1:1024j, -1:1:1024j]
    r, a = np.hypot(x, y), np.arctan2(y, x)
    cloud = turbulence(4*x, 4*y, 35)
    light = np.exp(-12 * (y - x*0.44 + cloud*0.16)**2)
    rgb = (0.35 + 0.38 * cloud + light)[:, :, None] * np.array([0.024, 0.112, 0.19])
    grid = (abs(np.sin(10*pi*r)) < .06) | (abs(np.sin(12*a)) < .048)
    rgb[grid] += (0.06, 0.23, 0.24)
    rgb[abs(r - 0.69 - 0.205*np.sin(a + 0.24)) < .003] = (1, .57, .18)
    rng = np.random.default_rng(167)
    for i in range(2100):
        cx, cy = rng.integers(8, 1016, 2)
        size = 4 if i % 17 == 0 else 2 if i % 3 == 0 else 1
        sy, sx = np.mgrid[-size:size+1, -size:size+1]
        speck = np.exp(-2*(sx**2 + sy**2)/size**2) * rng.uniform(.3, 1.2)
        rgb[cy-size:cy+size+1, cx-size:cx+size+1] += speck[:, :, None] * (0.96, 0.85, 0.55)
    return pigment("Circumpolar chart · cyanotype", rgb)


def globe(parent, solar):
    y, x = np.mgrid[-1:1:256j, -1:1:512j]
    cells = turbulence(19*x, 10*y, 21)
    if solar:
        flow = turbulence(6*x + cells*.45, 4*y, 46)
        plasma = np.clip(.46 + .29*flow + .25*cells, 0, 1)
        rgb = np.stack((.72 + .89*plasma, .052 + .72*plasma**1.7, .025 + .14*plasma**2), axis=2)
        r = .69
        mat = material("Photosphere", (1, .38, .06), 5, 1.18, image=pigment("Granulation", rgb))
    else:
        swirl = np.sin(21*y + 0.31*cells)
        belts = .5 + .25*swirl + .12*np.cos(54*y + cells) + .14*cells
        rgb = np.array((.038, .072, .14)) + belts[:, :, None]*(.41, .61, .76)
        r = .28
        mat = material("Ice giant", (.12, .38, .47), 5, .48, image=pigment("Zonal winds", rgb))
    # Use a split seam so the projection never wraps across the entire globe.
    obj = ball(mat.name, (0, 0, 0), r, mat, parent, 48)
    mesh = obj.data
    uv = mesh.uv_layers.new(name="Heliographic")
    for poly in mesh.polygons:
        angles = []
        for idx in poly.loop_indices:
            p = mesh.vertices[mesh.loops[idx].vertex_index].co
            angles.append((np.arctan2(p.y, p.x) / tau) % 1 if abs(p.z) < 1 else None)
        valid = [u for u in angles if u is not None]
        seam = max(valid) - min(valid) > .5
        for idx, u in zip(poly.loop_indices, angles):
            p = mesh.vertices[mesh.loops[idx].vertex_index].co
            if u is None:
                u = 1 if seam else sum(valid) / len(valid)
            uv.uv[idx].vector = (1 if seam and u < .5 else u, .5 + np.arcsin(p.z)/pi)


def chart_dial(parent, radius, z, mat):
    points = [(0, 0, z)] + [polar(radius, tau*i/128, z) for i in range(128)]
    faces = [(0, i+1, 1+(i+1)%128) for i in range(128)]
    uv = [(.5 + .5*points[i][0]/radius, .5 + .5*points[i][1]/radius) for f in faces for i in f]
    surface("Polar projection", points, faces, mat, parent, uv)


HOURS = ("XII", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI")


def dial_marks(parent, r, z, count, length, width, ink, highlight, step=5):
    for i in range(count):
        major = i % step == 0
        extent = length if major else .43 * length
        radial("Graduation", parent, tau*i/count + pi/2, r-extent/2, z,
               (extent, width * (1.5 if major else 1), width * .5), highlight if major else ink)


def wheel(parent, center, r, teeth, mat):
    hub = node("Pinion", center, parent=parent)
    band("Web", hub, .85*r, 0, .19*r, .23*r, mat, teeth*2, .025*r)
    spindle("Axle box", hub, .31*r, -.21*r, .20*r, black, 24)
    spindle("Locknut", hub, .23*r, .19*r, .31*r, gold, 6)
    spindle("Bore", hub, .10*r, .31*r, .32*r, black, 12)
    for i in range(teeth):
        radial("Tooth", hub, tau*i/teeth, .97*r, 0, (.13*r, 2.6*r/teeth, .18*r), mat)
    for i in range(6):
        radial("Web spoke", hub, tau*i/6, .49*r, 0, (.59*r, .124*r, .14*r), mat)


def ecliptic(dial):
    orbit = node("Ecliptic", (0, 0, 0), parent=dial)
    orbit.rayscape.role, orbit.rayscape.order = "ACTOR", 0
    # Three inclined orbital planes turn as one about the oblique dial normal.
    for i, (r, pitch, azimuth, phase) in enumerate(((2.14, 1.17, .47, .36),
                                                  (1.88, -.92, -.41, 3.51),
                                                  (1.54, .73, 2.04, 3.014))):
        frame = node("Orbital plane", (0, 0, 0), (pitch, 0, azimuth), orbit)
        band("Armilla", frame, r, 0, .044, .072, gold, 144, .009)
        ring("Filament", (0, 0, 0), r-.065, .013, (cyan, amber, cream)[i], frame)
        for j in range(16):
            radial("Brace", frame, j*tau/16, r-.032, 0, (.084, .031, .092), brass)
        planet = node("Satellite", polar(r, phase, 0), (.37, .18, phase), frame)
        if i == 0:
            globe(planet, False)
            band("Dust", planet, .41, 0, .106, .013, gold, 64)
            ring("Ice rings", (0, 0, 0), .49, .013, cream, planet, sides=64)
        else:
            ball("Moon", (0, 0, 0), (.2 if i == 1 else .153), (ice if i == 1 else copper), planet, 28)
            ring("Tropic", (0, 0, 0), (.217 if i == 1 else .17), .021, amber, planet)
            ring("Orbit", (0, 0, 0), (.29 if i == 1 else .225), .013, gold, planet, (.93, .8, 0))
    core = node("Polar star", (0, 0, 0), parent=dial)
    core.rayscape.role, core.rayscape.order, core.rayscape.speed = "ACTOR", 1, .32
    core.rayscape.axis = (0, 1, 0)
    globe(core, True)
    for i in range(6):
        ring("Solar cage", (0, 0, 0), .706, .012, brass, core, (0, pi*i/6, 0), 64)
    ring("Equator", (0, 0, 0), .724, .025, brass, core, (pi/2, 0, 0), 96)
    for sign in (-1, 1):
        ball("Jewel cap", (0, .698*sign, 0), .093, brass, core)
        ring("Latitude", (0, .48*sign, 0), .515, .018, gold, core, (pi/2, 0, 0), 64)


def armillary():
    group("04  /  Great orrery · right ascension")
    foot = node("Orrery pier", (-4.81, 7.24, 0))
    for r, z, d, mat in ((2.62, .16, .32, rock), (2.4, .37, .12, brass), (2.24, .53, .24, blue),
                         (2.1, .76, .22, copper), (1.91, .93, .12, black), (1.88, 1.05, .15, brass)):
        spindle("Bearing race", foot, r, z-d/2, z+d/2, mat, 96)
    for i in range(40):
        radial("Fluting", foot, i*tau/40, 2.128, .72, (.056, .16, .37), gold)
    dial = node("Hour circle", (0, 0, 4.91), (pi/2 - .08, 0, .24), foot)
    dial.scale = (.943,) * 3
    # Recessed enamel chapter ring with a chamfered gilt lip and azimuth rail.
    band("Cast rim", dial, 2.9, -.055, .82, .36, blue, 192, .06)
    band("Fluted outer rim", dial, 3.245, .088, .16, .25, brass, 192, .031)
    band("Dark chapter", dial, 2.885, .126, .55, .035, black, 192)
    band("Inner rim", dial, 2.543, .089, .136, .24, brass, 192, .02)
    for r, z, w, mat in ((3.32, .168, .028, gold), (3.286, .208, .017, amber),
                         (3.166, .186, .023, gold), (3.12, .15, .015, brass),
                         (2.73, .151, .012, gold), (2.621, .174, .016, cyan),
                         (2.499, .208, .014, gold), (2.45, -.04, .017, amber)):
        ring("Filigree", (0, 0, z), r, w, mat, dial, sides=192)
    for i, hour in enumerate(HOURS):
        a = pi/2 - tau*i/12
        text(hour, polar(2.954, a, .151), .3, cream, dial, a-pi/2)
        radial("Diamond bed", dial, a+pi/12, 2.946, .156, (.13, .13, .028), brass).rotation_euler.z += pi/4
        ball("Sapphire", polar(2.946, a+pi/12, .184), .046, cyan, dial, 10)
        for offset in (-.046, .046):
            radial("Separator", dial, a+pi/12+offset, 2.935, .15, (.32, .015, .013), brass)
        for k in range(3):
            angle = a - tau*k/36
            tube("Crown bolt", polar(3.229, angle, .208), polar(3.229, angle, .251), .043, gold, 6, dial)
    dial_marks(dial, 2.833, .155, 180, .18, .018, gold, amber)
    for i in range(120):
        radial("Worm wheel", dial, i*tau/120, 3.354, -.035, (.129, .089, .18), copper)
    for s in (-1, 1):
        # The ring turns in lateral pillow blocks carried by triangulated legs.
        for side in (-1, 1):
            p, q = (s*3.41, -.35, 0), (s*(2.64 + .53*side), -4.2, side*.27)
            tube("Cast yoke", p, q, .142, blue, 16, dial)
            tube("Gilt stay", (s*3.47, -.4, .12), (s*(2.64 + .53*side), -4.2, .41), .04, brass, 12, dial)
        wheel(dial, (s*3.29, 0, .193), .43, 20, brass)
        wheel(dial, (s*3.39, -.695, .188), .264, 14, gold)
    group("05  /  Coronagraph · 19 audio bands")
    for i in range(19):
        a = pi/2 + (9-i)*pi/23
        length = .51 if i == 9 else .38 if i % 3 == 0 else .22
        mat = material(f"Harmonic {i+1:02}", (.17+i/22, .8-i/53, 1-i/23), 23, 1.15)
        mat.rayscape.column = i + 1
        radial("Socket", dial, a, 3.364, .056, (.18, .201, .17), gold, .03)
        radial("Prismatic lamp", dial, a, 3.416+length/2, .056, (length, .113, .093), mat, .025)
        radial("Cap", dial, a, 3.446+length, .056, (.068, .137, .128), brass)
        for s in (-1, 1):
            tube("Cage", polar(3.39, a+s*.021, .08), polar(3.446+length, a+s*.016, .08),
                 .014, gold, 8, dial)
    group("06  /  Planetarium · the ecliptic")
    ecliptic(dial)
    lamp("Solar spill", (-4.52, 5.91, 5.21), (1, .35, .046), 102)
    lamp("Grazing amber", (-7.54, 3.5, 5.53), (1, .58, .23), 212, (-6.1, 6, 5.6))
    lamp("Rim on the gilt edge", (-1.18, 7.12, 6.1), (.11, .58, 1), 205, (-3, 6, 5.3))


def shell(radius, u, v):
    return (radius*sin(u), -radius*cos(u)*cos(v), radius*cos(u)*sin(v))


def shutter(dome):
    # A hemisphere cut on parallel planes makes a real slot for the refractor.
    r, aperture = 4.24, .317
    for side in (-1, 1):
        for j in range(8):
            u0, u1 = (side * (aperture + (pi/2 - aperture) * k/8) for k in (j, j+1))
            vertices, faces = [], []
            for a in range(5):
                u = u0 + (u1-u0)*a/4
                for b in range(81):
                    vertices.append(shell(r, u, pi*b/80))
                    if a and b:
                        i = len(vertices) - 1
                        f = (i-82, i-1, i, i-81)
                        faces.append(f if side == 1 else f[::-1])
            surface("Standing seam skin", vertices, faces, patina if j % 3 else verdigris, dome, smooth=True)
            path("Raised seam", [shell(r+.02, u0, pi*i/80) for i in range(81)],
                 .046 if j else .12, brass if not j else copper, dome)
        for j in range(1, 18):
            path("Lap joint", [shell(r+.014, side*(aperture + i*(pi/2-aperture)/36), pi*j/18)
                               for i in range(37)], .02, dark_metal, dome)
        for u, rad, width, mat in ((.355, 4.32, .10, blue), (.373, 4.41, .028, gold),
                                   (.298, 4.17, .05, copper), (.296, 4.23, .023, amber)):
            path("Aperture slide", [shell(rad, side*u, pi*i/80) for i in range(81)], width, mat, dome)
        for j in range(32):
            a = (j+.5)*pi/32
            shoe = box("Shoe", shell(4.35, side*.323, a), (.29, .1, .167), brass, .018, dome)
            shoe.rotation_euler.x = -a
    for i in range(15):
        a = pi * (.415 + i*.035)
        cover = box("Retractable slat", shell(3.97, 0, a), (2.7, .21, .46), blue, .035, dome)
        cover.rotation_euler.x = -a
        trim = box("Flashing", shell(4.09, 0, a-.046), (2.68, .041, .055), brass, parent=dome)
        trim.rotation_euler.x = -a


def objective(barrel):
    # The optical coating changes colour toward the edge. The convex surface
    # also picks up moving, view-dependent reflections from the DXR scene.
    y, x = np.mgrid[-1:1:384j, -1:1:384j]
    r = np.hypot(x, y)
    edge = np.exp(-39*(r-.89)**2)
    bloom = np.exp(-6*((x-.52)**2+(y-.48)**2))
    caustic = np.exp(-90*(np.hypot(x+.19, y-.16)-.64)**2)
    coating = np.array((.007, .018, .068)) + edge[:, :, None]*(.057, .12, .30)
    coating += (bloom+.32*caustic)[:, :, None]*(.127, .495, .823)
    coating += np.exp(-13*((x+.53)**2+(y+.42)**2))[:, :, None]*(.285, .044, .351)
    glass = material("Optical interference", (.034, .112, .25), 5, .384, .6, .094, pigment("Lens coating", coating))
    optic = ball("Objective lens", (0, 0, 5.881), 1, glass, barrel, 48)
    optic.scale = (.777, .777, .214)
    mesh = optic.data
    uv = mesh.uv_layers.new(name="Optical axis")
    for loop in mesh.loops:
        p = mesh.vertices[loop.vertex_index].co
        uv.uv[loop.index].vector = (.5+.5*p.x, .5+.5*p.y)


def telescope(dome):
    barrel = node("630 mm refractor", (0, 0, .47), (pi/2 - .446, 0, 0), dome)
    spindle("Fluted column", barrel, .66, -1.66, 5.84, ice, 80)
    for z, w, r, mat in ((1.9, 1.45, .93, blue), (3.05, .28, .85, brass), (3.25, .094, .72, blue),
                         (3.73, .057, .676, brass), (4.48, .22, .71, blue), (4.65, .13, .79, gold),
                         (4.97, .26, .84, blue), (5.35, .55, .93, copper), (5.86, .57, 1.02, blue)):
        band("Barrel joint", barrel, r - .11, z, .22, w, mat, 96, .023)
    for z, r, mat in ((2.84, .77, gold), (3.31, .69, brass), (3.42, .697, dark_metal),
                      (4.29, .68, brass), (4.41, .71, amber), (4.79, .828, brass), (4.88, .85, gold),
                      (5.12, .94, gold), (5.56, 1.02, gold), (5.66, 1.03, cyan), (5.99, 1.04, brass)):
        ring("Retainer", (0, 0, z), r, .023, mat, barrel, sides=96)
    for i in range(32):
        a = tau*i/32
        radial("Cooling fin", barrel, a, .95, 5.335, (.109, .092, .366), brass, .024)
        if i % 4 == 0:
            tube("Tie rod", polar(.75, a, 3.11), polar(.75, a, 4.67), .029, brass, 12, barrel)
            for z in (3.267, 4.441):
                radial("Adjuster", barrel, a, .717, z, (.166, .116, .115), copper, .014)
    band("Lens hood", barrel, .947, 6.15, .26, .198, brass, 96, .035)
    band("Blackened interior", barrel, .81, 6.024, .035, .41, black, 96)
    band("Illuminated objective", barrel, .776, 6.106, .046, .038, cyan, 96)
    spindle("Optical black", barrel, .82, 5.78, 5.87, black, 80)
    objective(barrel)
    for i in range(16):
        a = tau*i/16
        tube("Lens screw", polar(.949, a, 6.248), polar(.949, a, 6.282), .035, black, 6, barrel)
    finder = node("Finder", (.08, 1.04, 1.8), parent=barrel)
    spindle("Guide scope", finder, .165, .1, 2.8, copper)
    for z in (.36, 1.21, 2.19, 2.66):
        spindle("Guide ring", finder, .201, z, z+.079, brass)
    spindle("Finder shade", finder, .245, 2.8, 3.27, blue)
    spindle("Guide lens", finder, .211, 3.27, 3.28, lens)
    ring("Guide bezel", (0, 0, 3.28), .219, .029, gold, finder)
    for z in (.36, 1.21, 2.19):
        box("Finder shoe", (0, -.217, z), (.14, .47, .11), brass, .02, finder)


def gallery(parent):
    spindle("Tower wall", parent, 4.07, -7, -.28, rock, 96)
    for r, z, h, mat in ((4.29, -.14, .245, blue), (4.19, -.373, .16, copper), (4.34, -.48, .076, brass),
                         (4.21, -.58, .081, dark_metal), (4.34, -2.45, .15, brass), (4.87, -2.68, .29, blue),
                         (4.76, -2.94, .109, copper), (4.39, -3.13, .25, rock)):
        band("Drip moulding", parent, r-.28, z, .56, h, mat, 128, .022)
    ring("Under eave light", (0, 0, -.555), 4.178, .041, amber, parent)
    ring("Walkway light", (0, 0, -2.77), 4.88, .023, cyan, parent)
    for i in range(24):
        a = tau*i/24
        bay = node("Lantern bay", polar(4.059, a, -1.64), (pi/2, 0, a+pi/2), parent)
        mat = (window, warm_glass, window, black, window, cool_glass, black)[i % 7]
        box("Lamp recess", (0, 0, 0), (.96, 1.42, .14), blue, .068, bay)
        # Mullions continue into the fanlight above each tall window.
        box("Pane", (0, -.121, .083), (.765, 1.01, .044), mat, parent=bay)
        tube("Lunette", (0, .36, .039), (0, .36, .098), .385, mat, 24, bay)
        path("Arch", [(.4*cos(j*pi/16), .365+.4*sin(j*pi/16), .129) for j in range(17)], .043, brass, bay)
        for j in range(5):
            tube("Fanlight", (0, .36, .117), (.4*cos(j*pi/4), .365+.4*sin(j*pi/4), .117), .021, dark_metal, 8, bay)
        for x in (-.408, -.135, .135, .408):
            box("Sash", (x, -.135, .13), (.062 if abs(x)>.2 else .028, 1.04, .062), dark_metal, parent=bay)
        for y in (-.64, -.28, .36):
            box("Transom", (0, y, .124), (.87, .043, .065), dark_metal, parent=bay)
        if i % 3 == 0:
            for j in range(3):
                box("Blind", (0, .21-j*.092, .16), (.8, .06, .051), brass, parent=bay)
        b = a+pi/24
        radial("Pilaster", parent, b, 4.097, -1.5, (.24, .133, 1.97), copper, .028)
        tube("Baluster", polar(4.77, b, -2.56), polar(4.77, b, -1.71), .053, brass, 12, parent)
        tube("Diagonal corbel", polar(4.77, b, -2.78), polar(4.07, b, -3.74), .075, blue, 8, parent)
    for h in (-1.71, -2.17, -2.34):
        ring("Balcony rail", (0, 0, h), 4.775, .043 if h == -1.71 else .018, gold, parent)


def observatory():
    group("07  /  East dome · upper gallery")
    dome = node("East tower", (8.46, 9.88, 3.81), (0, 0, -.94))
    gallery(dome)
    group("08  /  Copper shutters · opening 2.64 m")
    shutter(dome)
    group("09  /  Equatorial telescope")
    telescope(dome)
    lamp("Port wash", (3.39, 6.49, 4.36), (1, .48, .18), 310, (6.81, 8.92, 4.71))
    lamp("Raking moonlight", (9.04, 3.24, 7.62), (.23, .68, 1), 542, (8.42, 8.2, 5.35))
    lamp("Shutter spill", (5.95, 8.2, 6.76), (.09, .66, 1), 68)
    lamp("Barrel fill", (4.98, 3.52, 8.81), (1, .74, .43), 217, (4.32, 6.65, 6.8))


def frame(parent, x, y, w, h, z):
    # Narrow bevels step down to the glass. The actual UV panel stays planar.
    for margin, thickness, mat in ((.132, .047, brass), (.081, .034, gold), (.058, .029, black)):
        box("Stepped bezel", (x, y, z - thickness*.5), (w+margin, h+margin, thickness), mat,
            min(.014, thickness*.44), parent)
        z += .009


def knob(parent, x, y, r, angle):
    dial = node("Vernier", (x, y, .014), (0, 0, angle), parent)
    spindle("Flange", dial, r, 0, .048, copper)
    spindle("Skirt", dial, .89*r, .048, .088, black)
    spindle("Knurled barrel", dial, .69*r, .088, .187, brass)
    for i in range(22):
        radial("Knurl", dial, tau*i/22, .696*r, .143, (.017, .018, .089), copper)
    spindle("Enamel face", dial, .584*r, .188, .192, blue)
    ring("Edge", (0, 0, .189), r*.615, .011, gold, dial)
    box("Index", (0, .41*r, .203), (.019, .38*r, .009), cream, parent=dial)


def receiver():
    group("10  /  Meridian receiver · lyrics and translation")
    lectern = node("Receiver", (0, .025, 1.61), (pi/2-.157, 0, 0))
    lyric = material("Lyrics", (.007, .016, .028), 2)
    translated = material("Translation", (.017, .051, .075), 6)
    box("Deep cast body", (0, 0, -.31), (5.434, 2.68, .59), blue, .116, lectern)
    box("Mitred face plate", (0, 0, -.022), (5.37, 2.616, .066), copper, .029, lectern)
    box("Parquetry", (0, 0, .007), (5.271, 2.566, .036), blue, .016, lectern)
    frame(lectern, 0, .292, 4.91, 1.73, .046)
    frame(lectern, 0, -.931, 4.91, .491, .046)
    panel("Lyrics", lectern, (0, .292, .074), 4.91, 1.73, lyric)
    panel("Translation", lectern, (0, -.931, .074), 4.91, .491, translated)
    box("Cornice", (0, 1.323, -.214), (5.57, .124, .76), brass, .045, lectern).rayscape.role = "ROOF"
    box("Number plate", (0, 1.307, .18), (2.033, .186, .068), black, .028, lectern)
    text("M E R I D I A N    /    N o .   0 7", (0, 1.313, .217), .106, cream, lectern)
    for s in (-1, 1):
        for y in (-1.314, 1.308):
            box("Pinstripe", (s*1.84, y, .171), (1.421, .023, .01), gold, parent=lectern)
        for i in range(10):
            tube("Screw", (s*2.58, -1.165+i*.256, .016), (s*2.58, -1.165+i*.256, .047), .022, gold, 6, lectern)
        for i in range(4):
            x = s*(1.17+.152*i)
            box("Channel indicators", (x, 1.307, .173), (.104, .053, .015),
                amber if i == 0 else dark_metal, parent=lectern)
        # Ribbed knuckles join the angled wings to the central console.
        spindle_pos = (s*2.73, .087)
        tube("Hinge", (*spindle_pos, .029), (*spindle_pos, 2.855), .109, dark_metal)
        for z in (.316, .43, .94, 2.104, 2.56, 2.69):
            tube("Collar", (*spindle_pos, z), (*spindle_pos, z+.075), .14, gold)
        box("Light pipe", (s*2.731, -.025, 1.556), (.04, .045, .992), cyan, .016)
        lamp("Undercabinet wash", (s*1.83, -.267, .252), (.19, .69, 1), 2.9)
    box("Suspended skirt", (0, -.089, .259), (5.336, .77, .184), black, .056)
    box("Concealed reveal", (0, -.476, .233), (5.163, .024, .019), cyan)
    for s in (-1, 1):
        for i in range(23):
            box("Air intake", (s*(.393+.092*i), -.496, .311), (.035, .047, .097), brass)
    box("Keystone", (0, -.482, .253), (.597, .068, .218), blue, .032)
    text("A S T R A", (0, -.521, .257), .085, cream).rotation_euler.x = pi/2
    for x in (-2.108, -1.509, 1.509, 2.108):
        box("Porcelain block", (x, -.025, .138), (.299, .582, .266), dark_metal, .053)
    return lectern


def wing(sign):
    mount = node("Angled sound desk", (sign*4.108, -.34, 1.401), (pi/2-.202, 0, -sign*.33))
    box("Resonant cabinet", (0, 0, -.291), (2.67, 2.183, .54), blue, .12, mount)
    box("Escutcheon", (0, 0, -.051), (2.612, 2.149, .077), brass, .034, mount)
    box("Vitreous insert", (0, 0, -.02), (2.548, 2.098, .052), blue, .024, mount)
    for side in (-1, 1):
        x = 1.286*side
        box("Rolled edge", (x, 0, -.091), (.129, 1.98, .21), copper, .046, mount)
        box("Inlaid stripe", (x, 0, .024), (.033, 1.82, .021), gold, parent=mount)
        for y in (-.917, -.047, .917):
            tube("Cabinet stud", (x, y, .024), (x, y, .062), .045, brass, 8, mount)
        box("Rubber foot", (side*.97, -1.283, -.222), (.36, .57, .51), black, .069, mount)
        for y in (-1.32, -1.272, -1.211):
            box("Foot trim", (side*.97, y, .045), (.37, .029, .047), brass, parent=mount)
    box("Bottom rail", (0, -1.145, -.229), (2.68, .118, .634), copper, .044, mount)
    box("Underlight", (0, -1.152, .087), (2.344, .025, .017), amber, parent=mount)
    # Tuner valves and screened inductors occupy the rear shelf.
    box("Tube rack", (0, 1.077, -.365), (2.532, .145, .596), dark_metal, .053, mount)
    for i in range(7):
        x = sign*(i-3)*.326
        height = (.216, .257, .316, .405, .483, .483, .41)[i]
        valve = node("Vacuum tube", (x, 1.123, -.324), (-pi/2, 0, 0), mount)
        spindle("Foot", valve, .145, 0, .102, brass, 20)
        spindle("Insulator", valve, .105, .102, height, warm_glass if i % 3 else cool_glass, 20)
        spindle("Cap", valve, .126, height, height+.053, copper, 20)
        for z in (.133, height-.032):
            ring("Ceramic bead", (0, 0, z), .106, .014, gold, valve)
        for j in range(6):
            tube("Screen", polar(.118, j*tau/6, .097), polar(.118, j*tau/6, height), .014, black, 6, valve)
    lamp("Heat from valves", (sign*4.051, -.09, 2.847), (1, .31, .105), 6.3)
    lamp("Foot light", (sign*4.17, -.831, .204), (1, .39, .12), 3.6)
    return mount


def album_console():
    group("11  /  Gramophone · now playing")
    recorder = wing(-1)
    album = material("Album", (.02, .046, .082), 7, .94, image=star_map)
    album.rayscape.overlay = "COVER"
    title = material("Track", (.016, .036, .05), 7, 1.42)
    title.rayscape.overlay = "TITLE"
    artist = material("Musician", (.016, .036, .05), 7, 1.14)
    artist.rayscape.overlay = "ARTIST"
    frame(recorder, 0, .284, 1.349, 1.349, .043)
    frame(recorder, 0, -.71, 1.773, .512, .043)
    panel("Artwork", recorder, (0, .284, .072), 1.349, 1.349, album)
    panel("Now playing", recorder, (0, -.578, .072), 1.773, .246, title)
    panel("Artist", recorder, (0, -.839, .072), 1.773, .246, artist)
    for side in (-1, 1):
        x = side*.957
        box("Acoustic recess", (x, .281, .011), (.354, 1.36, .035), black, .014, recorder)
        for i in range(21):
            box("Sound louvre", (x, -.321+.06*i, .038), (.314-.0013*(i-10)**2, .027, .068),
                brass if i % 5 == 0 else copper, .011, recorder)
        knob(recorder, side*1.084, -.712, .122, side*.72)
    return recorder


def chronometer(parent):
    dial = node("Sidereal clock", (-.666, -.44, .028), parent=parent)
    spindle("Clock case", dial, .544, -.02, .069, brass, 64)
    spindle("Clock dial", dial, .516, .066, .088, black, 64)
    chart_dial(dial, .471, .089, material("Sidereal map", (.024, .12, .22), 5, .76, image=star_map))
    ring("Bezel", (0, 0, .091), .516, .021, gold, dial)
    ring("Concentric scale", (0, 0, .093), .362, .009, brass, dial)
    dial_marks(dial, .471, .1, 60, .093, .012, brass, cream)
    hand = node("Clock hand", (0, 0, .149), parent=dial)
    hand.rayscape.role, hand.rayscape.order = "ACTOR", 2
    hand.rayscape.axis, hand.rayscape.speed = (0, 0, -1), tau/60
    box("Minute hand", (0, .122, 0), (.018, .551, .02), amber, parent=hand)
    ball("Counterpoise", (0, -.123, 0), .034, copper, hand, 12)
    radial("Hour hand", dial, .67, .128, .133, (.278, .034, .024), cream)
    spindle("Pin", dial, .045, .122, .191, gold, 16)


def spectrometer():
    group("12  /  Spectrograph · sidereal time")
    analyzer = wing(1)
    spectrum = material("Spectrometer", (.009, .02, .061), 20)
    spectrum.rayscape.palette = "1"
    frame(analyzer, 0, .559, 2.236, .703, .046)
    panel("Spectrum", analyzer, (0, .559, .078), 2.236, .703, spectrum)
    chronometer(analyzer)
    text("S P E C T R O G R A P H", (.518, .014, .026), .088, cream, analyzer)
    for i in range(3):
        x = .108+i*.406
        knob(analyzer, x, -.297, .184, (.55, -1.31, -.94)[i])
        text(("GAIN", "PHASE", "BAND")[i], (x, -.579, .021), .071, gold, analyzer)
    for i in range(8):
        x = -.027+i*.147
        box("Rocker base", (x, -.799, .035), (.127, .274, .072), black, .024, analyzer)
        switch = box("Rocker", (x, -.799, .096), (.089, .171, .073), ice if i in (0, 1, 6) else brass, .016, analyzer)
        switch.rotation_euler.x = .41 if i in (0, 1, 6) else -.41
        box("Status", (x, -.953, .029), (.065, .025, .023), cyan if i in (0, 1, 6) else black, parent=analyzer)
    return analyzer


def mountains():
    group("01  /  Alpine cirque")
    # Low, asymmetric ridgelines leave the sky clear over the instrument.
    # The rock faces and snow fields have continuous UVs across the relief.
    for layer, distance in enumerate((103, 72, 44)):
        rows, cols = (75, 881) if not layer else (49, 571)
        v, u = np.mgrid[-1:.21:complex(rows), -.95:.95:complex(cols)]
        seed = 80 + layer*9
        warp = u + .019*turbulence(7*u, 2.2*v, seed, 4)
        ridge = v - .119*turbulence(9*u, v*1.8, seed+1, 5)
        buttresses = 1 - abs(turbulence(16*warp, v*2.1, seed+2))
        summit = .083 + .024*np.sin(23*u + 2.8*layer) + .019*np.cos(42*u - 1.1*layer)
        summit += .046*turbulence(11*warp, .7*v, seed+3) - .044*layer
        height = summit + .026*buttresses - .233*abs(ridge)
        x, y = (distance+12)*u, distance*(1+v*.39)
        z = 3.22 + (distance+12)*height
        vertices = np.stack((x, y, z), axis=2).reshape(-1, 3)
        idx = np.arange(rows*cols).reshape(rows, cols)[:-1, :-1].ravel()
        a = np.stack((idx, idx+1, idx+cols), axis=1)
        b = np.stack((idx+1, idx+cols+1, idx+cols), axis=1)
        faces = np.vstack((a, b))
        # Use higher frequency rock strata in the albedo than in the silhouette.
        # Interpolate the actual terrain heights for the snow line.
        scale = 2
        row, col = np.mgrid[0:rows-1:complex(scale*(rows-1)+1), 0:cols-1:complex(scale*(cols-1)+1)]
        i, j = np.minimum(row.astype(int), rows-2), np.minimum(col.astype(int), cols-2)
        s, t = col-j, row-i
        h = (1-t)*((1-s)*height[i, j]+s*height[i, j+1]) + t*((1-s)*height[i+1, j]+s*height[i+1, j+1])
        dy, dx = np.gradient(h, .47/(rows*scale), 1.9/(cols*scale))
        slope = 1 / np.sqrt(1 + dx*dx + dy*dy)
        grain = turbulence(.23*col+.09*row, .11*row, 9+seed, 4)
        cover = np.clip(34*(h + .055*slope - .134 - .019*layer + .025*grain), 0, 1)
        bedrock = np.array((.113, .177, .284)) * (1.2-.39*layer)
        powder = np.array((.75, .864, .991))
        rgb = bedrock + (powder-bedrock) * cover[:, :, None]
        rgb *= np.clip(.93+.19*grain+.12*dx, .4, 1.18)[:, :, None]
        mat = material(f"Schist and snow {layer+1}", tuple(bedrock), 5, rough=.88,
                       image=pigment(f"Windblown snow {layer+1}", rgb))
        uv = np.stack(((faces%cols)/(cols-1), (faces//cols)/(rows-1)), axis=2)
        surface(f"Massif {layer+1}", vertices.tolist(), faces.tolist(), mat, uv=uv, smooth=True)


def forest():
    rng = random.Random(381)
    pine = material("Dark firs", (.017, .049, .061), rough=.91)
    spruce = material("Silver firs", (.054, .105, .112), rough=.94)
    vertices, faces = [], []
    for _ in range(206):
        x, y = rng.uniform(-26, 26), rng.uniform(13, 29)
        h = rng.uniform(3.26, 6.94) * (.73 if abs(x) < 5 else 1)
        if y < 18 and abs(x) < 3:
            continue
        tube("Bole", (x, y, -2), (x, y, h-2), .028, pine, 6)
        for tier in range(11):
            z = -2 + h*(.15 + .081*tier)
            for j in range(7):
                length = h*(.164-tier*.0145)*rng.uniform(.72, 1.38)
                theta = tau*j/7 + .641*tier + rng.uniform(-.3, .3)
                tip = z - h*rng.uniform(.065, .122)
                k = len(vertices)
                vertices.extend(((x, y, z+.075*h), (x, y, tip)))
                for a, radius, rise in ((-.61, .64, .015), (0, 1, 0), (.61, .64, .023)):
                    vertices.append((x+radius*length*cos(theta+a), y+radius*length*sin(theta+a), tip+rise*h))
                faces.extend(((k, k+2, k+3), (k, k+3, k+4), (k+1, k+3, k+2), (k+1, k+4, k+3)))
    firs = surface("Treeline", vertices, faces, pine)
    firs.data.materials.append(spruce)
    firs.data.polygons.foreach_set("material_index", np.array([int(rng.random()>.69) for _ in faces], np.int32))


def valley():
    group("02  /  The valley · distant lights")
    rng = random.Random(792)
    slate_roof = material("Blue roof tile", (.064, .109, .152), rough=.7)
    weathered_roof = material("Copper roof tile", (.209, .095, .063), 15, metal=.43, rough=.46)
    for row in range(3):
        for i in range(-10, 11):
            x = i*3.02 + row*.9
            y = 25.6 + row*5.81 + rng.uniform(-1, 1)
            z = 2.56 + 1.112*row + .48*cos(.75*x) + rng.uniform(-.51, .51)
            w = rng.uniform(1.92, 2.74)
            house = node("Mountain lodge", (x, y, z), (0, 0, rng.uniform(-.39, .39)))
            box("Cabin", (0, 0, -2.65), (w, 1.91, 5.3), rock, parent=house)
            box("Copper gutter", (0, 0, 0), (w+.35, 2.15, .12), copper, parent=house)
            vertices = [(-w*.55, -1.09, 0), (w*.55, -1.09, 0), (w*.55, 1.09, 0), (-w*.55, 1.09, 0),
                        (-w*.55, 0, .72), (w*.55, 0, .72)]
            roof = weathered_roof if (i+row)%3 == 0 else slate_roof
            surface("Pitched roof", vertices, [(0, 1, 5, 4), (4, 5, 2, 3), (0, 4, 3), (1, 2, 5)], roof, house)
            box("Ridge cap", (0, 0, .725), (1.16*w, .096, .073), copper, parent=house)
            box("Chimney", (.31*w, 0, .6), (.241, .276, .874), rock, parent=house)
            for k in range(-1, 2):
                x_local = .28*w*k
                box("Dormer", (x_local, -.591, .335), (.366, .462, .397), blue, parent=house)
                box("Drip edge", (x_local, -.596, .555), (.446, .644, .053), copper, parent=house)
                pane = (warm_glass, window, black, cool_glass, black)[(2*i+row+k)%5]
                box("Attic light", (x_local, -.836, .377), (.214, .027, .159), pane, parent=house)
                box("Mullion", (x_local, -.852, .377), (.026, .016, .162), black, parent=house)
            for tier in range(2):
                for k in range(5):
                    mat = rng.choice((window, warm_glass, cool_glass, black, black))
                    box("Valley light", ((k-2)*.172*w, -.968, -.376-tier*.56),
                        (.136, .032, .217), mat, parent=house)
    for x, y, h, r in ((3.51, 33.2, 5.73, 1.36), (-19.03, 24.6, 6.53, 2.91), (20, 28, 5.7, 2.87)):
        tower = node("Auxiliary dome", (x, y, h))
        spindle("Stone tower", tower, r, -h-4, 0, rock, 64)
        ball("Copper roof", (0, 0, 0), r*.97, patina, tower, 36)
        for i in range(9):
            ring("Seam", (0, 0, 0), r*.976, .034, brass, tower, (pi/2, 0, pi*i/9), 48)
        for i in range(24):
            a = i*tau/24
            radial("Library", tower, a, r, -.66, (.08, .134*r, .66), window if i%5 else black)
            radial("Mullion", tower, a, r+.044, -.66, (.03, .04, .69), blue)
            if r > 2 and i%2 == 0:
                for floor in (-2.08, -3.84):
                    radial("Recess", tower, a, r, floor, (.088, .642, 1.22), blue)
                    radial("Stairwell", tower, a, r+.051, floor, (.034, .516, .948), warm_glass if i%6 == 0 else black)
                    for j in range(3):
                        radial("Sash", tower, a, r+.089, floor+.245*(j-1), (.046, .54, .039), copper)
                    radial("Sill", tower, a, r+.097, floor-.51, (.167, .723, .076), brass)
        for z in (-1.21, -.19, .017):
            band("Gallery", tower, r, z, .27, .14, brass, 48)
        spindle("Finial", tower, .058, r-.18, r+.78, gold, 10)
        ball("Obstruction light", (0, 0, r+.83), .073, red, tower, 12)
        lamp("Auxiliary uplight", (x-r, y-r-.76, h+.1), (.087, .47, 1), 29, (x, y, h+.81))
    forest()
    lamp("Village wash", (1.43, 30.87, 8.21), (.16, .47, 1), 126, (0, 37.35, 5.1))
    lamp("West ridge light", (-8.86, 10.34, 6.27), (.12, .42, 1), 151, (-10.07, 15.68, 3.61))
    lamp("West tower wash", (-15.71, 19.66, 2.86), (1, .47, .132), 98, (-18.15, 22.31, 3.51))


def masonry():
    group("03  /  Brass-inlaid basalt terrace")
    spindle("Foundation", None, 12.5, -2, -.116, rock, 128)
    for i in range(-11, 12):
        for j in range(-7, 11):
            x, y = i*1.09+.545*(j%2), j*1.06
            if x*x + y*y < 142:
                box("Honed basalt", (x, y, -.069), (1.075, 1.044, .135),
                    slate if (i-j)%5 else diorite, .012)
    # The deck's offset pivot puts the inlaid compass in front of the desk.
    compass = node("Brass wind rose", (0, -2.246, 0))
    spindle("Recess", compass, 1.55, -.02, .007, black, 128)
    for r, width, mat in ((.224, .049, brass), (.29, .018, gold), (.91, .014, copper),
                          (1.081, .027, gold), (1.28, .016, gold), (1.34, .078, brass),
                          (1.511, .024, brass), (1.72, .028, brass)):
        band("Inlaid brass", compass, r, .011, width, .013, mat, 144)
    dial_marks(compass, 1.266, .018, 120, .138, .015, brass, cream)
    for i in range(16):
        a = i*pi/8
        limit = 1.068 if not i%4 else .832 if not i%2 else .651
        for sign in (-1, 1):
            points = [polar(limit, a, .024), polar(.28, a+sign*.193, .024), polar(.28, a, .024)]
            surface("Wind rose", points, [(0, 1, 2) if sign>0 else (0, 2, 1)],
                    copper if sign>0 else gold, compass)
    for i, label in enumerate("NESW"):
        a = pi/2-i*pi/2
        text(label, polar(1.436, a, .019), .133, cream, compass)
    # The second datum is the orrery's carriage rail, crossing the foreground.
    track = node("Transit rails", (0, 3.76, 0))
    for r, width, mat in ((5.91, .048, copper), (6.06, .031, gold), (6.37, .027, brass),
                          (6.593, .204, dark_metal), (6.67, .042, gold), (6.973, .032, brass),
                          (7.031, .024, brass), (8.331, .071, brass)):
        # Split the rail to leave the wind rose unbroken.
        for sign in (-1, 1):
            segment("Transit rail", track, r-width/2, r+width/2, -.016, .013, mat,
                    -pi/2+.306 if sign == 1 else -pi-.1, pi/2-.206, 72)
    for sign in (-1, 1):
        for k in range(39):
            a = -pi/2+sign*(.354+.0294*k)
            if k%7 == 0:
                segment("Aisle light", track, 6.547, 6.615, .014, .023, amber, a-.039, .078, 6)
            radial("Expansion joint", track, a, 6.835, .009,
                   (.231 if k%3 == 0 else .094, .028, .015), brass)
        for r in (6.54, 8.331):
            radial("End stop", track, -pi/2+sign*.307, r, .017,
                   (1.12 if r < 8 else .144, .047, .023), brass)


def arch():
    group("13  /  North meridian · arch and ribs")
    arc = node("Great arch", (0, 1.17, 1.083), (pi/2, 0, 0))
    arc.scale = (1.036, 1.023, 1)
    for r, width, depth, mat in ((7.52, .17, .29, blue), (7.68, .12, .47, brass),
                                   (7.411, .046, .189, amber), (8.16, .15, .31, copper)):
        segment("Arched truss", arc, r, r+width, -depth/2, depth/2, mat, 0, pi, 128)
    for i in range(64):
        a = pi*i/64
        tube("Lattice", polar(7.77, a, .071), polar(8.18, a+pi/64, .071), .042, brass, 8, arc)
        tube("Lattice", polar(7.77, a+pi/64, .071), polar(8.18, a, .071), .035, blue, 8, arc)
        if i % 2 == 0:
            tube("Boss", polar(7.59, a, .133), polar(7.59, a, .196), .063, gold, 8, arc)
    for sign in (-1, 1):
        x = sign*7.94
        tower = node("Gantry", (x, 1.18, 0))
        for r, z, h, mat in ((.77, .124, .248, rock), (.636, .301, .109, brass), (.565, .422, .133, copper),
                             (.494, .894, .96, blue), (.53, 1.386, .127, brass), (.411, 1.742, .677, black),
                             (.464, 2.14, .18, copper), (.333, 2.494, .552, blue)):
            spindle("Arch pier", tower, r, z-h/2, z+h/2, mat, 16)
        for j in range(12):
            a = j*tau/12
            radial("Flute", tower, a, .493, .89, (.087, .137, .789), brass, .033)
            radial("Diffuser", tower, a, .415, 1.746, (.02, .139, .487), warm_glass)
        for j in range(3):
            path("Signal cable", [(x-sign*(.31+t*1.61), 1.01-2.21*t, 2.19-j*.096-1.59*t-.4*sin(t*pi))
                                  for t in np.linspace(0, 1, 25)], .042, black if j != 1 else copper)
        lamp("Entrance sconce", (x-sign*.68, .924, 1.654), (1, .39, .14), 15)
        lamp("Arch uplight", (sign*6.52, -.48, 3.447), (.24, .69, 1), 69, (sign*6.31, 1, 5.11))


def railings():
    group("14  /  West gallery · railing and steam pipes")
    for sign in (-1, 1):
        last = None
        for i in range(11):
            a = -.24+i*.149
            x, y = sign*(6.515*cos(a)+.762), .81+7.58*sin(a)
            p = node("Baluster", (x, y, 0))
            spindle("Stanchion", p, .068, 0, 1.176, dark_metal, 12)
            for z in (.1, .874, 1.115):
                spindle("Ferrule", p, .101, z-.035, z+.036, brass, 12)
            if last:
                for z, r in ((.192, .036), (.859, .029), (1.11, .055)):
                    tube("Gallery rail", (*last, z), (x, y, z), r, brass, 12)
                tube("Cross brace", (*last, .217), (x, y, .839), .021, copper, 8)
                tube("Cross brace", (*last, .839), (x, y, .217), .021, copper, 8)
            if i % 3 == 0:
                spindle("Lantern", p, .145, 1.17, 1.478, window, 8)
                for z in (1.142, 1.475):
                    spindle("Lantern trim", p, .18, z-.049, z+.03, copper, 8)
                for k in range(6):
                    tube("Cage", polar(.138, k*tau/6, 1.165), polar(.138, k*tau/6, 1.491), .018, brass, 6, p)
                ball("Acorn", (0, 0, 1.535), .073, gold, p, 12)
            last = x, y
        vent = node("Purge valve", (sign*5.992, -1.226, 0))
        spindle("Cast pedestal", vent, .343, .02, .679, blue)
        for z in (.047, .149, .553, .652):
            spindle("Bands", vent, .379, z, z+.043, brass)
        spindle("Heat shield", vent, .259, .693, 1.323, copper)
        for z in (.798, .89, .982, 1.074, 1.166):
            spindle("Radiator", vent, .298, z, z+.041, dark_metal)
        spindle("Neck", vent, .196, 1.323, 1.465, blue)
        band("Flare", vent, .195, 1.444, .12, .093, brass, 48, .023)
        spindle("Grille", vent, .153, 1.46, 1.474, black, 24)
        for i in range(12):
            radial("Strainer", vent, tau*i/12, .09, 1.476, (.15, .014, .017), gold)
            radial("Window", vent, tau*i/12, .343, .359, (.019, .075, .261), warm_glass)
        for z in (.215, .489, 1.279):
            ring("Pinstripe", (0, 0, z), .357 if z < 1 else .267, .015, gold, vent)
        exhaust = node("Exhaust", (0, 0, 1.505), parent=vent)
        exhaust.rayscape.role = "STEAM"
        exhaust.rayscape.height, exhaust.rayscape.radius = 1.32, .119
        lamp("Deck wash", (sign*5.674, -1.595, .526), (1, .46, .145), 7.93)


def setup():
    group("15  /  Blue hour · illumination and camera")
    lamp("Blue hour", (-2.68, -4.27, 8.13), (.37, .64, 1), 508, (0, 0, 1.62))
    lamp("Reflected copper", (-5.58, -3.21, 2.77), (1, .47, .173), 43, (-3.75, 0, 1.559))
    lamp("Brass relief", (4.87, -3.088, 3.11), (1, .576, .268), 51, (4, -.18, 1.345))
    lamp("Glow behind the desk", (0, 2.9, 2.76), (.097, .36, 1), 81)
    camera = create("Meridian", bpy.data.cameras.new("Full frame"), (0, -12.82, 3.22))
    view = Vector((0, 0, 2.82)) - camera.location
    camera.rotation_euler = view.to_track_quat("-Z", "Y").to_euler()
    camera.data.lens = 31.5
    camera.data.clip_end = 200
    camera.data.sensor_fit = "HORIZONTAL"
    camera.data.sensor_width = (36**2 + 24**2)**0.5 * 16 / (16**2 + 9**2)**0.5
    scene.camera = camera
    settings = scene.rayscape
    settings.identifier = IDENTIFIER
    settings.version = "2.0.0"
    settings.title, settings.author = "星轨观测站", "LightRhymes"
    settings.distance, settings.sweep, settings.period = view.length, 3.1, 58
    settings.board = 4.91 / 1.73
    settings.script = bpy.data.texts.new("scene.js")
    settings.script.write(SCRIPT)
    for key, label in (("orbitalSpeed", "公转速度"), ("drift", "星核浮动")):
        param = settings.parameters.add()
        param.key, param.label = key, label
    scene.world = bpy.data.worlds.new("Blue hour")
    if bpy.app.version < (5, 0, 0):
        scene.world.use_nodes = True
    # Blender's authoring preview has its own dusk gradient. The app
    # supplies a dynamic sky using its selected weather and local time.
    nodes = scene.world.node_tree.nodes
    link = scene.world.node_tree.links.new
    bg = nodes.get("Background")
    coord = nodes.new("ShaderNodeTexCoord")
    coord.location = (-1140, 150)
    axis = nodes.new("ShaderNodeSeparateXYZ")
    axis.location = (-925, 150)
    link(coord.outputs["Generated"], axis.inputs[0])
    scale = nodes.new("ShaderNodeMapRange")
    scale.location = (-713, 150)
    scale.inputs["From Min"].default_value = 0.04
    scale.inputs["From Max"].default_value = 0.285
    link(axis.outputs["Z"], scale.inputs["Value"])
    ramp = nodes.new("ShaderNodeValToRGB")
    ramp.location = (-515, 150)
    ramp.color_ramp.elements[0].color = (0.71, 0.203, 0.074, 1)
    ramp.color_ramp.elements[1].color = (0.005, 0.014, 0.069, 1)
    ramp.color_ramp.elements.new(0.45).color = (0.067, 0.123, 0.29, 1)
    link(scale.outputs["Result"], ramp.inputs["Fac"])
    link(ramp.outputs["Color"], bg.inputs["Color"])
    scene.render.engine = "CYCLES"
    scene.cycles.samples = 16
    scene.cycles.use_denoising = True
    scene.render.resolution_x, scene.render.resolution_y = 1600, 900
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGB"
    for area in bpy.context.screen.areas:
        if area.type == "VIEW_3D":
            space = area.spaces.active
            space.region_3d.view_perspective = "CAMERA"
            space.overlay.show_overlays = False
            space.shading.color_type = "MATERIAL"


def preview(output, lectern, recorder, analyzer):
    group("Preview only")
    text("C E L E S T I A L    T I D E S", (0, .289, .083), .292, cream, lectern)
    text("T H E    M E R I D I A N    S E S S I O N S", (0, -.928, .084), .121, cyan, lectern)
    text("Celestial Tides", (0, -.579, .082), .137, cream, recorder)
    text("Observatory", (0, -.838, .081), .119, cyan, recorder)
    ball("Planet", (0, .283, .091), .258, copper, recorder, 32)
    ring("Orbit", (0, .283, .113), .428, .012, amber, recorder, (1.25, 0, .422), 80)
    for i in range(19):
        for j in range(int(3.2 + 1.9*sin(i*.68))):
            box("LED", (-.998+i*.111, .322+j*.117, .088), (.085, .089, .013), cream if i<9 else cyan, parent=analyzer)
    with tempfile.TemporaryDirectory(dir=output) as tmp:
        path = str(Path(tmp) / "preview.png")
        bpy.ops.render.render()
        bpy.data.images["Render Result"].save_render(path, scene=scene)
        image = bpy.data.images.load(path)
        image.pack()
        image.filepath = "//preview.png"
        scene.rayscape.preview = image
    for obj in list(collection.objects):
        bpy.data.objects.remove(obj, do_unlink=True)
    bpy.data.collections.remove(collection)
    bpy.context.view_layer.update()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path, help="parent of the .blend and community.* package")
    parser.add_argument("--preview", action="store_true")
    args = parser.parse_args(sys.argv[sys.argv.index("--") + 1:])
    if not bpy.app.background or bpy.data.filepath:
        raise RuntimeError("Use background Blender with --factory-startup and no input file")
    parent = exporter.output_parent(args.output)
    project = parent / "Observatory.blend"
    package = parent / IDENTIFIER
    if exporter.path_exists(project) or exporter.path_exists(package, directory=True):
        raise FileExistsError("Observatory.blend or its package already exists. Choose a fresh output directory.")
    bpy.ops.wm.read_factory_settings(use_empty=True)
    exporter.register()
    scene = bpy.context.scene

    black = material("Blued steel", (.013, .023, .041), 16, metal=.45, rough=.31)
    blue = material("Marine enamel", (.021, .09, .129), 13, metal=.247, rough=.326)
    slate = material("Slate", (.068, .112, .148), 9, metal=.28, rough=.369)
    diorite = material("Diorite", (.119, .169, .206), 9, metal=.26, rough=.386)
    rock = material("Schist", (.15, .184, .211), 14, rough=.81)
    brass = material("Antique brass", (.734, .361, .114), 16, metal=.735, rough=.303)
    gold = material("Champagne gold", (.909, .619, .276), 16, metal=.736, rough=.216)
    copper = material("Hewn copper", (.384, .142, .073), 15, metal=.585, rough=.422)
    dark_metal = material("Cast iron", (.038, .063, .086), 15, metal=.685, rough=.453)
    patina = material("Salt patina", (.058, .296, .277), 16, metal=.479, rough=.422)
    verdigris = material("Verdigris", (.108, .374, .342), 15, metal=.402, rough=.442)
    ice = material("Ivory ceramic", (.669, .707, .732), 13, metal=.12, rough=.253)
    lens = material("Coated optics", (.021, .103, .283), 13, metal=.61, rough=.126)
    amber = material("Solar rim", (1, .342, .067), 3, 1.49)
    cyan = material("Ice blue", (.108, .617, .938), 3, 1.26)
    cream = material("Ivory indices", (1, .66, .293), 3, .87)
    red = material("Red glass", (1, .023, .009), 3, 1.92)
    window = material("Lantern", (.879, .421, .172), 3, .623)
    warm_glass = material("Tungsten", (.996, .272, .064), 3, .409)
    cool_glass = material("Iced glass", (.226, .567, .683), 3, .446)
    star_map = chart()

    mountains()
    valley()
    masonry()
    armillary()
    observatory()
    lectern = receiver()
    recorder = album_console()
    analyzer = spectrometer()
    arch()
    railings()
    setup()
    if args.preview:
        preview(parent, lectern, recorder, analyzer)
    bpy.context.view_layer.update()
    with tempfile.TemporaryDirectory(dir=parent, prefix=".observatory-") as tmp:
        draft = Path(tmp) / project.name
        bpy.ops.wm.save_as_mainfile(filepath=str(draft), compress=True, copy=True)
        folder, vertices, triangles = exporter.export_scene(bpy.context, tmp)
        # Create the final names only after generation. An author may have
        # saved a project or published another package during the render.
        with draft.open("rb") as source, project.open("xb") as dest:
            dest.write(source.read())
        folder.rename(package)
    print(f"Exported {package}: {vertices} vertices, {triangles} triangles")
