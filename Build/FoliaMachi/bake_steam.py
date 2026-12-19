"""Integrate local area lights for the small exhaust and steam volumes.

Run with system Python (brotli) and pass the path to Blender. The lighting is
baked in the actual packed set, including shadows from the kiosk, louvres and
ship. Direct atmospheric scattering and weather still run in the renderer.
"""

import math
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
# Position, height, base/tip radii, extinction, response to moisture, drift,
# turbulence and sky visibility. Positions are Y-up, in metres.
SOURCES = {
    "konbini": ("Konbini", .153090222, .149226974, [
        ((.98, 2.16, -4.32), .24, .12, .22, 2.1, .48, (.46, .04), .045, .12),
        ((-2.4, .02, 4.15), 1.18, .13, .40, 2.55, .46, (.04, .28), .14, 1),
    ]),
    "kowloon": ("Kowloon", .0516296242, .0861811274, [
        # Below the sloped canopy, venting through its front.
        ((4.60, 1.34, 1.875), .60, .14, .34, 2.8, .1, (-.025, 1.15), .075, .06),
        ((1.60, .04, 4.10), 1.04, .12, .36, 2.4, .46, (.03, .28), .13, 1),
    ]),
    "cruise": ("Cruise", -1.48, .16, [
        ((-6.35, 7.32, z), 3.35, .23, 1.05, 1.85, .35, (0, .18), .34, 1) for z in (-.38, .38)
    ]),
    "cyberpunk": ("Tidegate", .28, .12, [
        ((-5.96, 4.32, .43), 1.08, .19, .42, .82, .35, (.12, .54), .12, 1),
        ((-5.89, 1.20, .88), .83, .075, .21, 1.06, .46, (.14, .04), .075, 1),
    ]),
}


def geometry(path):
    import numpy as np
    from mathutils.bvhtree import BVHTree

    raw = path.read_bytes()
    magic, n, count, _, _, framing, actors, static, lights = struct.unpack_from("<4s5I16x3I", raw)
    if magic != b"MCH4":
        raise ValueError("Expected MCH4")
    header = 52 + 12 * framing
    start, length = 0, static
    if path.stem == "cruise":
        kind, start, length = struct.unpack_from("<3I", raw, header)
        if kind != 7:
            raise ValueError("Expected the hull in the first actor range")
    offset = header + actors * 36 + lights * 52
    dtype = [("p", "3f"), ("n", "3h"), ("uv", "2e"), ("m", "u1"), ("gain", "u1"),
             ("rgb", "3u1"), ("surface", "u1"), ("blue", "e"), ("tag", "H")]
    v = np.frombuffer(raw, dtype, n, offset)
    triangles = np.frombuffer(raw, "<u4", count, offset + n * 32)[start:start + length].reshape(-1, 3)
    points = v["p"]
    tree = BVHTree.FromPolygons(points.tolist(), triangles.tolist(), all_triangles=True)
    first = v[triangles[:, 0]]
    mat = first["m"]
    glass = mat == 1
    # Skip animated screens, train, belted lights and moving cars. Only fixed
    # sources contribute to the local volume. Use their steady radiance at
    # unit artificial-light gain, before the weather and time of day.
    faces = np.flatnonzero((mat == 11) | (mat == 3) | ((mat == 23) & (first["tag"] == 0)))
    fixture = first[faces]
    rgb = fixture["rgb"] / 255.
    rgb = np.where(rgb <= .04045, rgb / 12.92, ((rgb + .055) / 1.055) ** 2.4)
    light = rgb * (fixture["gain"] / 16 * np.where(fixture["m"] == 23, .72, 1))[:, None]
    hdr = fixture["m"] == 11
    light[hdr] = np.column_stack((fixture["uv"][hdr], fixture["blue"][hdr]))
    return tree, glass, points[triangles[faces]].astype("f8"), light


def irradiance(scene, origin):
    """Solid angle plus visibility quadrature. Return the spherical mean
    and the luminance-weighted mean direction, including its concentration.
    """
    import numpy as np
    from mathutils import Vector

    tree, glass, positions, light = scene
    rays = positions - origin
    d = np.linalg.norm(rays, axis=2)
    a, b, c = (rays / np.maximum(d[:, :, None], 1e-9)).transpose(1, 0, 2)
    signed = -(a * np.cross(b, c)).sum(axis=1)
    omega = 2 * np.arctan2(signed, 1 + (a * b + b * c + c * a).sum(axis=1))
    result = np.zeros(6)
    eye = Vector(origin)
    # Cull back faces and use extra samples for nearby lamps. Stratification
    # in barycentric area requires the inverse-cube Jacobian within a face.
    for i in np.flatnonzero((omega > 0) & (omega * light.max(axis=1) > 1e-7)):
        steps = min(256, 1 + int(omega[i] * 3000))
        total = 0.
        visible = np.zeros(4)
        va, vb, vc = rays[i]
        for j in range(steps):
            u = math.sqrt((j + .5) / steps)
            v = (.5 + .61803398875 * j) % 1
            delta = Vector((1 - u) * va + u * ((1 - v) * vb + v * vc))
            distance = delta.length
            weight = 1 / distance ** 3
            total += weight
            direction = delta.normalized()
            travel = 0.
            transmission = 1.
            while travel < distance - .0005:
                _, _, hit, depth = tree.ray_cast(eye + direction * travel, direction, distance - travel - .0005)
                if hit is None:
                    break
                if not glass[hit]:
                    transmission = 0.
                    break
                travel += depth + .0002
                transmission *= .94
            visible += (weight * transmission) * np.array((1, *direction))
        contribution = light[i] * (omega[i] / (4 * math.pi * total))
        result[:3] += contribution * visible[0]
        result[3:] += np.dot(contribution, (.2126, .7152, .0722)) * visible[1:]
    result[3:] /= max(1e-12, np.dot(result[:3], (.2126, .7152, .0722)))
    if not np.isfinite(result).all() or np.linalg.norm(result[3:]) > 1.000001:
        raise ValueError(result)
    return result


def profile(scene, source, yaw, slant, ship):
    import numpy as np

    p, height, base, tip, _, _, drift, _, _ = source
    wind = np.array([math.sin(yaw), math.cos(yaw)]) * slant
    drift = drift + ((11 * wind - (3, 0)) * 3.2 if ship else .6 * wind)
    for age in (.03, 1/3, 2/3, .97):
        dx, dz = drift * (age if ship else age * (2 - age))
        rise = (1 - math.exp(-4 * age)) / (1 - math.exp(-4)) if ship else age
        center = np.array(p) + (dx, height * rise, dz)
        radius = .4 * (base + (tip - base) * age)
        probes = [irradiance(scene, center + (x * radius, 0, z * radius))
                  for x, z in ((0, 0), (-1, 0), (1, 0), (0, -1), (0, 1))]
        # Average direction weighted by the scattered energy at each site.
        light = np.array(probes)
        y = light[:, :3] @ (.2126, .7152, .0722)
        yield light[:, :3].mean(axis=0), (light[:, 3:] * y[:, None]).sum(axis=0) / max(1e-12, y.sum())


def cs(x):
    return f"{x:.7g}f" if isinstance(x, (float, int)) else "new(" + ", ".join(map(cs, x)) + ")"


def bake(directory):
    rows = ["// Generated by Build/FoliaMachi/bake_steam.py from the packed emitting surfaces.",
            "namespace WinExSpectrumTest.Effects.Folia;", "", "internal sealed partial class FoliaMachi", "{"]
    for key, (name, yaw, slant, sources) in SOURCES.items():
        scene = geometry(directory / f"{key}.machi")
        rows.extend([f"    private static readonly SteamEmitter[] {name}Steam =", "    ["])
        for source in sources:
            print(key, source[0], flush=True)
            rows.append("        new(" + ", ".join(map(cs, source)) + ",")
            values = profile(scene, source, yaw, slant, key == "cruise")
            rows.append(",\n".join("            " + cs(value) for value in values) + "),")
        rows.extend(["    ];", ""])
        del scene
    rows[-1] = "}"
    (directory / "SteamData.cs").write_text("\n".join(rows) + "\n", encoding="utf8", newline="\n")


def run(blender):
    import brotli

    with tempfile.TemporaryDirectory() as folder:
        directory = Path(folder)
        for key in SOURCES:
            data = ROOT / "External/Folia/Machi" / f"{key}.machi.br"
            (directory / f"{key}.machi").write_bytes(brotli.decompress(data.read_bytes()))
        subprocess.run([blender, "--background", "--factory-startup", "--offline-mode", "--disable-autoexec",
                        "-noaudio", "--python-exit-code", "1", "--python", __file__, "--", folder], check=True)
        dest = ROOT / "Effects/Folia/FoliaMachi.SteamData.cs"
        dest.write_bytes((directory / "SteamData.cs").read_bytes())


if __name__ == "__main__":
    if "--" in sys.argv:
        bake(Path(sys.argv[sys.argv.index("--") + 1]))
    else:
        run(sys.argv[1])
