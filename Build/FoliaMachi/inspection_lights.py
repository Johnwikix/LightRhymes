"""Inspection lights for the Blender source scenes.

Measure the same emitting faces used by the DXR aperture sampler. Cycles
represents each beam with an equal-area rectangular light on the fixture.
The emissive surface itself remains a mesh, even for rounded corners.
"""

from math import acos, pi, sqrt

import bpy
from mathutils import Matrix, Vector, geometry


def panels(scene):
    """Collect static emitting triangles in Blender world space."""
    bpy.context.view_layer.update()
    faces = []
    for obj in scene.objects:
        if obj.type != "MESH" or obj.get("MCH4 Actor", 0):
            continue
        mesh = obj.data
        slots = {i for i, mat in enumerate(mesh.materials) if mat.get("MCH4 Material") in (3, 11, 23)}
        if not slots:
            continue
        mesh.calc_loop_triangles()
        world = obj.matrix_world
        for tri in mesh.loop_triangles:
            if tri.material_index in slots:
                faces.append(tuple(world @ mesh.vertices[v].co for v in tri.vertices))
    return faces


def _aperture(faces, center, axis):
    tolerance = .00025
    candidates = []
    seed = None
    for face in faces:
        if any(min(p[k] for p in face) > center[k] + tolerance or
               max(p[k] for p in face) < center[k] - tolerance for k in range(3)):
            continue
        n = geometry.normal(*face)
        if axis.dot(n) <= 0 or abs(n.dot(center - face[0])) > tolerance:
            continue
        edges = [(face[i], face[(i + 1) % 3]) for i in range(3)]
        if all((b - a).cross(center - a).dot(n) >= -tolerance * (b - a).length for a, b in edges):
            seed, normal = face, n
            break
    if seed is None:
        raise ValueError(f"No emitter under inspection beam {center}")
    for face in faces:
        if face is seed or any(abs(normal.dot(p-center)) > tolerance for p in face):
            continue
        if geometry.normal(*face).dot(normal) > .999:
            candidates.append(face)
    vertices = {tuple(p) for p in seed}
    area = geometry.area_tri(*seed)
    while candidates:
        others = []
        for face in candidates:
            corners = {tuple(p) for p in face}
            if len(corners & vertices) >= 2:
                vertices.update(corners)
                area += geometry.area_tri(*face)
            else:
                others.append(face)
        if len(others) == len(candidates):
            break
        candidates = others
    points = [Vector(p) for p in vertices]
    # Minimize the enclosing rectangle over directions between corners.
    best = float("inf")
    for p in points:
        for q in points:
            if (q - p).length < tolerance:
                continue
            u = (q - p).normalized()
            v = u.cross(normal).normalized()
            x = [u.dot(t) for t in points]
            y = [v.dot(t) for t in points]
            width, height = max(x) - min(x), max(y) - min(y)
            if 0 < width * height < best:
                best = width * height
                shape = (u, v, width, height)
    if not 0 < best < float("inf"):
        raise ValueError(f"Degenerate diffuser at {center}")
    u, v, width, height = shape
    scale = sqrt(area / best)
    return normal, u, v, width * scale, height * scale


def add_light(group, faces, title, center, axis, color, intensity, reach, inner, outer):
    center = Vector(center)
    axis = Vector(axis).normalized()
    n, u, v, width, height = _aperture(faces, center, axis)
    lamp = bpy.data.lights.new(title, "AREA")
    lamp.shape = "RECTANGLE"
    lamp.size, lamp.size_y = width, height
    lamp.color = color
    lamp.spread = 2 * acos(outer)
    lamp.energy = intensity * 2 * pi * (1 - .5 * (inner + outer))
    lamp.use_custom_distance = True
    lamp.cutoff_distance = reach
    obj = bpy.data.objects.new(title, lamp)
    group.objects.link(obj)
    obj.location = center + .00025 * n
    obj.rotation_euler = Matrix((u, v, -n)).transposed().to_euler()
    obj["DXR beam direction"] = list(axis)
    obj["DXR emitting area m2"] = width * height
    return obj
