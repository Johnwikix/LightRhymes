"""Offline import of the pinned CC0 scene dressing and surface scans.

Run in CPython with numpy, Pillow and ispc_texcomp. The Blender scripts only
need the baked prop library, and the renderer only needs the BC7 arrays.
"""

import argparse
import hashlib
import json
from pathlib import Path
import struct
import urllib.request

import numpy as np
from PIL import Image


HERE = Path(__file__).resolve().parent
ASSETS = HERE / "Assets"
RUNTIME = HERE.parents[1] / "External" / "Folia" / "Machi"
# The first prop becomes material 24. Preserve this order across the Blender
# import, the material library and the DXR array, even when a source is updated.
PROPS = (
    "fire_hydrant",
    "hand_truck",
    "utility_box_01",
    "utility_box_02",
    "plastic_crate_01",
    "plastic_crate_02",
    "plastic_crate_03",
    "lifebuoy",
    "old_tyre",
    "trashbag",
    "water_manhole_cover",
    "cardboard_box_01",
    "tool_cart",
    "concrete_road_barrier_02",
    "planter_box_02",
)
TILES = (
    "asphalt_02",
    "concrete_pavement_02",
    "red_brick_03",
    "concrete_wall_004",
    "wood_floor_deck",
    "cracked_concrete_02",
    "green_metal_rust",
    "rusty_metal_05",
    "concrete_floor_damaged_01",
)


def verify_sources(directory, download):
    catalog = json.loads((ASSETS / "PolyHaven.json").read_text(encoding="utf-8"))
    for asset in (*PROPS, *TILES):
        for source in catalog["assets"][asset]["files"]:
            file = directory / asset / source["path"]
            if not file.resolve().is_relative_to(directory.resolve()):
                raise ValueError(file)
            if not file.is_file() and download:
                if not source["url"].startswith("https://dl.polyhaven.org/file/ph-assets/"):
                    raise ValueError(source["url"])
                request = urllib.request.Request(source["url"], headers={"User-Agent": "LightRhymes/1.0 (offline scene builder)"})
                with urllib.request.urlopen(request, timeout=90) as response:
                    data = response.read()
                if hashlib.sha256(data).hexdigest() != source["sha256"]:
                    raise ValueError(f"Unexpected content from {source['url']}")
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(data)
            if hashlib.sha256(file.read_bytes()).hexdigest() != source["sha256"]:
                raise ValueError(f"Source has changed: {file}")


def read_gltf(folder):
    """Only the uncompressed, translated glTF primitives used by this selection."""
    name = folder.name
    gltf = json.loads((folder / (name + ".gltf")).read_bytes())
    binary = (folder / gltf["buffers"][0]["uri"]).read_bytes()
    material = int(name == "fire_hydrant")  # use the aged variant, with both caps and tether

    def read(index):
        attr = gltf["accessors"][index]
        view = gltf["bufferViews"][attr["bufferView"]]
        if view["buffer"] or "byteStride" in view or "sparse" in attr:
            raise ValueError(f"Unsupported layout for {name}")
        dtype = {5121: "u1", 5123: "<u2", 5125: "<u4", 5126: "<f4"}[attr["componentType"]]
        width = {"SCALAR": 1, "VEC2": 2, "VEC3": 3}[attr["type"]]
        start = view.get("byteOffset", 0) + attr.get("byteOffset", 0)
        return np.frombuffer(binary, dtype, width * attr["count"], offset=start).reshape(-1, width)

    parts, faces = [], []
    base = 0
    for node in gltf["nodes"]:
        if any(k in node for k in ("rotation", "scale", "matrix", "children")):
            raise ValueError(f"Unresolved transform in {name}")
        for prim in gltf["meshes"][node["mesh"]]["primitives"]:
            if prim["material"] != material:
                continue
            attrs = prim["attributes"]
            xyz = read(attrs["POSITION"]) + np.asarray(node.get("translation", (0, 0, 0)), np.float32)
            normals = read(attrs["NORMAL"])
            uv = read(attrs["TEXCOORD_0"])
            if uv.min() < -1e-5 or uv.max() > 1.00001:
                raise ValueError(f"{name} requires wrapping UVs")
            parts.append(np.column_stack((xyz, normals, uv.clip(0, 1))))
            faces.append(read(prim["indices"]).astype(np.int32).reshape(-1, 3) + base)
            base += len(xyz)
    rows = np.concatenate(parts)
    tri = np.concatenate(faces)
    lo, hi = rows[:, :3].min(axis=0), rows[:, :3].max(axis=0)
    pivot = (lo + hi) * 0.5
    pivot[1] = lo[1]
    rows[:, :3] -= pivot
    points = rows[tri, :3]
    norm = np.cross(points[:, 1] - points[:, 0], points[:, 2] - points[:, 0])
    area = np.linalg.norm(norm, axis=1)
    # A translated float32 vertex can move by micrometres. Reject facets
    # thinner than that precision in any direction, even with a long edge.
    longest = np.maximum.reduce([
        np.linalg.norm(points[:, j] - points[:, i], axis=1) for i, j in ((0, 1), (1, 2), (2, 0))
    ])
    valid = area > np.maximum(1e-10, 5e-6 * longest)
    # On a few submillimetre bevels the source's averaged normal crosses
    # the tangent plane. Split just those corners, preserving the UV islands.
    bad = (norm * rows[tri, 3:6].sum(axis=1)).sum(axis=1) <= 0
    correct = bad & valid
    if correct.any():
        patch = rows[tri[correct]].copy()
        patch[:, :, 3:6] = (norm[correct] / area[correct, None])[:, None, :]
        tri[correct] = len(rows) + np.arange(correct.sum() * 3).reshape(-1, 3)
        rows = np.concatenate((rows, patch.reshape(-1, 8)))
    tri = tri[valid]
    if not len(tri) or not np.isfinite(rows).all():
        raise ValueError(name)
    return rows, tri, hi - lo, gltf["materials"][material]["pbrMetallicRoughness"].get("baseColorFactor", [1] * 4)[:3]


def prop_map(folder, channel):
    # An existing download directory may also contain unused glTF variants.
    suffix = "_aged" if folder.name == "fire_hydrant" else ""
    return folder / "textures" / f"{folder.name}{suffix}_{channel}_1k.jpg"


def geometry(directory):
    result = {"names": np.array(PROPS)}
    for name in PROPS:
        folder = directory / name
        vertices, indices, size, tint = read_gltf(folder)
        result[name + "_vertices"] = vertices
        result[name + "_triangles"] = indices
        result[name + "_size"] = size
        result[name + "_tint"] = np.array(tint, np.float32)
        with Image.open(prop_map(folder, "diff")) as im:
            result[name + "_preview"] = np.array(im.convert("RGB").resize((512, 512), Image.Resampling.LANCZOS))
        print(name, len(indices), size, flush=True)
    np.savez_compressed(ASSETS / "SetDressing.npz", **result)


def srgb(lin):
    return np.where(lin < .0031308, 12.92 * lin, 1.055 * np.power(lin, 1 / 2.4) - .055)


def linear(x):
    return np.where(x < .04045, x / 12.92, ((x + .055) / 1.055) ** 2.4)


def reduce2(box):
    return (box[::2, ::2] + box[1::2, ::2] + box[::2, 1::2] + box[1::2, 1::2]) * .25


def material_mips(folder, size):
    def read(prop, tile):
        path = prop_map(folder, prop) if size == 1024 else folder / (tile + ".jpg")
        with Image.open(path) as image:
            if image.size != (size, size):
                raise ValueError(path)
            return np.asarray(image.convert("RGB"), np.float32) / 255

    # BC7 UNORM array pairs. Albedo uses an sRGB transfer, the other
    # channels are linear. The intermediate mip chain stays in linear light.
    color = linear(read("diff", "Diffuse"))
    if folder.name in PROPS:
        tint = read_gltf(folder)[3]
        color *= np.asarray(tint, np.float32)
    arm = read("arm", "arm")
    normal = read("nor_gl", "nor_gl") * 2 - 1
    normal /= np.maximum(.01, np.linalg.norm(normal, axis=-1, keepdims=True))
    albedo = np.dstack((color, arm[:, :, 0]))
    # Retain the length of the mean normal to account for subpixel slope
    # variance. Averaging normalised mip normals would lose this information.
    surface = np.dstack((normal, arm[:, :, 1] ** 2, arm[:, :, 2]))
    while True:
        length = np.linalg.norm(surface[:, :, :3], axis=-1)
        rough = np.sqrt(np.minimum(1, surface[:, :, 3] + np.maximum(0, 1 - length)))
        xy = surface[:, :, :2] / np.maximum(.01, length[:, :, None])
        yield np.dstack((srgb(albedo[:, :, :3]), albedo[:, :, 3])), np.dstack((xy * .5 + .5, rough, surface[:, :, 4]))
        if len(albedo) <= 4:
            return
        albedo = reduce2(albedo)
        surface = reduce2(surface)


def textures(directory, output, names, size):
    import ispc_texcomp as encoder

    quality = encoder.BC7EncSettings.from_profile("alpha_basic")
    mips = size.bit_length() - 2  # stop at one BC block per slice
    temp = output.with_suffix(".part")
    with temp.open("wb") as dst:
        dst.write(struct.pack("<4sIII", b"PBR1", size, len(names) * 2, mips))
        for name in names:
            print("BC7", name, flush=True)
            layers = [[], []]
            for maps in material_mips(directory / name, size):
                for layer, pixels in zip(layers, maps):
                    data = (pixels.clip(0, 1) * 255).round().astype(np.uint8).tobytes()
                    image = encoder.RGBASurface(data, len(pixels), len(pixels))
                    blocks = encoder.compress_blocks_bc7(image, quality)
                    if len(blocks) != len(pixels) ** 2:
                        raise ValueError(f"BC7 block count mismatch for {name}")
                    layer.append(blocks)
            for layer in layers:
                if len(layer) != mips:
                    raise ValueError(f"Mip count mismatch for {name}")
                dst.writelines(layer)
    temp.replace(output)


def main():
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("source", type=Path)
    args.add_argument("--download", action="store_true", help="Fetch missing pinned files from Poly Haven")
    args.add_argument("--geometry-only", action="store_true")
    options = args.parse_args()
    verify_sources(options.source, options.download)
    geometry(options.source)
    if not options.geometry_only:
        textures(options.source, RUNTIME / "SetDressing.bc7", PROPS, 1024)
        textures(options.source, RUNTIME / "Surfaces.bc7", TILES, 2048)


if __name__ == "__main__":
    main()
