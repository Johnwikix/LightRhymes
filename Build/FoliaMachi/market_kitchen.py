"""Stock, service ware and stitched canvas for the dai pai dong."""

from math import cos, pi, sin, tau
from random import Random

from mathutils import Matrix, Vector

from fabrication import Part, X, Y, Z, circle, label
from retail import drink
from streetlife import lantern


def finishes(kit):
    for name, tint, roughness, metal in (
        ("Stove casting", "#252624", 0.61, 0.61),
        ("Seasoned steel", "#453c37", 0.38, 0.72),
        ("Spun steel", "#a7a7a1", 0.31, 0.84),
        ("Bone china", "#e8ddc6", 0.22, 0.12),
        ("Soy broth", "#844321", 0.17, 0.09),
        ("Pork edge", "#a84431", 0.31, 0.05),
        ("Roast pork", "#d19271", 0.37, 0.03),
        ("Egg noodles", "#d59d57", 0.34, 0.05),
        ("Spring onion", "#6b973b", 0.37, 0.03),
        ("Bamboo", "#ba8350", 0.59, 0.07),
        ("Waxed coral", "#a53224", 0.68, 0.01),
        ("Undyed duck", "#d7be9f", 0.75, 0.00),
    ):
        kit.mat(name, tint, roughness, metal)
    for name, tint, power in (
        ("Whisky", "#d69a60", (0.568, 0.256, 0.086)),
        ("Aged lampshade", "#b5371c", (0.961, 0.137, 0.053)),
        ("Bar bevel", "#d9c77e", (1.377, 0.78, 0.319)),
        ("Burner light", "#759bd1", (0.177, 0.421, 1.153)),
    ):
        kit.mat(name, tint, 0.53, emission=power)


def awning(group):
    p = Part(group)

    def surface(u, v):
        across = 2 * u - 1
        sag = 0.047 * sin(pi * v) * (1 - 0.626 * across * across)
        hem = 0.014 * sin(12 * pi * u + 0.784 * v) + 0.006 * sin(26 * pi * u - 0.49 * v)
        lift = 2.441 - 0.367 * v - 0.64 * sag + hem * (0.4 + 0.6 * sin(pi * v))
        return Vector((3.95 + 2.05 * u, lift, 1.2 + v * 1.813))

    def cloth(rows, coat):
        rows = [p.points(points) for points in rows]
        for a, b in zip(rows, rows[1:]):
            for i in range(len(a) - 1):
                p.face((a[i], b[i], b[i + 1], a[i + 1]), coat, True)

    for j in range(8):
        coat = "Waxed coral" if j % 2 == 0 else "Undyed duck"
        x = [(j + i / 12) / 8 for i in range(13)]
        cloth([[surface(u, k / 19) for u in x] for k in range(20)], coat)
        skirt = []
        for k in range(10):
            t = k / 9
            skirt.append(
                [
                    surface(u, 1)
                    + Vector(
                        (
                            0.003 * t * sin(34 * u),
                            -t * (0.192 + 0.057 * sin(pi * i / 12)),
                            0.005 * t + 0.021 * sin(t * pi / 2) * cos(42 * u + 1.39 * t),
                        )
                    )
                    for i, u in enumerate(x)
                ]
            )
        cloth(skirt, coat)
        p.pipe(skirt[-1], 0.0028, "Pulp", 8)
        p.pipe([surface(j / 8, k / 19) + Y * 0.001 for k in range(20)], 0.0027, "Sugi", 8)
    for x in (4, 5.95):
        p.lathe(
            (x, 0.021, 2.953),
            Y,
            [
                (0, 0.069),
                (0.014, 0.071),
                (0.027, 0.042),
                (0.082, 0.039),
                (0.089, 0.035),
                (1.956, 0.032),
                (2.003, 0.039),
                (2.039, 0.038),
            ],
            "Spun steel",
            24,
        )
        for dx in (-0.052, 0.052):
            p.bolt((x + dx, 0.038, 2.953), Y, 0.008, "Gunmetal")
        for y in (0.117, 0.864, 1.819):
            p.lathe((x, y, 2.953), Y, [(0, 0.037), (0.024, 0.038), (0.031, 0.034)], "Gunmetal", 20)
        p.beam((x, 2.033, 2.981), (x, 2.396, 1.218), 0.035, 0.033, "Gunmetal")
        p.beam((x, 1.754, 2.953), (x, 2.115, 2.566), 0.023, 0.022, "Exterior Gutter")
    p.rod((3.94, 2.033, 2.955), (6, 2.033, 2.955), 0.024, "Gunmetal", 16)
    p.rod((3.94, 2.396, 1.228), (6, 2.396, 1.228), 0.027, "Gunmetal", 16)
    # Hang the existing diffuser under the fabric without moving its light centre.
    p.rod((4.0, 2.081, 2.67), (5.95, 2.081, 2.67), 0.013, "Gunmetal", 14)
    for x in (4.307, 5.638):
        p.box((x, 2.067, 2.67), (0.059, 0.025, 0.088), "Exterior Gutter", 0.008)
    p.rod((4.03, 2.008, 2.783), (5.94, 2.008, 2.783), 0.014, "Spun steel", 12)
    for j, text in enumerate(("魚蛋", "牛雜", "雲吞", "蝦麵", "叉燒")):
        x = 4.258 + 0.139 * j
        y = 1.632 + 0.016 * sin(j * 1.96)
        p.box((x, y, 2.773), (0.124, 0.317, 0.011), "Undyed duck", 0.006, bevel=0.003)
        for k, char in enumerate(text):
            label(p, char, (x, y + 0.095 - 0.105 * k, 2.779), 0.081, 0.086, "Dye")
        label(p, str((18, 28, 32, 36, 40)[j]), (x, y - 0.109, 2.779), 0.065, 0.031, "Tar")
        p.rod((x, y + 0.135, 2.768), (x, 2.01, 2.783), 0.004, "Tarnish", 10)
        p.box((x, y + 0.147, 2.782), (0.031, 0.031, 0.012), "Tarnish", 0.005, bevel=0.003)
    p.finish("Stall • tensioned canopy, rolled hems, front stays and menu tags")


def bar(group):
    p = Part(group)
    rng = Random(338)
    # Slotted walnut case with separate backlights and under-shelf strips.
    p.box((1.7, 1.776, -4.166), (2.90, 1.556, 0.046), "Sugi", 0.016, bevel=0.006)
    for col, x in enumerate((0.607, 1.335, 2.063, 2.791)):
        for row, level in enumerate((1.05, 1.55, 2.05)):
            p.box((x, level + 0.232, -4.136), (0.687, 0.447, 0.016), "Gunmetal", 0.019)
            lamp = (
                ("Whisky", "Room C", "Whisky", "Room B"),
                ("Room C", "Room D", "Whisky", "Room C"),
                ("Room E", "Whisky", "Room A", "Room C"),
            )[row][col]
            p.lens((x, level + 0.232, -4.126), 0.644, 0.407, lamp, 0.019)
            for k in range(3):
                p.box((x, level + 0.12 + k * 0.103, -4.123), (0.641, 0.014, 0.009), "Tarnish", 0.003)
            p.box((x, level + 0.443, -4.007), (0.68, 0.032, 0.219), "Gunmetal", 0.009)
            p.box((x, level + 0.426, -3.985), (0.636, 0.013, 0.025), "Bar bevel", 0.005)
            for k in range(5):
                if rng.random() < 0.13:
                    continue
                slot = x + (k - 2) * 0.124
                kind = (6, 7, 8, 6, 7, 8, 7)[(row * 2 + col + k // 3) % 7]
                h = rng.uniform(0.213, 0.35)
                drink(p, (slot, level, -4.018 + rng.uniform(-0.031, 0.061)), kind, h, 0.039)
        p.box((x - 0.354, 1.774, -4.02), (0.029, 1.548, 0.222), "Sugi", 0.009, bevel=0.007)
    for level in (1.05, 1.55, 2.05):
        p.box((1.7, level + 0.017, -3.891), (2.91, 0.034, 0.018), "Tarnish", 0.005)
        for x in (0.292, 0.974, 1.706, 2.432, 3.113):
            p.rod((x, level, -3.887), (x, level + 0.097, -3.887), 0.008, "Spun steel")
        p.rod((0.29, level + 0.089, -3.89), (3.113, level + 0.089, -3.89), 0.006, "Tarnish")
    for i, x in enumerate((0.337, 0.482, 0.632, 1.182, 1.333, 2.341, 2.494, 2.67, 2.816)):
        drink(p, (x, 1.05, -3.004 + rng.uniform(-0.026, 0.052)), 6 + i % 3, (0.257, 0.28, 0.322)[i % 3], 0.043)
    for i, x in enumerate((1.73, 1.861, 1.99)):
        p.pipe([(x, 1.459, -2.962), (x, 1.462, -2.831), (x, 1.382, -2.822)], 0.014, "Tarnish", 16, 0.033)
        p.lathe(
            (x, 1.054, -2.924),
            Y,
            [(0, 0.034), (0.011, 0.037), (0.139, 0.044), (0.144, 0.042), (0.139, 0.039), (0.014, 0.031)],
            "Spun steel",
            28,
        )
    for j in range(6):
        x = 0.746 + j * 0.067
        p.lathe(
            (x, 1.05, -3.108),
            Y,
            [(0, 0.029), (0.008, 0.031), (0.089, 0.033), (0.094, 0.031), (0.092, 0.029), (0.01, 0.026)],
            "Cold foil",
            24,
        )
    p.finish("Public house • warm backbar bays, bottle silhouettes and draft taps")


def broth(p, center, radius, seed):
    """Noodles, char siu medallions and sliced spring onion lying at the meniscus."""
    rng = Random(seed)
    c = Vector(center)
    p.lathe(c, Y, [(-0.011, radius * 0.92), (-0.002, radius), (0, radius * 0.989)], "Soy broth", 42)
    for j in range(19):
        a = rng.random() * tau
        r = radius * rng.uniform(0.287, 0.88)
        length = rng.uniform(1.95, 4.02)
        turn = -1 if j % 2 else 1
        noodle = []
        for k in range(14):
            u = a + turn * length * k / 13
            rho = r + 0.004 * sin(6 * u)
            noodle.append(c + Vector((rho * cos(u), 0.002 + 0.003 * sin(3 * u + j), rho * sin(u))))
        p.pipe(noodle, 0.0023, "Egg noodles", 7)
    for j in range(3):
        angle = 0.51 * j + seed
        at = c + Vector((0.48 * radius * cos(angle), 0.003 * j, 0.48 * radius * sin(angle)))
        up = Vector((-0.182, 0.97, 0.073)).normalized()
        p.lathe(at, up, [(-0.003, 0.027), (0.002, 0.028), (0.003, 0.025)], "Pork edge", 24)
        p.lathe(at + up * 0.003, up, [(-0.001, 0.023), (0.001, 0.022)], "Roast pork", 24)
    for j in range(15):
        phi = rng.random() * tau
        offset = rng.uniform(0.2, 0.76) * radius
        at = c + Vector((cos(phi) * offset, 0.004, sin(phi) * offset))
        normal = Vector((rng.uniform(-0.45, 0.45), 1, rng.uniform(-0.5, 0.5)))
        p.lathe(
            at,
            normal,
            [(-0.003, 0.004), (0.002, 0.004), (0.002, 0.0029), (-0.003, 0.0029)],
            "Spring onion",
            10,
            loop=True,
        )


def supper(group):
    p = Part(group)
    for i, (x, z) in enumerate(((4.624, 3.263), (5.078, 3.187), (4.902, 3.515))):
        p.lathe(
            (x, 0.74, z),
            Y,
            [
                (0, 0.046),
                (0.012, 0.045),
                (0.016, 0.057),
                (0.027, 0.076),
                (0.064, 0.105),
                (0.093, 0.117),
                (0.11, 0.121),
                (0.115, 0.119),
                (0.113, 0.115),
                (0.094, 0.111),
                (0.074, 0.101),
                (0.034, 0.071),
                (0.027, 0.058),
            ],
            "Bone china",
            48,
        )
        for y, r in ((0.844, 0.120), (0.83, 0.117)):
            p.lathe(
                (x, y, z), Y, [(0, r), (0.003, r + 0.001), (0.004, r - 0.001), (0, r - 0.001)], "Indigo", 48, loop=True
            )
        broth(p, (x, 0.823, z), 0.105, 71 + i)
        turn = Matrix.Rotation((0.437, -0.614, 0.04)[i], 3, "Y")
        for side in (-1, 1):
            center = Vector((x, 0.86, z))
            a = center + turn @ Vector((0.014 * side, 0, -0.142))
            b = center + turn @ Vector((0.009 * side, 0, 0.123))
            p.lathe(a, b - a, [(0, 0.005), (0.118, 0.0047), ((b - a).length, 0.0027)], "Bamboo", 10)
            p.rod(a, a + (b - a) * 0.24, 0.0052, "Dye", 10)
    p.lathe(
        (4.603, 0.74, 3.55),
        Y,
        [(0, 0.055), (0.033, 0.081), (0.04, 0.083), (0.045, 0.079), (0.021, 0.052), (0.011, 0.041)],
        "Bone china",
        32,
    )
    p.rod((4.603, 0.756, 3.55), (4.603, 0.771, 3.55), 0.066, "Pork edge", 30)
    p.finish("Three covers • porcelain, broth, cut pork, noodles and green onion")


def kitchen(group):
    p = Part(group)
    # The enamel worktop ends at y=1.04. The stockpot, burner and saucepan
    # feet share that datum with the upstream counter.
    base = Vector((4.60, 1.04, 1.875))
    p.lathe(
        base,
        Y,
        [(0, 0.181), (0.012, 0.187), (0.049, 0.183), (0.065, 0.172), (0.065, 0.163), (0.044, 0.155), (0.039, 0.138)],
        "Stove casting",
        52,
    )
    for dx, dz in circle(18):
        at = base + Vector((dx * 0.131, 0.046, dz * 0.131))
        p.lathe(at, Y, [(0, 0.011), (0.013, 0.013), (0.032, 0.004)], "Burner light", 10)
    for dx, dz in circle(6):
        a = base + Vector((dx * 0.112, 0.113, dz * 0.112))
        b = base + Vector((dx * 0.172, 0.051, dz * 0.172))
        p.beam(a, b, 0.024, 0.029, "Stove casting", 0.006)
    wok = base + Y * 0.08
    bowl = [(0.133 * (i / 18) ** 2, 0.018 + 0.226 * i / 18) for i in range(19)]
    p.lathe(
        wok,
        Y,
        bowl + [(0.141, 0.245), (0.145, 0.24)] + [(y + 0.005, r - 0.005) for y, r in reversed(bowl)],
        "Seasoned steel",
        64,
    )
    p.lathe(wok, Y, [(0.137, 0.246), (0.142, 0.247), (0.145, 0.244), (0.141, 0.241)], "Spun steel", 64, loop=True)
    for side in (-1, 1):
        y = 1.236
        u = 4.60 + side * 0.228
        p.pipe(
            [(u, y, 1.816), (u + side * 0.073, y + 0.029, 1.801), (u + side * 0.074, y + 0.029, 1.943), (u, y, 1.934)],
            0.009,
            "Spun steel",
            12,
            0.02,
        )
        p.rod((u + side * 0.073, y + 0.029, 1.814), (u + side * 0.074, y + 0.029, 1.929), 0.014, "Stove casting")
    broth(p, (4.60, 1.189, 1.875), 0.165, 131)
    pot = Vector((5.40, 1.04, 1.775))
    p.lathe(
        pot,
        Y,
        [
            (0, 0.173),
            (0.014, 0.194),
            (0.032, 0.201),
            (0.343, 0.202),
            (0.353, 0.211),
            (0.362, 0.212),
            (0.366, 0.205),
            (0.355, 0.196),
            (0.032, 0.195),
            (0.011, 0.174),
        ],
        "Spun steel",
        68,
    )
    for height in (0.046, 0.306, 0.328):
        p.lathe(
            pot + Y * height,
            Y,
            [(0, 0.202), (0.003, 0.204), (0.009, 0.204), (0.012, 0.201)],
            "Cold foil",
            56,
            loop=True,
        )
    for s in (-1, 1):
        x = 5.40 + s * 0.19
        p.pipe(
            [(x, 1.298, 1.717), (x + s * 0.076, 1.317, 1.704), (x + s * 0.076, 1.317, 1.846), (x, 1.298, 1.833)],
            0.012,
            "Spun steel",
            12,
            0.028,
        )
        for offset in (-0.058, 0.058):
            p.bolt((x + s * 0.011, 1.297, 1.775 + offset), X * s, 0.014, "Tarnish")
    # Spoons hang by their loops from a real rail. Their rolled lips
    # remain a few millimetres thick and the pressing has an open concave side.
    p.rod((5.165, 1.879, 2.176), (5.83, 1.879, 2.176), 0.013, "Cold foil", 16)
    p.rod((5.165, 1.879, 2.176), (5.165, 2.123, 2.176), 0.006, "Gunmetal", 10)
    for k in range(3):
        x = 5.431 + 0.135 * k
        y = 1.469 + 0.021 * k
        p.pipe(
            [(x, 1.83, 2.15), (x, 1.909, 2.15), (x, 1.909, 2.204), (x, 1.743, 2.204), (x, y + 0.041, 2.235)],
            0.0065,
            "Spun steel",
            12,
            0.019,
        )
        p.rod((x, 1.82, 2.204), (x, 1.717, 2.207), 0.011, "Bamboo", 12)
        p.lathe(
            (x, y, 2.218),
            Z,
            [
                (-0.031, 0.013),
                (-0.018, 0.033),
                (0.009, 0.048),
                (0.017, 0.05),
                (0.019, 0.048),
                (0.012, 0.046),
                (-0.014, 0.032),
                (-0.027, 0.012),
            ],
            "Spun steel",
            36,
        )
    # Sliced vegetables and shrimp on the steel pass.
    p.box((5.127, 1.061, 2.135), (0.348, 0.043, 0.257), "Bamboo", 0.013, bevel=0.008)
    rng = Random(314)
    for k in range(18):
        stem = Vector((rng.uniform(5.001, 5.126), 1.087 + 0.003 * (k // 3), rng.uniform(2.067, 2.177)))
        p.rod(stem, stem + Vector((0.078, 0.005, 0.052)), 0.006, "Spring onion", 9)
    for k in range(3):
        x = 5.204 + 0.025 * k
        p.pipe(
            [(x, 1.087, 2.196), (x + 0.017, 1.095, 2.152), (x + 0.005, 1.091, 2.127)], 0.009, "Roast pork", 12, 0.013
        )
    p.finish("Wok station • rolled vessel walls, ring burner, steel ladles and prep board")


def fixtures(group):
    awning(group)
    kitchen(group)
    supper(group)
    bar(group)
    p = Part(group)
    for i, (x, z, top) in enumerate(
        ((0.054, -1.087, 2.481), (3.286, -1.087, 2.481), (3.952, 3.038, 1.959), (5.997, 3.038, 1.959))
    ):
        p.beam((x, top + 0.065, z - 0.412), (x, top + 0.065, z), 0.026, 0.026, "Gunmetal", 0.006)
        scale = (1.07, 1.01, 0.759, 0.806)[i]
        lantern(p, x, top + 0.065 - 0.33 * scale, z, scale, "Aged lampshade", ("酒", "吧", "麵", "茶")[i])
    for i in range(7):
        drink(p, (4.337 + 0.195 * i, 1.58, 1.475), 3 + i % 6, 0.25 if i % 2 else 0.281, 0.039)
    p.finish("Kitchen • pleated shades and pantry")
