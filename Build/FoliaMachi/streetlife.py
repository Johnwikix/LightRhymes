"""Street-scale Blender assets. Distances are in metres, +Z faces the customer."""

import json
from math import cos, pi, sin, tau
from random import Random

import bpy
from mathutils import Vector

from fabrication import Part, Y, basis, cable, circle, label


def finishes(paint):
    # Keep the same finishes in the Blender viewport and in the MCH4 batches.
    for name, colour, roughness, metal, kind in (
        ("Gunmetal", "283238", 0.41, 0.72, 0),
        ("Tar", "191c21", 0.71, 0.12, 0),
        ("Exterior Gutter", "778082", 0.29, 0.82, 0),
        ("Tarnish", "926643", 0.42, 0.84, 0),
        ("Soot", "484645", 0.83, 0.03, 15),
        ("Salt", "857f71", 0.85, 0.02, 15),
        ("Tile", "4b6766", 0.39, 0.05, 14),
        ("Shale", "46505c", 0.53, 0.26, 16),
        ("Glaze", "263541", 0.13, 0.42, 0),
        ("Exterior Jade", "107971", 0.28, 0.21, 13),
        ("Aka", "ad3422", 0.34, 0.19, 13),
        ("Dye", "862531", 0.76, 0, 0),
        ("Fawn", "b9884b", 0.83, 0, 0),
        ("Sugi", "69402b", 0.69, 0, 0),
        ("Linen", "dfceab", 0.86, 0, 0),
        ("Pulp", "b79671", 0.87, 0, 0),
        ("Indigo", "1b334a", 0.67, 0, 0),
        ("Canvas", "275558", 0.8, 0, 0),
        ("Saffron", "dd7d22", 0.48, 0.04, 0),
        ("Oiled", "252a31", 0.33, 0.03, 13),
        ("Bark", "493b31", 0.91, 0, 15),
        ("Tree bark", "594a3f", 0.87, 0, 0),
        ("Laurel", "203d32", 0.57, 0, 0),
        ("Moss", "4c6135", 0.62, 0, 0),
        ("Lime", "74873e", 0.54, 0, 0),
        ("Copper leaf", "ac612a", 0.69, 0, 0),
        ("Pear", "8eaa46", 0.39, 0, 13),
    ):
        paint(name, colour, roughness, metal, kind)
    for name, colour, gain in (
        ("Silk", "ff5d28", 2.9),
        ("Rice paper", "ffb761", 2.7),
        ("Cold tube", "a7e6ff", 3.6),
        ("Vermilion", "ff3837", 5.3),
        ("Apricot", "ffae55", 5.6),
        ("Aquamarine", "54ffd6", 3.2),
        ("Milk", "ffedd5", 2.6),
        ("Incandescent", "ffc28a", 13),
        ("Room A", "ffad6f", 0.54),
        ("Room B", "89bece", 0.35),
        ("Room C", "ffc986", 0.13),
        ("Room D", "73a9b9", 0.09),
        ("Room E", "efded1", 0.26),
        ("Exterior Beacon", "ff2f27", 5),
    ):
        paint(name, colour, 0.52, 0, 11, gain)


def town_finishes(kit):
    def prepare(name, rgb, roughness, metal, kind, gain=0):
        if name in bpy.data.materials:
            if "machi" not in bpy.data.materials[name]:
                raise ValueError(f"Unrelated Blender material {name}")
            return
        emission = tuple(kit.linear(c) * gain for c in bytes.fromhex(rgb)) if gain else None
        kit.mat(name, rgb, roughness, metal, emission, kind)

    finishes(prepare)


def paper_bands(profile, paper, binding, ribs):
    """Bake the falloff from a short frosted bulb into the emitting faces.

    Use a separate finish at each pair of mirrored folds. The emitter alias
    table, fog, reflections and Cycles all then see the same bands of paper.
    Keep the solid ribs opaque and darken the paper on either side.
    """
    last = len(profile) - 1
    half = (profile[-1][0] - profile[0][0]) / 2
    center = profile[0][0] + half
    broad = max(r for _, r in profile)
    source = bpy.data.materials[paper]
    coats = []
    for index, ((y0, r0), (y1, r1)) in enumerate(zip(profile, profile[1:])):
        if index in ribs:
            coats.append(binding)
            continue
        height = abs((y0 + y1) * .5 - center)
        # A diffuse core and interreflection fill the inside of the shade.
        # Use the rolled waist for the reference luminance. Correct for the
        # open angle lost under each collar as the contoured shade narrows.
        radius = .5 * (r0 + r1)
        flux = 0
        ref = 0
        for f in (-.36, -.18, 0, .18, .36):
            flux += (1 + ((height - half * f) / radius) ** 2) ** -1.5
            ref += (1 + (half * f / broad) ** 2) ** -1.5
        gain = (.36 + .75 * flux / ref) * (1 - .17 * (height / half) ** 4)
        beside = index + 1 in ribs or index - 1 in ribs
        if beside:
            gain *= .91
        fold = min(index, last - 1 - index)
        name = f"{paper} / fold {fold:02d}" + (" under wire" if beside else "")
        if name not in bpy.data.materials:
            mat = source.copy()
            mat.name = name
            shader = next(node for node in mat.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
            if "machi" in mat:
                spec = json.loads(mat["machi"])
                spec["name"] = name
                spec["emission"] = [v * gain for v in spec["emission"]]
                mat["machi"] = json.dumps(spec)
                shader.inputs["Emission Color"].default_value = (*spec["emission"], 1)
            else:
                mat["MCH4 Gain"] *= gain
                shader.inputs["Emission Strength"].default_value = mat["MCH4 Gain"]
        coats.append(name)
    return coats


def lantern(p, x, y, z, scale=1, skin="Silk", letter=None):
    # Ribbed rice paper, crimped ends and two black lacquer collars.
    origin = Vector((x, y, z))
    profile = []
    for i in range(41):
        t = i / 40
        radius = 0.094 + 0.075 * sin(t * pi) ** 0.52 + 0.004 * (i % 2)
        profile.append(((t - 0.5) * 0.416 * scale, radius * scale))
    # Expose the binding at the wide ribs so the core still reads as paper
    # under bloom. The end caps and suspension hooks remain opaque.
    coats = paper_bands(profile, skin, "Tarnish", (4, 10, 16, 23, 29, 35))
    p.lathe(origin, Y, profile, coats, 48)
    for s in (-1, 1):
        p.lathe(
            origin + Y * (s * 0.218 * scale),
            Y,
            [(-0.016 * scale, 0.096 * scale), (0.016 * scale, 0.096 * scale)],
            "Tar",
        )
    p.rod(origin + Y * (0.229 * scale), origin + Y * (0.33 * scale), 0.006 * scale, "Tar", 8)
    if letter:
        label(p, letter, (x, y, z + 0.174 * scale), 0.195 * scale, 0.226 * scale, "Tar")


def lightbox(p, x, y, z, w, h, text, glow, case="Tar", vertical=False, trim=True):
    p.box((x, y, z), (w, h, 0.151), case, 0.037, bevel=0.012)
    if trim:
        for sign in (-1, 1):
            p.box((x, y + sign * (h / 2 - 0.037), z + 0.082), (w - 0.08, 0.013, 0.015), glow)
            p.box((x + sign * (w / 2 - 0.037), y, z + 0.082), (0.013, h - 0.08, 0.015), glow)
    if vertical:
        pitch = (h - 0.16) / len(text)
        for i, char in enumerate(text):
            label(p, char, (x, y + pitch * ((len(text) - 1) / 2 - i), z + 0.081), w * 0.70, pitch * 0.80, glow)
    else:
        label(p, text, (x, y, z + 0.081), w * 0.84, h * 0.62, glow)


def planter(p, pos, radius, seed):
    rng = Random(seed)
    foot = Vector(pos)
    pot = ("Sugi", "Glaze", "Oiled", "Soot")[seed % 4]
    height = radius * rng.uniform(0.7, 1.25)
    p.lathe(
        foot,
        Y,
        [
            (0, 0.612 * radius),
            (0.037 * height, 0.734 * radius),
            (0.883 * height, 0.863 * radius),
            (0.915 * height, radius),
            (0.972 * height, radius),
            (height, 0.912 * radius),
            (height, 0.827 * radius),
            (0.732 * height, 0.738 * radius),
        ],
        pot,
        28,
    )
    p.lathe(foot, Y, [(height * 0.76, radius * 0.727), (height * 0.84, radius * 0.781)], "Bark", 22)
    phase = rng.random() * tau
    shrub = seed % 3
    for i in range((41, 57, 29)[shrub]):
        t = phase + i * 2.39996 + rng.uniform(-0.17, 0.17)
        side = Vector((sin(t), 0, cos(t)))
        reach = radius * rng.uniform(0.59, (1.63, 1.095, 1.239)[shrub])
        length = radius * rng.uniform(1.21, (3.14, 5.9, 4.1)[shrub])
        tint = rng.choice(("Laurel", "Moss", "Lime", "Laurel"))
        leaf = []
        for j in range(6):
            a = j / 5
            center = foot + side * reach * (a**1.5) + Y * (height * 0.795 + length * a * (1 - 0.598 * a))
            wing = side.cross(Y) * radius * (0.009 + (0.218, 0.087, 0.16)[shrub] * sin(pi * a))
            leaf.append(p.points((center - wing, center + Y * (0.035 * radius), center + wing)))
        for a, b in zip(leaf, leaf[1:]):
            for k in (0, 1):
                p.face((a[k], b[k], b[k + 1], a[k + 1]), tint, True)


def _limb(p, path, radii, sides):
    """Parallel-transport a fluted, tapering bark profile along a branch."""
    x, _, _ = basis(path[1] - path[0])
    rings = []
    for i, point in enumerate(path):
        tangent = (path[min(i + 1, len(path) - 1)] - path[max(0, i - 1)]).normalized()
        y = tangent.cross(x).normalized()
        x = y.cross(tangent)
        ring = []
        for j, (a, b) in enumerate(circle(sides)):
            angle = j * tau / sides
            groove = 1 + 0.023 * cos(4 * angle + i * 0.11) + 0.042 * sin(7 * angle - i * 0.041)
            ring.append(point + (x * a + y * b) * (radii[i] * groove))
        rings.append(ring)
    p.loft(rings, "Tree bark", True)


def _leaf_spray(p, bud, spread, rng, grow):
    # Each blade starts on a tapered twig, with a folded midrib and a pointed tip.
    tint = rng.choice(("Laurel", "Laurel", "Moss", "Lime"))
    for i in range(6):
        a = i * tau / 6 + rng.uniform(-0.28, 0.28)
        d = Vector((cos(a), rng.uniform(-0.44, 0.57), sin(a))).normalized()
        end = grow(bud + d * spread * rng.uniform(0.131, 0.298), bud)
        direction = (end - bud).normalized()
        across = direction.cross(Y).normalized()
        run = (end - bud).length
        p.lathe(bud, direction, [(0, 0.005), (run * 0.67, 0.003), (run, 0.0015)], "Tree bark", 7)
        for j in range(6):
            at = bud.lerp(end, 0.272 + 0.144 * j)
            skew = (-0.733 if j % 2 else 0.733) + rng.uniform(-0.239, 0.239)
            d = (direction + skew * across + Y * rng.uniform(-0.37, 0.39)).normalized()
            size = rng.uniform(0.087, 0.196)
            wing = d.cross(Y) * size * 0.271
            root, left, tip, right, ridge = p.points((
                at,
                at + d * size * 0.42 + wing,
                at + d * size - Y * size * 0.268,
                at + d * size * 0.49 - wing,
                at + d * size * 0.47 + Y * 0.014,
            ))
            for first, last in ((root, left), (left, tip), (tip, right), (right, root)):
                p.face((first, last, ridge), tint)


def tree(group, base, height, spread, seed, clearance=(), sightline=None):
    """Pruned street tree. Primary branch roots and leaf sprays follow the wooden centreline."""
    rng = Random(seed)
    p = Part(group, base)

    def grow(point, root):
        # Train the lower crown away from walls and overhanging eaves.
        for axis, limit, eave in clearance:
            bound = limit - base[axis]
            if point.y < eave and (point[axis] - bound) * bound > 0:
                point[axis] = bound + 0.19 * (bound - point[axis])
                if (point - root).length < 0.06:
                    point.y += 0.064
        if sightline:
            # Preserve a clear wedge from the end of the side fascia through
            # the full high-angle orbit. Allow a complete leaf past each bud.
            x0, z0, slope = sightline
            intrusion = slope * (point.z + base[2] - z0) - (point.x + base[0] - x0) + .397
            if intrusion > 0:
                point += Vector((1, 0, -slope)) * (1.26 * intrusion / (1 + slope**2))
                if (point - root).length < .06:
                    point.y += .064
        return point

    trunk = []
    girth = []
    for j in range(31):
        t = j / 30
        trunk.append(Vector((0.083 * sin(t * 8.25), height * t * 0.894, 0.054 * sin(t * 10.16))))
        girth.append(height * (0.019 * (1 - t**2.67) + 0.008 * (1 - t)**17 + 0.0014))
    _limb(p, trunk, girth, 22)
    # Raised roots disappear into a bed of earth just proud of the pavement.
    p.lathe((0,0,0), Y, [(0,.251),(.009,.251),(.016,.241)], "Bark", 36)
    for i in range(6):
        ang = i * tau / 6
        ray = Vector((cos(ang), 0, sin(ang)))
        start = trunk[1] + ray * height * 0.012
        _limb(p,[start,ray*.138 + Y*.056,ray*.221 + Y*.001],[.042,.031,.014],9)
    _leaf_spray(p, trunk[-1], spread*.67, rng, grow)
    phase = rng.uniform(0, tau)
    for branch in range(13):
        turn = phase + branch * 2.399963
        radial = Vector((cos(turn), 0, sin(turn)))
        start = 13 + branch
        root = trunk[start]
        mid = grow(root + radial * spread * rng.uniform(0.28, 0.52) + Y * height * 0.109, root)
        extension = (1 - (branch / 15) ** 2) * 0.499
        tip = grow(mid + radial * spread * extension + Y * height * rng.uniform(0.076, 0.164), mid)
        path, sizes = [], []
        for k in range(13):
            t = k / 12
            point = root.lerp(mid,t).lerp(mid.lerp(tip,t),t)
            point += radial.cross(Y) * (0.039 * sin(pi*t) * sin(2*turn + tau*t))
            path.append(point)
            sizes.append(min(girth[start]*.75,height*.009) * (1-t)**.98 + .0054)
        _limb(p, path, sizes, 12)
        for j in range(7):
            index = 12 if j == 6 else j + 5
            junction = path[index]
            offset = Vector((rng.uniform(-.384,.384)*spread, rng.uniform(-.037,.109)*height,
                             rng.uniform(-.384,.384)*spread))
            bud = grow(junction + offset, junction)
            midpoint = junction.lerp(bud, .49) + Y * min(.049, offset.length * .074)
            r = min(.019, .82*sizes[index])
            _limb(p, [junction, midpoint, bud], [r, r*.68, min(r*.53,.005)], 8)
            _leaf_spray(p, bud, spread, rng, grow)
    p.finish("Pruned evergreen • root flares, scaffold limbs and leaves")


def sidewalk(group, x, y, z, yaw, seed, sacks=2):
    """Street refuse enclosure, bottle crates, drainage and windblown leaves."""
    p = Part(group, (x, y, z), yaw)
    rng = Random(seed)
    if sacks:
        # Crushed refuse and a separate tied stack of recycled cartons.
        # Correlated wrinkles run from the contact patch to the knot.
        for i in range(sacks):
            phase = rng.uniform(0, tau)
            foot = Vector((0.011 + 0.405 * i, -0.001, 0.057 - 0.069 * i))
            height = (0.434, 0.582)[i]
            crease = rng.uniform(0, tau)
            lean = (-0.049, 0.054)[i]
            rows = []
            for t, r in (
                (0, 0.126),
                (0.048, 0.173),
                (0.254, 0.208),
                (0.478, 0.194),
                (0.667, 0.147),
                (0.797, 0.094),
                (0.869, 0.047),
                (0.905, 0.024),
                (0.953, 0.046),
                (1, 0.076),
            ):
                contour = []
                for k, (c, s) in enumerate(circle(32)):
                    a = k * tau / 32 + 0.252 * t
                    wrinkle = 0.137 * sin(3 * a + phase) + 0.086 * sin(6 * a + crease) + 0.073 * sin(11 * a + phase)
                    ring = r * (1 + wrinkle)
                    y0 = t * height + t * (0.011 * sin(4 * a + phase) + 0.009 * sin(7 * a - crease))
                    contour.append(foot + Vector((c * ring + lean * t, y0, -s * ring * 0.915)))
                rows.append(contour)
            p.loft(rows, "Oiled" if i else "Tar", True)
            tie = foot + Vector((lean * 0.904, height * 0.904, 0))
            p.lathe(tie, Y, [(-0.008, 0.027), (0.008, 0.029)], "Pulp", 18)
            for side in (-1, 1):
                loop = [
                    tie + Vector((side * 0.031 * (1 - cos(t)), 0.012 * (1 - cos(t)), 0.022 * sin(t)))
                    for t in (tau * k / 24 for k in range(25))
                ]
                p.pipe(loop, 0.0031, "Pulp", 8)
        for k in range(9):
            width = rng.uniform(0.453, 0.569)
            p.box(
                (-0.462 + rng.uniform(-0.021, 0.012), 0.015 + k * 0.029, 0.087),
                (width, 0.029, 0.319),
                ("Sugi", "Pulp", "Fawn")[k % 3],
                0.005,
                bevel=0.004,
            )
        for xx in (-0.611, -0.364):
            p.box((xx, 0.131, 0.086), (0.019, 0.266, 0.335), "Linen", 0.005)
        p.box((-0.442, 0.367, 0.039), (0.423, 0.211, 0.272), "Fawn", 0.007, bevel=0.004)
        p.box((-0.442, 0.454, 0.039), (0.039, 0.046, 0.28), "Pulp")
        p.box((-0.441, 0.367, 0.178), (0.161, 0.064, 0.008), "Linen")
        for k in range(14):
            p.box((-0.484 + k * 0.007, 0.367, 0.183), (0.002 + 0.001 * (k % 3), 0.047, 0.002), "Tar")
    for i in range(48):
        at = Vector((rng.uniform(-1.9, 1.9), 0.003 + rng.random() * 0.003, rng.uniform(0.03, 0.79)))
        a = rng.random() * tau
        size = rng.uniform(0.033, 0.126)
        u = Vector((cos(a), 0, sin(a))) * size
        v = u.cross(Y) * 0.33
        tint = rng.choice(("Copper leaf", "Sugi", "Moss", "Pulp", "Fawn"))
        m = p.points((at, at + u * 0.33 + v, at + u, at + u * 0.47 - v, at + u * 0.49 + Y * 0.011))
        for k in range(4):
            p.face((m[k], m[(k + 1) % 4], m[4]), tint)
    p.finish("Tied refuse bags and storm litter")


def crate(p, x, y, z, colour, seed):
    rng = Random(seed)
    p.box((x, y + 0.024, z), (0.54, 0.045, 0.336), "Sugi", 0.006)
    for s in (-1, 1):
        for t in (-1, 1):
            p.box((x + s * 0.246, y + 0.115, z + t * 0.144), (0.034, 0.22, 0.034), "Sugi", 0.004)
        for j in range(3):
            p.box((x, y + 0.054 + 0.067 * j, z + s * 0.17), (0.546, 0.053, 0.017), "Pulp", 0.005)
            p.box((x + s * 0.27, y + 0.054 + 0.067 * j, z), (0.017, 0.053, 0.35), "Fawn", 0.005)
    for i in range(5):
        for j in range(3):
            c = Vector((x + 0.092 * (i - 2), y + rng.uniform(0.163, 0.222), z + 0.09 * (j - 1)))
            p.lathe(
                c,
                Y,
                [(-0.047, 0.012), (-0.037, 0.032), (-0.01, 0.047), (0.02, 0.045), (0.043, 0.025), (0.04, 0.008)],
                colour,
                12,
            )
            p.rod(c + Y * 0.036, c + Y * 0.055, 0.004, "Laurel", 6)


def shop_shade(p, center, width, depth, colour, lining, scallops):
    """Seamed awning with a rolled scalloped valance and tubular brackets."""
    x, y, z = center
    for s in (-1, 1):
        a = x + s * (width * 0.5 - 0.04)
        hinge = (a, y - 0.48, z + depth - 0.04)
        # Join two stays on a pin. A bent tube folds over itself at this angle.
        for h in (y - 0.58, y):
            p.rod((a, h, z), hinge, 0.019, "Gunmetal", 10)
        p.rod((a - 0.03, hinge[1], hinge[2]), (a + 0.03, hinge[1], hinge[2]), 0.035, "Tarnish", 12)
    p.rod((x - width / 2, y - 0.49, z + depth), (x + width / 2, y - 0.49, z + depth), 0.025, "Exterior Gutter")
    for j in range(scallops):
        tint = lining if j % 2 else colour
        prev = None
        for i in range(9):
            u = x - width * 0.5 + width * (j + i / 8) / scallops
            sag = sin(pi * i / 8)
            strip = p.points(
                (
                    (u, y, z),
                    (u, y - 0.29 - 0.026 * sag, z + depth * 0.51),
                    (u, y - 0.46, z + depth + 0.034),
                    (u, y - 0.60 - 0.068 * sag, z + depth + 0.043),
                )
            )
            if prev:
                for k in range(3):
                    p.face((prev[k], prev[k + 1], strip[k + 1], strip[k]), tint, k < 2)
            prev = strip


def paper_line(group, a, b, sag, n, seed, scale=1):
    rng = Random(seed)
    p = Part(group)
    cable(p, a, b, sag, 0.011, "Tar", 40)
    for i in range(n):
        t = (i + 0.5) / n
        x, y, z = Vector(a).lerp(Vector(b), t)
        size = scale * rng.uniform(0.81, 1.09)
        lantern(p, x, y - 4 * sag * t * (1 - t) - 0.33 * size, z, size, "Silk" if i % 4 else "Rice paper")
    p.finish("Suspended lanterns • catenary")
