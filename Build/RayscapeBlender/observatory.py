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


def chart():
    # Two projections of the armillary's engraved ecliptic, in cyanotype ink.
    w, h = 512, 256
    y, x = np.mgrid[-1:1:h*1j, -2:2:w*1j]
    radius = np.hypot(abs(x) - 1, y)
    angle = np.arctan2(y, abs(x) - 1)
    dial = ((abs(np.sin(6 * angle)) < 0.035) | (abs(np.sin(14 * radius)) < 0.05))
    ticks = (radius > 0.77) & (abs(np.sin(60 * angle)) < 0.2)
    mask = (radius < 0.91) & (dial | ticks)
    orbit = abs(y - 0.55 * np.sin(x * pi)) < 0.013
    rgba = np.zeros((h, w, 4), dtype=np.float32)
    rgba[:] = (0.008, 0.045, 0.07, 1)
    rgba[mask] = (0.12, 0.56, 0.63, 1)
    rgba[orbit] = (1, 0.58, 0.18, 1)
    for i in range(24):
        cx = 0.78 * sin(19 * i) + (-1 if i % 2 else 1)
        cy = 0.69 * cos(7 * i)
        rgba[(x - cx)**2 + (y - cy)**2 < 0.0007] = (1, 0.87, 0.69, 1)
    image = bpy.data.images.new("Transit chart · embedded", width=w, height=h, alpha=True)
    image.pixels.foreach_set(rgba.ravel())
    image.update()
    image.pack()
    return image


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
                                  radius1=1, radius2=1 if kind == "Tube" else 0, depth=1)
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
        modifier.width, modifier.segments = bevel, 3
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


def ring(name, pos, radius, wire, mat, tilt=(0, 0, 0), parent=None):
    data = bpy.data.curves.new(name, "CURVE")
    data.dimensions = "3D"
    data.bevel_depth = wire
    data.bevel_resolution = 1
    data.materials.append(mat)
    path = data.splines.new("POLY")
    count = 128 if radius >= 1 else 64
    path.points.add(count - 1)
    for i, p in enumerate(path.points):
        a = tau * i / count
        p.co = (radius * cos(a), radius * sin(a), 0, 1)
    path.use_cyclic_u = True
    obj = create(name, data, pos, parent)
    obj.rotation_euler = tilt
    return obj


def panel(name, x, y, z, w, h, mat):
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata([(-w / 2, 0, -h / 2), (w / 2, 0, -h / 2),
                      (w / 2, 0, h / 2), (-w / 2, 0, h / 2)], [], [(0, 1, 2, 3)])
    uv = mesh.uv_layers.new(name="Display")
    for loop, point in zip(uv.uv, [(0, 0), (1, 0), (1, 1), (0, 1)]):
        loop.vector = point
    mesh.materials.append(mat)
    return create(name, mesh, (x, y, z))


def text(body, pos, size, mat):
    data = bpy.data.curves.new(body, "FONT")
    data.body = body
    data.size = size
    data.align_x, data.align_y = "CENTER", "CENTER"
    data.space_character = 1.15
    data.materials.append(mat)
    obj = create(body, data, pos)
    obj.rotation_euler.x = pi / 2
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


def landscape():
    group("01  /  Alpine ridges")
    rng = random.Random(481)
    for layer, distance in enumerate((28, 44, 67)):
        vertices, faces = [], []
        for i in range(61):
            x = (i - 30) * distance / 16
            z = distance * (0.055 + layer * 0.049 + 0.054 * sin(i * 0.81 + layer) + rng.uniform(-0.044, 0.044))
            y = distance + rng.uniform(-1, 1)
            vertices.extend([(x, y - 7, -9), (x, y - 2, z * rng.uniform(0.62, 0.91)), (x, y, z)])
            if i:
                k = 3 * i
                for a in (k, k + 1):
                    faces.extend([(a - 3, a, a - 2), (a - 2, a, a + 1)])
        mesh = bpy.data.meshes.new("Peaks")
        mesh.from_pydata(vertices, [], faces)
        mesh.materials.append(material(f"Blue schist {layer}", (0.04, 0.079, 0.14 + 0.04 * layer)))
        mesh.materials.append(ice)
        for i, poly in enumerate(mesh.polygons):
            poly.material_index = int(i % 4 >= 2 and layer > 0)
        create(f"Range {layer + 1}", mesh, (0, 0, 0))
    fir = material("Alpine spruce", (0.013, 0.049, 0.043))
    for i in range(80):
        x, y, height = rng.uniform(-26, 26), rng.uniform(11, 19), rng.uniform(2, 9)
        for j in range(3):
            obj = create("Spruce", primitive("Cone", fir, 7), (x, y, height * (0.2 * j + 0.13) - 2))
            r = height * (0.17 - 0.033 * j)
            obj.scale = (r, r, height * 0.55)


def platform():
    group("02  /  Meridian deck")
    basalt = material("Basalt", (0.085, 0.115, 0.15), 9, rough=0.63)
    tube("Rotunda", (0, 0, -3.6), (0, 0, -0.03), 10, basalt, 96)
    for i in range(-7, 8):
        for j in range(-7, 8):
            if i*i + j*j < 53:
                box("Inlaid paver", (i * 1.25, j * 1.25, -0.044), (1.238, 1.238, 0.088), slate)
    for r in (3.85, 3.94, 5.5, 6.42, 6.48):
        ring("Azimuth circles", (0, 0, 0), r, 0.023, brass)
    for i in range(120):
        a = tau * i / 120
        tick = box("Deck ticks", (6.2 * sin(a), 6.2 * cos(a), 0.004),
                   (0.032, 0.33 if i % 5 == 0 else 0.12, 0.009), amber if i % 15 == 0 else brass)
        tick.rotation_euler.z = -a
    for i in range(25):
        a = (i - 12) * pi / 19
        x, y = 9.25 * sin(a), 9.25 * cos(a)
        tube("Baluster", (x, y, -0.1), (x, y, 1.02), 0.05, blue)
        if i % 3 == 0:
            ball("Guide light", (x, y, 1.12), 0.115, amber, sides=12)
        if i > 0:
            for h in (0.48, 1):
                tube("Safety rail", (*previous, h), (x, y, h), 0.04, brass, 12)
        previous = x, y
    for side in (-1, 1):
        x, y = 6.56 * side, -2.35
        tube("Footing", (x, y, 0), (x, y, 1.18), 0.27, blue)
        for j in range(5):
            ring("Vent collar", (x, y, 0.23 + 0.17 * j), 0.285, 0.027, brass)
        ring("Vent light", (x, y, 1.18), 0.265, 0.036, amber)
        steam = create("Exhaust", None, (x, y, 1.24))
        steam.rayscape.role = "STEAM"
        steam.rayscape.height, steam.rayscape.radius = 1.4, 0.13
        lamp("Deck wash", (x, y - 0.57, 0.77), (1, 0.38, 0.1), 19)


def domes():
    group("03  /  Observatory wings")
    for side in (-1, 1):
        x, y = side * 7.72, 5.3
        tube("Drum", (x, y, -2), (x, y, 3.64), 2.58, blue, 64)
        ball("Silver dome", (x, y, 3.48), 2.56, ice, sides=48)
        for z, r, mat in ((1.97, 2.59, brass), (2.2, 2.625, cyan), (3.53, 2.62, brass),
                          (3.68, 2.62, blue), (4.6, 2.324, brass), (5.41, 1.7, brass)):
            ring("Shutter track", (x, y, z), r, 0.042, mat)
        for j in range(16):
            a = tau * j / 16
            ring("Dome rib", (x, y, 3.48), 2.562, 0.018, blue, (pi / 2, 0, a / 2))
            obj = box("Clerestory", (x + 2.56 * sin(a), y - 2.56 * cos(a), 2.85),
                      (0.87, 0.1, 0.91), amber if j % 3 else slate, 0.04)
            obj.rotation_euler.z = a
        ring("Crown", (x, y, 6), 0.48, 0.072, blue)
        tube("Weather mast", (x, y, 5.95), (x, y, 6.83), 0.06, brass)
        ball("Beacon", (x, y, 6.87), 0.105, amber)
        lamp("Dome wash", (x - side, y - 3.7, 4.67), (0.24, 0.52, 1), 122)


def armillary():
    group("04  /  Celestial instrument")
    center = (0, 3.5, 5.58)
    tube("Spindle", (0, 3.5, 0), (0, 3.5, 3.04), 0.43, brass)
    for z, r in ((0.24, 1.9), (0.53, 1.5), (0.83, 0.95), (2.56, 0.72), (2.87, 0.55)):
        tube("Turntable", (0, 3.5, z - 0.26), (0, 3.5, z), r, blue, 48)
        ring("Trim", (0, 3.5, z), r, 0.043, brass)
    for radius, wire, mat in ((2.78, 0.085, brass), (2.67, 0.019, amber), (2.42, 0.022, brass)):
        ring("Meridian", center, radius, wire, mat, (pi / 2, 0, 0))
    for i in range(96):
        a = i * tau / 96
        tick = box("Clock division", (2.55 * sin(a), 3.5, 5.58 + 2.55 * cos(a)),
                   (0.03, 0.044, 0.23 if i % 4 == 0 else 0.084), amber if i % 4 == 0 else brass)
        tick.rotation_euler.y = a
    orbit = create("Ecliptic", None, center)
    orbit.rayscape.role, orbit.rayscape.order, orbit.rayscape.axis = "ACTOR", 0, (0, 1, 0)
    for i, (radius, angle, tilt) in enumerate(((2.17, 0.35, -0.6), (1.78, -0.4, 0.53), (1.24, 1.2, -0.3))):
        pose = (angle, tilt, 0)
        hoop = ring("Ecliptic orbit", (0, 0, 0), radius, 0.038, brass, pose, orbit)
        ring("Light filament", (0, 0, 0), radius - 0.075, 0.012, cyan, pose, orbit)
        local = hoop.rotation_euler.to_matrix() @ Vector((radius * (-1)**i, 0, 0))
        ball("Wandering star", local, 0.19 + i * 0.05, (cyan, amber, ice)[i], orbit)
        ring("Planet ring", local, 0.33 + i * 0.05, 0.019, amber, pose, orbit)
    core = create("Polar star", None, center)
    core.rayscape.role, core.rayscape.order, core.rayscape.speed = "ACTOR", 1, 0.32
    ball("Aureole", (0, 0, 0), 0.56, amber, core, 32)
    for i in range(8):
        ring("Solar ribs", (0, 0, 0), 0.597, 0.019, brass, (pi / 2, 0, i * pi / 8), core)
    ring("Solar equator", (0, 0, 0), 0.61, 0.031, brass, parent=core)
    lamp("Solar halo", (0, 2.6, 5.61), (1, 0.45, 0.13), 74)
    for i in range(19):
        a = (i - 9) * pi / 25
        x, z = 3.13 * sin(a), 5.58 + 3.13 * cos(a)
        mat = material(f"Pitch {i + 1:02}", (0.21 + i / 25, 0.85 - i / 40, 1 - i / 24), 23, 2.5)
        mat.rayscape.column = i + 1
        tube("Spectral pointer", (2.8 * sin(a), 3.5, 5.58 + 2.8 * cos(a)), (x, 3.5, z), 0.027, brass, 8)
        ball("Pulse", (x, 3.5, z), 0.092 if i % 3 else 0.137, mat, sides=12)


def telescope():
    group("05  /  Refractor")
    pivot = Vector((-4.5, 0.3, 3.83))
    forward = Vector((-0.68, -0.5, 0.54)).normalized()
    for i in range(3):
        a = tau * i / 3
        base = Vector((pivot.x + 1.26 * sin(a), pivot.y + 1.26 * cos(a), 0))
        tube("Tripod", base, pivot, 0.113, brass)
        tube("Foot", base, base.lerp(pivot, 0.16), 0.15, blue)
    tube("Equatorial mount", pivot - Vector((0, 0, 0.82)), pivot, 0.38, blue)
    for start, end, r, mat in ((-1.46, -0.85, 0.14, blue), (-1.38, -1.31, 0.17, amber),
                               (-1, -0.6, 0.25, brass), (-0.76, 1.58, 0.47, ice),
                               (-0.74, -0.53, 0.51, blue), (-0.22, 0.21, 0.57, brass),
                               (0.28, 0.36, 0.49, blue), (1.02, 1.28, 0.55, brass),
                               (1.28, 1.89, 0.71, blue), (1.84, 1.93, 0.74, brass),
                               (1.93, 1.96, 0.68, slate), (1.96, 1.97, 0.59, cyan),
                               (1.97, 1.98, 0.54, lens)):
        tube("Refractor", pivot + start * forward, pivot + end * forward, r, mat, 48)
    for i in range(5):
        tip = pivot + forward * (1.33 + 0.093 * i)
        tube("Baffle", tip, tip + forward * 0.032, 0.72, brass, 48)
    tube("Counterweight shaft", pivot, pivot + Vector((0.61, -0.52, -1)), 0.069, brass)
    ball("Counterweight", pivot + Vector((0.61, -0.52, -1)), 0.23, blue)


def console():
    group("06  /  Lyric receiver")
    lyric = material("Lyrics", (0.01, 0.029, 0.05), 2)
    translated = material("Translation", (0.015, 0.066, 0.09), 6)
    spectrum = material("Photometer", (0.026, 0.039, 0.07), 20)
    spectrum.rayscape.palette = "1"
    chart_mat = material("Transit atlas", (0.04, 0.12, 0.22), 5, 1.4, image=chart())
    y = -0.58
    box("Cast housing", (0, y, 1.94), (6.16, 0.66, 3.16), blue, 0.16)
    box("Weather shield", (0, y, 3.52), (6.31, 0.86, 0.114), brass, 0.046).rayscape.role = "ROOF"
    box("Back plate", (0, y - 0.34, 1.94), (5.91, 0.05, 2.88), brass, 0.024)
    panel("Lyrics", 0, y - 0.372, 2.314, 5.78, 2.035, lyric)
    panel("Translation", 0, y - 0.372, 0.926, 5.78, 0.578, translated)
    for side in (-1, 1):
        box("Receiver foot", (side * 2.62, y, 0.255), (0.54, 0.86, 0.51), brass, 0.07)
        box("Calibration lamp", (side * 3.01, y - 0.322, 1.96), (0.047, 0.041, 2.49), cyan)
        lamp("Inlay bounce", (2.03 * side, y - 0.58, 0.42), (0.18, 0.68, 1), 12)
    text("A S T R A    /    0 7", (0, y - 0.431, 3.525), 0.098, amber)

    group("07  /  Media console")
    album = material("Album", (0.019, 0.06, 0.09), 7, 1.75)
    album.rayscape.overlay = "COVER"
    title = material("Track", (0.016, 0.036, 0.05), 7, 2)
    title.rayscape.overlay = "TITLE"
    artist = material("Musician", (0.016, 0.036, 0.05), 7, 2)
    artist.rayscape.overlay = "ARTIST"
    x = -4.54
    box("Record sleeve", (x, y, 1.49), (2.5, 0.61, 2.9), blue, 0.12)
    box("Album trim", (x, y - 0.305, 1.89), (1.95, 0.04, 1.95), brass)
    panel("Artwork", x, y - 0.332, 1.89, 1.86, 1.86, album)
    panel("Now playing", x, y - 0.317, 0.652, 2.21, 0.306, title)
    panel("Artist", x, y - 0.317, 0.29, 2.13, 0.30, artist)
    for side in (-1, 1):
        for j in range(8):
            box("Recorder grille", (x + side * 1.09, y - 0.305, 1.18 + 0.196 * j),
                (0.09, 0.024, 0.042), amber if j == 7 else slate)
    x = 4.95
    box("Analyzer", (x, y, 1.49), (3.36, 0.61, 2.9), blue, 0.13)
    text("S P E C T R O M E T E R", (x, y - 0.319, 2.689), 0.156, amber)
    box("Spectrum trim", (x, y - 0.31, 2.02), (3.03, 0.057, 0.93), brass)
    panel("Spectrum", x, y - 0.348, 2.02, 2.96, 0.85, spectrum)
    panel("Transit chart", x - 0.43, y - 0.32, 0.858, 1.99, 0.995, chart_mat)
    for j in range(2):
        z = 0.59 + j * 0.59
        tube("Vernier", (x + 1, y - 0.3, z), (x + 1, y - 0.53, z), 0.246, brass)
        tube("Dial", (x + 1, y - 0.53, z), (x + 1, y - 0.55, z), 0.209, slate)
        box("Dial notch", (x + 1, y - 0.56, z + 0.12), (0.03, 0.015, 0.114), cyan)

    group("08  /  Sidereal clock")
    center = (4.84, 1.62, 4.51)
    tube("Pendulum base", (4.84, 1.62, 0), center, 0.26, blue)
    tube("Clock body", center, (4.84, 1.39, 4.51), 1.49, blue, 64)
    for r, wire, mat in ((1.48, 0.087, brass), (1.36, 0.017, cyan), (0.8, 0.021, brass)):
        ring("Hour circle", (4.84, 1.34, 4.51), r, wire, mat, (pi / 2, 0, 0))
    for i in range(60):
        a = tau * i / 60
        tick = box("Second", (4.84 + 1.19 * sin(a), 1.365, 4.51 + 1.19 * cos(a)),
                   (0.027, 0.044, 0.22 if i % 5 == 0 else 0.08), amber if i % 5 == 0 else brass)
        tick.rotation_euler.y = a
    hand = create("Clock hand", None, (4.84, 1.23, 4.51))
    hand.rayscape.role, hand.rayscape.order, hand.rayscape.axis = "ACTOR", 2, (0, 1, 0)
    hand.rayscape.speed = tau / 60
    box("Seconds", (0, 0, 0.39), (0.055, 0.068, 1.62), amber, parent=hand)
    ball("Clock pin", (4.84, 1.22, 4.51), 0.11, brass)
    text("L M T", (4.84, 1.367, 4.07), 0.19, cyan)


def setup():
    group("09  /  Lighting and camera")
    lamp("Moon key", (0, -5, 9), (0.49, 0.71, 1), 810, (0, 0, 1.4))
    lamp("Amber rim", (-6, -3, 4.5), (1, 0.52, 0.15), 155, (-4, 0, 3))
    lamp("Clock key", (6, -2, 5), (1, 0.52, 0.19), 112, (4.8, 1, 4.5))
    camera = create("Meridian", bpy.data.cameras.new("Full frame"), (0, -15.7, 4.7))
    view = Vector((0, 0, 3.22)) - camera.location
    camera.rotation_euler = view.to_track_quat("-Z", "Y").to_euler()
    camera.data.lens = 30.6
    camera.data.sensor_fit = "HORIZONTAL"
    camera.data.sensor_width = (36**2 + 24**2)**0.5 * 16 / (16**2 + 9**2)**0.5
    scene.camera = camera
    settings = scene.rayscape
    settings.identifier = IDENTIFIER
    settings.title, settings.author = "星轨观测站", "LightRhymes"
    settings.distance, settings.sweep, settings.period = view.length, 4.2, 48
    settings.board = 5.78 / 2.035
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
    ramp.color_ramp.elements[0].color = (0.64, 0.183, 0.105, 1)
    ramp.color_ramp.elements[1].color = (0.009, 0.022, 0.099, 1)
    ramp.color_ramp.elements.new(0.45).color = (0.067, 0.123, 0.29, 1)
    link(scale.outputs["Result"], ramp.inputs["Fac"])
    link(ramp.outputs["Color"], bg.inputs["Color"])
    scene.render.engine = "CYCLES"
    scene.cycles.samples = 8
    scene.cycles.use_denoising = True
    scene.render.resolution_x, scene.render.resolution_y = 1280, 720
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGB"
    for area in bpy.context.screen.areas:
        if area.type == "VIEW_3D":
            space = area.spaces.active
            space.region_3d.view_perspective = "CAMERA"
            space.overlay.show_overlays = False
            space.shading.color_type = "MATERIAL"


def preview():
    # Blender has no song or real-time panel textures. Keep illustrative
    # content in its own collection and discard it before saving the scene.
    group("Preview only")
    text("C E L E S T I A L     T I D E S", (0, -0.961, 2.32), 0.30, amber)
    text("T H E    M E R I D I A N    S E S S I O N S", (0, -0.961, 0.93), 0.127, cyan)
    text("Celestial Tides", (-4.54, -0.942, 0.65), 0.17, amber)
    text("Observatory", (-4.54, -0.942, 0.29), 0.15, cyan)
    for i in range(5):
        ring("Album", (-4.54, -0.943, 1.89), 0.31 + i * 0.113, 0.012, cyan, (pi/2, 0, 0))
    ball("Star", (-4.54, -0.946, 1.89), 0.23, amber)
    for i in range(19):
        for j in range(int(3.2 + 1.9 * sin(i * 0.68))):
            box("LED", (3.64 + i * 0.145, -0.943, 1.74 + j * 0.134),
                (0.105, 0.023, 0.098), amber if i < 9 else cyan)
    with tempfile.TemporaryDirectory() as tmp:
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
    blue = material("Deep sea enamel", (0.021, 0.073, 0.112), 13, metal=0.39, rough=0.31)
    slate = material("Slate", (0.048, 0.089, 0.105), 0, metal=0.33, rough=0.32)
    brass = material("Gilded brass", (0.83, 0.43, 0.117), 16, metal=0.79, rough=0.29)
    ice = material("Lunar ceramic", (0.55, 0.67, 0.75), 13, metal=0.21, rough=0.27)
    lens = material("Coated optics", (0.035, 0.17, 0.25), 13, metal=0.88, rough=0.07)
    amber = material("Solar gold", (1, 0.48, 0.135), 3, 3.2)
    cyan = material("Polar ice", (0.082, 0.68, 0.95), 3, 2.25)
    landscape()
    platform()
    domes()
    armillary()
    telescope()
    console()
    setup()
    if args.preview:
        preview()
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
