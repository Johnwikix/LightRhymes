"""Bake alternative DXR geometry over the original MCH4 vertex, sign and lamp data."""

import argparse
import ctypes as ct
from dataclasses import dataclass
import hashlib
from pathlib import Path
import struct

import brotli
import numpy as np

from coverage_views import LENS_VIEWS, PORTRAIT_VIEWS
from reduce_ocean import reduce_ocean

SCENES = ("konbini", "station", "kowloon", "cruise", "cyberpunk")
# Only solid, passive materials. The other faces include lights, animated
# labels, transmission surfaces and displays with integer IDs in their UVs.
MATERIALS = (0, 13, 14, 15, 16, *range(24, 39))
PACKED = np.dtype(
    [
        ("p", "<3f4"),
        ("n", "<3i2"),
        ("uv", "<2u2"),
        ("m", "u1"),
        ("g", "u1"),
        ("c", "3u1"),
        ("s", "u1"),
        ("o", "<2u2"),
    ]
)
ABSOLUTE, PERMISSIVE, PRUNE, LOCK_BORDER = 4, 32, 8, 1


@dataclass(frozen=True)
class Level:
    name: str
    error: float
    normals: float
    min_pixels: int
    moving_error: float


LEVELS = (
    Level("fine", 0.019, 0.010, 1, 0.0014),
    Level("balanced", 0.042, 0.008, 2, 0.0020),
    Level("fast", 0.067, 0.006, 5, 0.003),
)


def source_model(data):
    magic, n, k, w, h, fp, _, _, _, _, ac, st, ls = struct.unpack_from("<4s5I4f3I", data)
    actor_offset = 52 + 12 * fp
    vertex_offset = actor_offset + ac * 36 + ls * 52
    if (
        magic != b"MCH4"
        or vertex_offset + 32 * n + 4 * k + 4 * w * h != len(data)
        or not 0 < st <= k
        or st % 3
    ):
        raise ValueError("Unexpected MCH4 layout")
    actors = [(0, 0, st)]
    offset = st
    for i in range(ac):
        row = struct.unpack_from("<3I6f", data, actor_offset + i * 36)
        kind, first, count = row[:3]
        if (
            first != offset
            or not count
            or count % 3
            or first + count > k
            or not 1 <= kind <= 9
            or kind == 8
        ):
            raise ValueError("Invalid actor range")
        actors.append(row)
        offset += count
    if offset != k:
        raise ValueError("Incomplete actor ranges")
    vertices = np.frombuffer(data, dtype=PACKED, count=n, offset=vertex_offset)
    faces = np.frombuffer(data, "<u4", k, vertex_offset + n * 32).reshape(-1, 3)
    if faces.max() >= n:
        raise ValueError("Vertex index outside source")
    return vertices, faces, actors


def load(dll):
    fn = ct.CDLL(str(dll)).meshopt_simplifyWithAttributes
    P, I, F = ct.c_void_p, ct.c_size_t, ct.c_float
    fn.argtypes = [P, P, I, P, I, I, P, I, P, I, P, I, F, ct.c_uint, ct.POINTER(F)]
    fn.restype = I
    return fn


# Sample both shot families and the extent of the orbit, expressed as
# eye/target pairs. They only influence priorities in the offline reducer.
def cameras(scene):
    target, eyes = {
        "car": (
            (0, -29.35, 0),
            [
                (x, -29 + y, z)
                for x, z, y in ((0, -6, 1), (0, 6, 0.45), (4, 5, 1), (-5, 4, 3), (-4, -5, 1), (5, -4, 3))
            ],
        ),
        "train": ((0, 0, 0), [(-7, 0, 30), (7, 0, 30)]),
        "konbini": (
            (-1.14, 3.26, -1.48),
            [
                (14.18, 1.82, 17.43),
                (11.5, 1.5, 19.18),
                (16.65, 2.2, 15.15),
                (20.17, 14.75, 22.51),
                (14.1, 12.25, 27.17),
                (25.35, 17.47, 16.84),
            ],
        ),
        "station": (
            (-0.48, 2.72, -1.75),
            [
                (6.45, 4.12, 20.91),
                (4.2, 3.74, 22),
                (8.65, 4.5, 19.72),
                (9.92, 12.98, 26.02),
                (4.54, 11.04, 28.4),
                (15.06, 15.07, 23.19),
            ],
        ),
        "kowloon": (
            (0.63, 3.27, -0.37),
            [
                (7.64, 2.12, 21.21),
                (5.57, 1.74, 22.31),
                (9.68, 2.5, 20.07),
                (17.01, 17.13, 26.03),
                (12.71, 14.44, 28.81),
                (20.98, 20.04, 22.8),
            ],
        ),
        "cyberpunk": (
            (0, 2.6, 0),
            [
                (-0.78, 1.38, 25.35),
                (-1.65, 1.27, 24.31),
                (0.09, 1.49, 26.38),
                (-0.18, 1.16, 22.61),
                (-1.05, 1.05, 21.67),
                (0.69, 1.27, 23.52),
            ],
        ),
        "cruise": (
            (0, 3, 0),
            [
                (22.85, 4.1, 26.61),
                (-28.28, 3.45, 24.08),
                (0, 5, 39.68),
                (23.07, 6.9, 27.06),
                (-29.24, 9.88, 25.19),
                (0, 8, 37.6),
                (13, 5.68, 34),
                (-14, 4.1, 33),
            ],
        ),
    }[scene]
    return np.array([(p, target) for p in eyes], dtype="f4")


def estimate(dll, v, t, scene, height, focal=55, views=None, *, width=None):
    if views is None:
        views = cameras(scene)
    pos = np.ascontiguousarray(v["p"])
    test = ~np.isin(v["m"][t[:, 0]], [1, 8, 17, 18, 19])
    faces = t[test]
    assert faces.flags["C_CONTIGUOUS"] and pos.shape == (len(v), 3) and faces.dtype == np.uint32
    count = np.zeros(len(faces), dtype="u4")
    fn = ct.CDLL(str(dll)).estimateViewCoverage
    fn.argtypes = [ct.c_void_p, ct.c_uint32] * 3 + [ct.c_int, ct.c_uint32, ct.c_float, ct.c_void_p]
    fn.restype = None
    fn(
        pos.ctypes.data,
        len(v),
        faces.ctypes.data,
        len(faces),
        views.ctypes.data,
        len(views),
        width or height * 2,
        height,
        focal,
        count.ctypes.data,
    )
    out = np.zeros(len(t), dtype="u4")
    out[test] = count
    return out


def lens_coverage(dll, v, t, scene):
    hits = estimate(dll, v, t, scene, 2160)
    for focal, views in LENS_VIEWS[scene].items():
        # A 2:1 raster overestimates the horizontal crop in portrait.
        # A smaller grid still catches facades outside the main orbit.
        height = 648 if focal == 55 else 1296
        visible = estimate(dll, v, t, scene, height, focal, np.array(views, dtype="f4"))
        np.maximum(hits, visible, out=hits)

    # In portrait the camera backs away to keep the lyric panel in frame.
    # Trace the taller field explicitly to cover upper grilles and near railings.
    for focal, views in PORTRAIT_VIEWS[scene].items():
        visible = estimate(dll, v, t, scene, 2048, focal, np.array(views, dtype="f4"), width=1152)
        np.maximum(hits, visible, out=hits)

    if scene == "konbini":
        # The foil wraps on the front row of the walk-in cooler sit less
        # than a millimetre above the bottles. Keep their vertical edges
        # together so unseen parts of a wrap cannot fold into the glass.
        x, y, z = v["p"].T
        cooler = (x > -4.92) & (x < -1.32) & (y > 0.28) & (y < 1.97) & (z > -4.748) & (z < -4.59)
        row = np.flatnonzero(cooler[t].any(axis=1))
        bands = row[np.ptp(y[t[row]], axis=1) > 0.044]
        hits[bands] = np.maximum(hits[bands], 1)
    elif scene == "station":
        # Preserve the flat contact patch of each can on the two-row rack.
        x, y, z = v["p"].T
        base = (x > 4.84) & (x < 5.76) & (abs(y - 1.10) < 0.0001) & (z > -5.72) & (z < -5.38)
        hits[base[t].any(axis=1)] = max(level.min_pixels for level in LEVELS)
    elif scene == "kowloon":
        # The stockpot reflects the hanging ladles and the rolled enamel
        # shade above the stall. Pin both sides of the thin walls and the
        # objects in their reflection even where the camera misses them.
        x, y, z = v["p"].T
        pot = (x > 5.08) & (x < 5.72) & (y > 1.039) & (y < 1.79) & (z > 1.49) & (z < 2.05)
        shade = (x > 4.975) & (x < 5.375) & (y > 1.56) & (y < 1.90) & (z > 2.392) & (z < 2.81)
        ladles = (x > 5.10) & (x < 5.88) & (y > 1.40) & (y < 2.13) & (z > 2.135) & (z < 2.29)
        hits[(pot | shade | ladles)[t].any(axis=1)] = max(level.min_pixels for level in LEVELS)
    return hits


def simplify(fn, v, faces, eps, normal, flags, pinned, visible):
    # Simplify independently per material, never across disjoint surfaces
    local, index = np.unique(faces, return_inverse=True)
    ids = index.astype("u4").reshape(-1, 3)
    a = v[local]
    pos = np.ascontiguousarray(a["p"])
    attr = np.ascontiguousarray(
        np.hstack(
            (a["n"] / 32767.0, a["c"] / 255.0, a["uv"] / 65535.0, a["s"][:, None] / 255.0, a["o"] / 65535.0)
        ),
        dtype="f",
    )
    weights = np.array([normal] * 3 + [0.075] * 3 + [0.16] * 2 + [0.3, 0.18, 0.18], dtype="f")
    protect = np.zeros(len(pos), np.uint8)
    protect[ids[visible]] = 4  # Give isolated subpixel lettering priority over hidden trim.
    protect[ids[pinned]] = 1
    out = np.empty_like(ids)
    err = ct.c_float()
    count = fn(
        out.ctypes.data,
        ids.ctypes.data,
        ids.size,
        pos.ctypes.data,
        len(pos),
        12,
        attr.ctypes.data,
        attr.strides[0],
        weights.ctypes.data,
        len(weights),
        protect.ctypes.data,
        int(ids.size * 0.078) // 3 * 3,
        eps,
        flags,
        ct.byref(err),
    )
    if count > ids.size or count % 3:
        raise ValueError("Invalid meshoptimizer output")
    f = local[out[: count // 3]]
    p, q, r = v["p"][f].transpose(1, 0, 2)
    n = np.cross(q - p, r - p)
    mag = np.linalg.norm(n, axis=1)
    valid = mag > 1e-10
    f = f[valid]
    dirs = n[valid] / mag[valid, None]
    # Only split corners where an interpolated bevel normal points through
    # a newly triangulated face. Avoid flipping winding or shared normals.
    dots = np.einsum("ij,ikj->ik", dirs, v["n"][f].astype("f")) / 32767
    row, col = np.where(dots < 0.015)
    add = v[f[row, col]].copy()
    add["n"] = np.rint(dirs[row] * 32767)
    return f, (row, col), add


def preserve(v, faces, scene):
    material = v["m"][faces[:, 0]]
    keep = ~np.isin(material, MATERIALS)
    if scene == "kowloon":
        # Seven inserts are converted into loudness meters by SpectrumDisplay.
        x, y, z = v["p"].T
        window = (
            (x > -0.151)
            & (x < 4.33)
            & (z > -1.466)
            & (z < -1.464)
            & ((abs(y - 5.31) < 0.001) | (abs(y - 5.79) < 0.001))
            & (v["n"][:, 2] == 32767)
        )
        keep |= window[faces].any(axis=1)
    elif scene == "cyberpunk":
        # The portrait wide shot can place a road cover in the near foreground.
        # Protect the cast rings and narrow grilles within the lane markings.
        x, y, _ = v["p"].T
        road = (abs(x) < 3.04) & (y >= -0.015) & (y <= 0.027)
        keep |= road[faces].all(axis=1)
    return material, keep


def visibility(dll, v, source, actors, scene):
    for kind, offset, count, *axis in actors:
        t = source[offset // 3 : (offset + count) // 3]
        if scene == "cruise" and kind == 0:
            yield None
        elif kind in (0, 7):
            yield lens_coverage(dll, v, t, scene)
        elif kind in (5, 9):
            yield estimate(dll, v, t, "train" if scene == "cyberpunk" else "car", 320)
        else:
            yield None


def protect_corners(v, t, actor, hits, level):
    kind = actor[0]
    pins = hits >= level.min_pixels
    if level.min_pixels > 1:
        # Keep flat cut letters and plates visible between specular edges.
        n = v["n"][t]
        planar = np.all(n == n[:, 0:1, :], axis=(1, 2))
        pins |= (hits > 0) & planar
    if kind == 9:
        # Preserve the contact radius used by the distance/rotation rig.
        p = v["p"][t[:, 0]]
        pins |= np.abs(np.hypot(p[:, 0] - actor[3], p[:, 1] - actor[4]) - actor[8]) < 0.0001
    return pins


def reduce_model(scene, level, fn, v, source, actors, coverage):
    rows = []
    extra = []
    sizes = []
    count = len(v)
    ocean = 0
    for actor, hits in zip(actors, coverage, strict=True):
        kind, offset, size = actor[:3]
        t = source[offset // 3 : (offset + size) // 3]
        if scene == "cruise" and kind == 0:
            a, faces = reduce_ocean(v, t, LEVELS.index(level))
            rows.append(np.asarray(faces, dtype="u4") + count)
            extra.append(a)
            ocean = len(a)
            count += ocean
            total = faces.size
        elif hits is None:
            rows.append(t)
            total = t.size
        else:
            material, keep = preserve(v, t, scene)
            rows.append(t[keep])
            total = rows[-1].size
            moving = kind in (5, 9)
            eps = level.moving_error if moving else level.error * (0.46 if kind == 7 else 1.0)
            norm = 0.07 if moving else level.normals
            flags = ABSOLUTE | PERMISSIVE | (LOCK_BORDER if moving else 0 if level == LEVELS[0] else PRUNE)
            pins = protect_corners(v, t, actor, hits, level)
            for mat in MATERIALS:
                select = (material == mat) & ~keep
                indices = t[select]
                if not len(indices):
                    continue
                if not np.all(v["m"][indices] == mat):
                    raise ValueError("Mixed materials on a single triangle")
                f, corners, add = simplify(fn, v, indices, eps, norm, flags, pins[select], hits[select] > 0)
                f[corners] = np.arange(count, count + len(add))
                extra.append(add)
                count += len(add)
                total += f.size
                rows.append(f)
        if total <= 0 or total % 3 or total > size:
            raise ValueError("Invalid reduced range")
        sizes.append(total)
    # Water stays in the contiguous deformable prefix. Other original vertices
    # stay sorted, so a bitset suffices to recover them from the MCH4 stream.
    faces = np.concatenate(rows)
    used = np.zeros(count, "?")
    used[faces] = True
    order = np.flatnonzero(used)
    if ocean:
        sea = (order >= len(v)) & (order < len(v) + ocean)
        if sea.sum() != ocean:
            raise ValueError("Incomplete water patch")
        order = np.r_[order[sea], order[~sea]]
    vertices = np.concatenate([v] + extra)[order]
    remap = np.empty(count, dtype="u4")
    remap[order] = np.arange(len(order))
    result = remap[faces]
    if ocean and (not (vertices["m"][:ocean] == 17).all() or result[: sizes[0] // 3].max() >= ocean):
        raise ValueError("Invalid ocean prefix")
    for block in range(0, len(result), 65536):
        face = result[block : block + 65536]
        a, b, c = vertices["p"][face].transpose(1, 0, 2)
        normal = np.cross(b - a, c - a)
        alignment = np.einsum("ij,ij->i", normal, vertices["n"][face].astype("f").sum(1) / 32767)
        if (
            not np.isfinite(alignment).all()
            or np.any(alignment < -1e-6)
            or np.any(np.linalg.norm(normal, axis=1) < 1.0e-11)
        ):
            raise ValueError(f"{scene} {level.name} invalid face in block {block}")
    return vertices, result, used[: len(v)], ocean, sizes


def pack(digest, vertices, faces, used, ocean, sizes):
    # MLD1 stores the original compressed asset hash, the vertex selection
    # and additions, actor index counts, then delta-coded absolute indices.
    selected = int(used.sum())
    added = len(vertices) - selected - ocean
    header = struct.pack("<4s32s5I", b"MLD1", digest, len(used), selected, ocean, added, len(sizes))
    deltas = np.diff(faces.ravel(), prepend=np.uint32(0))
    if deltas.dtype != np.uint32 or faces.size != sum(sizes):
        raise ValueError("Invalid LOD index stream")
    data = b"".join(
        (
            header,
            np.array(sizes, dtype="<u4").tobytes(),
            np.packbits(used, bitorder="little").tobytes(),
            vertices[:ocean].tobytes(),
            vertices[ocean + selected :].tobytes(),
            deltas.tobytes(),
        )
    )
    return brotli.compress(data, quality=9)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument(
        "--assets", type=Path, default=Path(__file__).resolve().parents[2] / "External/Folia/Machi"
    )
    parser.add_argument("--output", type=Path)
    parser.add_argument("--scene", action="append", choices=SCENES)
    parser.add_argument("--level", action="append", choices=[x.name for x in LEVELS])
    opts = parser.parse_args()
    dll = opts.dll.resolve(strict=True)
    fn = load(dll)
    target = opts.output or opts.assets
    target.mkdir(exist_ok=True, parents=True)
    for scene in opts.scene or SCENES:
        data = (opts.assets / (scene + ".machi.br")).read_bytes()
        digest = hashlib.sha256(data).digest()
        vertices, source, actors = source_model(brotli.decompress(data))
        coverage = list(visibility(dll, vertices, source, actors, scene))
        last = source.size
        for level in LEVELS:
            if opts.level and level.name not in opts.level:
                continue
            result = reduce_model(scene, level, fn, vertices, source, actors, coverage)
            if result[1].size >= last:
                raise ValueError("LOD did not reduce geometry")
            last = result[1].size
            packed = pack(digest, *result)
            out = target / f"{scene}.{level.name}.lod.br"
            out.write_bytes(packed)
            print(f"{out.name} {len(source):,} -> {len(result[1]):,} faces, {len(packed):,} B", flush=True)
            del result


if __name__ == "__main__":
    main()
