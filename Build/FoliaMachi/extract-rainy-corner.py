"""Extract the selected RainyCorner detail meshes using Blender in background mode."""

import json
import hashlib
import math
import pathlib
import sys

import bpy
from mathutils import Matrix, Vector


def starts(name, *prefixes):
    return name.startswith(prefixes)


def classify(obj):
    name = obj.name
    center = sum((Vector(corner) for corner in obj.bound_box), Vector()) / 8
    center = obj.matrix_world @ center
    x = center.x
    if starts(name, "Vending", "RC Vending", "Coin slot", "Coin return") and -3.94 < x < -3:
        if not starts(name, "Vending cold drink sign"):
            return "vending"
    if starts(name, "Gondola shelf", "Shelf upright", "Shelf price strip") and -.2 < x < 1.4:
        return "shelf"
    if starts(name, "Refrigerated shelf") and .9 < x < 1.2 and .4 < center.z < .5:
        return "fridgeRack"
    if starts(name, "Fridge door handle") and 1.4 < x < 1.6:
        return "fridgeHandle"
    # The customer display is a separate swivel mount in shops.py.
    if starts(name, "Cash counter", "Coffee "):
        return "counter"
    if starts(name, "Outdoor AC condenser", "AC grille slat", "AC fan concentric", "RC AC grounded", "RC AC isolation"):
        return "ac"
    if starts(name, "Street lamp ", "Streetlamp head", "Amber streetlamp diffuser", "RC Streetlamp ground flange"):
        return "lamp"
    if starts(name, "RC Bicycle"):
        return "bike"
    return None


def surface(material):
    node = next((node for node in material.node_tree.nodes if node.type == "BSDF_PRINCIPLED"), None)
    if node is None:
        return {"roughness": .72, "metalness": 0}
    values = {"roughness": node.inputs["Roughness"].default_value, "metalness": node.inputs["Metallic"].default_value}
    strength = node.inputs["Emission Strength"].default_value
    emission = [value * strength for value in node.inputs["Emission Color"].default_value[:3]]
    if any(emission):
        values["emission"] = emission
        values["baseColor"] = list(node.inputs["Base Color"].default_value[:3])
    return values


def extract():
    scene = bpy.context.scene
    depsgraph = bpy.context.evaluated_depsgraph_get()
    bike_basis = scene.objects["RC Bicycle complete assembly"].matrix_world.inverted()
    # (Blender x, y, z) -> right-handed Three.js (x, z, -y).
    y_up = Matrix(((1., 0., 0., 0.), (0., 0., 1., 0.),
                   (0., -1., 0., 0.), (0., 0., 0., 1.)))
    source_triangles = {}
    exported_triangles = {}
    groups = {}
    for obj in sorted(scene.objects, key=lambda item: item.name):
        category = classify(obj)
        if not category or obj.type not in {"MESH", "CURVE"}:
            continue
        evaluated = obj.evaluated_get(depsgraph)
        mesh = evaluated.to_mesh()
        mesh.calc_loop_triangles()
        triangles = len(mesh.loop_triangles)
        source_triangles[category] = source_triangles.get(category, 0) + triangles
        transform = y_up @ obj.matrix_world
        if category == "bike":
            transform = y_up @ bike_basis @ obj.matrix_world
        if category == "ac":
            transform = Matrix.Rotation(-math.pi / 2, 4, "Y") @ transform
        if category == "lamp":
            transform = Matrix.Rotation(math.pi, 4, "Y") @ transform
        normal_transform = transform.to_3x3().inverted_safe().transposed()
        buckets = groups.setdefault(category, {})
        positions = [transform @ vertex.co for vertex in mesh.vertices]
        for triangle in mesh.loop_triangles:
            material = mesh.materials[triangle.material_index]
            name = material.name
            bucket = buckets.get(name)
            if bucket is None:
                bucket = {"positions": [], "normals": [], "indices": [], "lookup": {}, "surface": surface(material)}
                buckets[name] = bucket
            exported_triangles[category] = exported_triangles.get(category, 0) + 1
            face_normal = (normal_transform @ triangle.normal).normalized()
            for loop, index in zip(triangle.loops, triangle.vertices):
                point = positions[index]
                column = (normal_transform @ mesh.corner_normals[loop].vector).normalized()
                # A few tight bevels on the original bicycle smooth across
                # opposing faces. Split the loop there so its normal stays
                # on the visible side after the nonuniform fit to the stand.
                if column.dot(face_normal) <= 0:
                    column = face_normal
                key = tuple(round(float(value), 7) for value in (*point, *column))
                vertex = bucket["lookup"].get(key)
                if vertex is None:
                    vertex = len(bucket["positions"]) // 3
                    bucket["lookup"][key] = vertex
                    bucket["positions"].extend(key[:3])
                    bucket["normals"].extend(key[3:])
                bucket["indices"].append(vertex)
        evaluated.to_mesh_clear()
    for buckets in groups.values():
        for bucket in buckets.values():
            del bucket["lookup"]
    return {
        "groups": groups,
        "sourceTriangles": source_triangles,
        "exportedTriangles": exported_triangles,
        "blenderVersion": bpy.app.version_string,
    }


if __name__ == "__main__":
    output = pathlib.Path(sys.argv[sys.argv.index("--") + 1])
    expected = "c5855948c62434784deb3c7bf817a6ade98f81815093b79b00b0862ef4f4e01b"
    with pathlib.Path(bpy.data.filepath).open("rb") as input_stream:
        if hashlib.file_digest(input_stream, "sha256").hexdigest() != expected:
            raise RuntimeError("RainyCorner.blend does not match the pinned source.")
    result = extract()
    output.write_text(json.dumps(result, separators=(",", ":")), encoding="utf8")
    print(json.dumps({key: result[key] for key in ("sourceTriangles", "exportedTriangles", "blenderVersion")}))
