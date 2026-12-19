"""Editable Poly Haven props. Positions use Y-up metres and the bottom-centre pivot."""

from functools import lru_cache
import json
from pathlib import Path

import bpy
from mathutils import Matrix, Vector
import numpy as np


@lru_cache(maxsize=None)
def _read(asset):
    path = Path(__file__).resolve().parent / "Assets" / "SetDressing.npz"
    with np.load(path, allow_pickle=False) as source:
        slot = source["names"].tolist().index(asset)
        return slot, {key: source[asset + "_" + key] for key in ("vertices", "triangles", "size", "preview", "tint")}


def size(asset, height=None):
    _, data = _read(asset)
    extent = data["size"].astype(float)
    if height is not None:
        extent *= height / extent[1]
    return tuple(float(v) for v in extent)


def _material(asset, slot, data):
    name = "Poly Haven / " + asset
    mat = bpy.data.materials.get(name)
    if mat is not None:
        return mat

    # A packed preview lets the authoring file open without the source repository.
    # The DXR material uses the full colour, AO, normal, roughness and metal maps.
    image = bpy.data.images.new(name, width=512, height=512, alpha=False)
    rgb = data["preview"][::-1].astype(np.float32) / 255
    rgb = np.where(rgb < .04045, rgb / 12.92, ((rgb + .055) / 1.055) ** 2.4) * data["tint"]
    rgba = np.ones((512, 512, 4), np.float32)
    rgba[:, :, :3] = rgb
    image.pixels.foreach_set(rgba.ravel())
    image.pack()
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    texture = mat.node_tree.nodes.new("ShaderNodeTexImage")
    texture.image = image
    texture.location = (-440, 280)
    node = mat.node_tree.nodes.get("Principled BSDF")
    mat.node_tree.links.new(texture.outputs[0], node.inputs["Base Color"])
    color = rgb.mean(axis=(0, 1)).tolist()
    mat.diffuse_color = (*color, 1)
    mat.roughness = .56
    kind = 24 + slot
    mat["MCH4 Material"] = kind
    mat["MCH4 Gain"] = 1.
    mat["Spectrum Band"] = -1
    mat["Spectrum Meter"] = 0
    mat["machi"] = json.dumps(dict(name=name, color=color, roughness=.56, metalness=0., kind=kind,
                                    emission=None, gain=1., neon_band=-1, cells=None, sign_slot=None, overlay_band=None))
    return mat


def _mesh(asset, data, material):
    name = "Poly Haven / " + asset
    mesh = bpy.data.meshes.get(name)
    if mesh is not None:
        return mesh
    vertices, indices = data["vertices"], data["triangles"]
    positions = vertices[:, [0, 2, 1]].copy()
    positions[:, 1] *= -1
    normals = vertices[:, [3, 5, 4]].copy()
    normals[:, 1] *= -1
    uv = vertices[indices.ravel(), 6:8].copy()
    uv[:, 1] = 1 - uv[:, 1]
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(positions.tolist(), [], indices.tolist())
    mesh.materials.append(material)
    mesh.polygons.foreach_set("use_smooth", np.ones(len(indices), np.bool_))
    mesh.uv_layers.new(name="PBR", do_init=False).uv.foreach_set("vector", uv.ravel())
    mesh.normals_split_custom_set_from_vertices(normals.tolist())
    mesh.update()
    return mesh


def place(group, asset, base, yaw=0, height=None, actor=0):
    slot, data = _read(asset)
    mat = _material(asset, slot, data)
    ob = bpy.data.objects.new(mat.name, _mesh(asset, data, mat))
    if isinstance(group, str):
        children = bpy.context.scene.collection.children
        collection = children.get(group)
        if collection is None:
            collection = bpy.data.collections.new(group)
            children.link(collection)
    else:
        collection = group.collection
        if hasattr(group, "window_count"):
            # The cruise manifest uses the complete ship material table.
            group.materials[mat.name] = mat
    collection.objects.link(ob)
    ob["MCH4 Actor"] = actor

    def z_up(p):
        return Vector((p[0], -p[2], p[1]))

    scale = 1. if height is None else height / float(data["size"][1])
    matrix = Matrix.Translation(z_up(base)) @ Matrix.Rotation(yaw, 4, "Z") @ Matrix.Scale(scale, 4)
    transform = getattr(group, "transform", None)
    if transform is not None:
        origin = z_up(transform((0, 0, 0)))
        axes = [z_up(transform(p)) - origin for p in ((1, 0, 0), (0, 0, -1), (0, 1, 0))]
        matrix = Matrix.Translation(origin) @ Matrix(axes).transposed().to_4x4() @ matrix
    ob.matrix_world = matrix
    return ob
