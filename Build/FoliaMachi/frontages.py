"""The three town stages, built around the animated rig and shop openings."""

from math import cos, pi, sin, tau
from random import Random

from mathutils import Matrix, Vector

import dai_pai_dong
import market_kitchen
import retail
import roadside
import set_dressing
import pavement
from districts import condenser, districts, walkup
from fabrication import Part, Y, Z, cable, circle, label
from streetlife import crate, lantern, lightbox, paper_line, planter, shop_shade, sidewalk, town_finishes, tree


def corner(group):
    roadside.combini(group)
    # Store lighting and stock are recessed behind both moving door leaves.
    retail.newsstand(group)
    retail.entrance(group)
    retail.umbrellas(group)
    p = Part(group)
    retail.cold_aisle(p)
    p.box((-2.42, 1.78, -0.68), (2.12, 0.14, 0.44), "Exterior Jade", 0.013)
    lightbox(p, -2.42, 1.79, -0.47, 1.94, 0.16, "FRESH   /   DAILY", "Milk", "Canvas", trim=False)
    for u in (-3.46, -1.38):
        p.box((u, 1.00, -0.68), (0.05, 1.55, 0.37), "Exterior Gutter")
    for k in range(7):
        x = -4.74 + k * 0.78
        p.box((x, 2.31, -0.41), (0.021, 0.25, 0.018), "Gunmetal")
        p.box((x, 2.10, -0.41), (0.54, 0.31, 0.018), ("Aka", "Saffron", "Indigo")[k % 3], 0.021)
        label(p, ("HOT", "198", "DELI", "24h")[k % 4], (x, 2.12, -0.396), 0.41, 0.15, "Linen")
    for i in range(23):
        p.box((-5.24 + i * 0.059, 1.42, 0.471), (0.041, 1.94, 0.083), "Sugi", 0.006)
    # Framed ventilated roof, seams in the sheet-metal trim and conduits.
    for u in (-5.33, -4.49, 0.07, 0.81):
        p.box((u, 2.916, 0.578), (0.016, 0.57, 0.023), "Exterior Gutter", 0.003)
    for j in range(3):
        p.pipe(
            [
                (-5.31, 3.36 + j * 0.043, 0.53),
                (0.87, 3.36 + j * 0.043, 0.53),
                (0.94, 3.36 + j * 0.043, 0.46),
                (0.94, 3.36 + j * 0.043, -5.37),
            ],
            0.015,
            "Exterior Gutter",
            10,
            0.035,
        )
    for x in (-4.46, -1.08, -0.37):
        p.pipe([(x, 3.47, 0.49), (x, 3.63, 0.49), (x, 3.63, -0.47)], 0.029, "Gunmetal", 12, 0.064)
    # A flush return supports the endcap without cutting through the stock.
    for y in (0.475, 0.821, 1.167):
        p.box((0.889, y, -1.30), (0.22, 0.038, 1.486), "Gunmetal")
    p.finish("Corner • grocery shelves, ceiling cards and roof flashing")

    p = Part(group, (1.049, 0, 0), pi / 2)
    p.box((1.303, 1.831, 0.014), (1.749, 0.517, 0.168), "Gunmetal", 0.029, bevel=0.015)
    for j in range(5):
        x = 0.630 + j * 0.337
        p.box((x, 1.831, 0.103), (0.32, 0.451, 0.015), ("Linen", "Exterior Jade", "Saffron", "Indigo", "Dye")[j])
        label(p, ("茶", "酒", "米", "氷", "肉")[j], (x, 1.831, 0.112), 0.224, 0.243, "Milk" if j else "Aka")
    p.finish("Corner • food counter fascia")
    p = Part(group, (-1.046, 0, -1.495), pi / 4)
    for i in range(11):
        x = -0.5 * 5.52 + i * 0.552
        p.box((x, 3.736, 0), (0.038, 0.572, 0.05), "Gunmetal", 0.008)
        if i < 10:
            p.beam((x, 3.484, 0), (x + 0.552, 3.99, 0), 0.024, 0.033, "Exterior Gutter")
    for side in (-1, 1):
        x = 2.818 * side
        p.rod((x, 4.07, 0.017), (x, 7.24, 0.017), 0.04, "Gunmetal")
        for j in range(9):
            p.bolt((x, 4.14 + j * 0.37, 0.052), Z, 0.017, "Exterior Gutter")
    p.finish("Corner • screen gantry")

    # Match FitCornerArtistSign. Set the diffuser just proud of its metal pan.
    p = Part(group, (-2.24, 3.536, 0.70))
    p.box((0, 0, -0.084), (2.661, 0.409, 0.163), "Glaze", 0.043, bevel=0.011)
    for side in (-1, 1):
        p.box((0, 0.185 * side, 0.003), (2.562, 0.025, 0.035), "Exterior Gutter", 0.008)
        x = side * 0.742
        p.beam((x, -0.173, -0.093), (x, -0.244, -0.227), 0.036, 0.047, "Gunmetal")
        p.box((x, 0, -0.178), (0.068, 0.265, 0.055), "Exterior Gutter", 0.006)
        for j, h in enumerate((0.081, 0.151, 0.108)):
            u = (1.153 + 0.044 * j) * side
            p.rod((u, -h / 2, 0.009), (u, h / 2, 0.009), 0.009, "Apricot", 8)
        for y in (-0.128, 0.128):
            p.bolt((1.274 * side, y, -0.002), Z, 0.013, "Exterior Gutter")
    p.finish("Corner • illuminated artist sign and stays")

    p = Part(group, (-6.37, 0.12, 0.73), pi / 2)
    shop_shade(p, (0, 2.51, 0.072), 2.54, 1.01, "Indigo", "Indigo", 11)
    for j, letter in enumerate("やきとり"):
        lantern(p, -0.87 + 0.52 * j, 1.72, 1.032, 0.84, "Rice paper", letter)
    lightbox(p, 0.11, 2.94, 0.12, 2.48, 0.52, "炭火焼  松屋", "Apricot", "Sugi")
    p.finish("Corner • charcoal grill")
    # The far side of the pole is readable from the opposite traffic lane.
    p = Part(group, (1.604, 0, -5.376), 0.79)
    for s in (-1, 1):
        p.box((s * 0.559, 4.012, 0.031), (0.047, 1.12, 0.135), "Exterior Gutter", 0.012)
        p.rod((s * 0.475, 3.49, 0), (0, 3.03, 0), 0.023, "Gunmetal")
    lightbox(p, 0, 3.21, 0.039, 1.07, 0.34, "OPEN", "Aquamarine", "Indigo")
    p.finish("Corner • 24-hour pylon")
    p = Part(group)
    for x, z, r in [
        (-4.70, 1.47, 0.22),
        (-4.051, 1.733, 0.157),
        (-1.338, 1.295, 0.161),
        (1.51, -0.33, 0.196),
        (1.2, -2.637, 0.211),
        (6.50, -2.52, 0.34),
    ]:
        planter(p, (x, 0.121, z), r, int(abs(x * 171)))
    # Returned glass bottles sit inside the top crate, clear of the bicycles.
    for i in range(5):
        for j in range(2):
            if i != j:
                retail.drink(p, (-3.84 + 0.086 * i, 0.412, 1.15 + 0.094 * j), 6 + (i + j) % 3, 0.301, 0.032, False)
    p.finish("Corner • citrus and herbs")
    sidewalk(group, 1.32, 0.126, -5.06, pi / 2, 5)
    sidewalk(group, -0.32, 0.127, 6.22, pi, 1, False)
    tree(group, (-7.39, 0.12, 1.767), 5.31, 1.67, 85, clearance=((2, 1.422, 4.79), (0, -6.64, 6.02)))
    tree(group, (6.744, 0.12, -8.273), 6.7, 2.071, 125)
    tree(group, (6.43, 0.12, -1.472), 6.43, 1.29, 11, sightline=(0.966, -4.90, 1.43))
    tree(group, (-6.24, 0.12, 6.17), 4.68, 1.56, 3, clearance=((0, -7.002, 3.181),))


def palm_bed(p):
    """A split cast-iron grate over soil, set flush with the paving border."""
    p.lathe((0, 0, 0), Y, [(-.003, .407), (.004, .405), (.007, .389)], "Bark", 32)
    for inner, outer, rise in ((.216, .232, .019), (.299, .312, .017), (.389, .426, .022)):
        p.lathe((0, 0, 0), Y, [
            (.002, outer), (rise-.004, outer), (rise, outer-.004),
            (rise, inner+.004), (rise-.004, inner), (.002, inner),
        ], "Gunmetal", 48, loop=True)
    for i, (x, z) in enumerate(circle(40)):
        radial = Vector((x, 0, z))
        p.beam(.228*radial + .011*Y, .394*radial + .011*Y, .019, .011, "Gunmetal")
        if i % 5 == 0:
            p.bolt(.406*radial + .022*Y, Y, .0085, "Exterior Gutter")


def palm_trunk(p, h, lean, rng):
    """Irregular scars on a tapered, gently swept shaft, with a flared root collar."""
    def station(y):
        t = y/h
        return Y*y + lean*t**1.72 + Vector((.029*sin(t*5.7), 0, .023*sin(t*7.9)))

    profile = [(0, .199), (.036, .197), (.109, .179), (.255, .157)]
    y = .313
    while y < h - .17:
        t = y/h
        radius = .152 - .047*t + .017*t**14 + rng.uniform(-.003, .003)
        profile.extend(((y, radius), (y+.014, radius-.006), (y+.039, radius+.001)))
        y += rng.uniform(.124, .233)
    profile.extend(((h-.08, .123), (h, .082)))
    rings = []
    tones = []
    for i, (y, radius) in enumerate(profile):
        ring = []
        for c, s in circle(20):
            r = radius * (1 + .022*sin(c*6 + s*5 + y*.64))
            offset = .012*(s*sin(6*y) + c*cos(5*y)) if .21 < y < h-.17 else 0
            ring.append(station(y) + Vector((c*r, offset, -s*r)))
        rings.append(ring)
        tones.append("Bark" if i > 3 and i % 3 == 1 else "Tree bark")
    p.loft(rings, tones, True)
    # Old cut leaf bases leave short, ragged lips on only part of the shaft.
    for i in range(4, len(profile)-3, 3):
        if rng.random() < .35:
            continue
        start = rng.randrange(20)
        length = rng.randint(3, 9)
        last = None
        for j in range(length+1):
            k = (start+j)%20
            c, s = circle(20)[k]
            outward = Vector((c, 0, -s))
            depth = sin(pi*j/length)*rng.uniform(.004, .015)
            lobe = -1 if j%2 else 1
            foot, lip, cap = p.points((
                rings[i][k] - outward*.004 - Y*.013,
                rings[i+1][k] + outward*(.009+depth) + Y*(.006*lobe),
                rings[i+2][k] - outward*.004,
            ))
            if last:
                a, b, d = last
                p.face((a, foot, lip, b), "Bark")
                p.face((b, lip, cap, d), "Sugi" if j%3 else "Tree bark")
            last = foot, lip, cap
    return station(h)


def palm(group, origin, h, lean, seed):
    """Arching fronds with individually drooping, tapered leaflets."""
    rng = Random(seed)
    p = Part(group, origin)
    palm_bed(p)
    top = palm_trunk(p, h, Vector((lean[0], 0, lean[1])), Random(seed+361))
    turn = rng.uniform(0, tau)
    for j in range(23):
        a = turn + j * 2.399
        radial = Vector((cos(a), 0, sin(a)))
        sideways = Y.cross(radial)
        r = rng.uniform(1.32, 2.26) * min(h/6.5, 1.12)
        if seed == 76:
            # The taller street palm shades this side of the crown.
            r *= 1 - .373*max(0, -radial.x)**2
        rise = rng.uniform(0.31, 1.35)
        points = []
        for i in range(22):
            t = i / 21
            points.append(top + r * (radial * t + Y * (rise * t - 1.09 * t * t)))
        p.pipe(points, 0.016, "Moss", 6)
        for k in range(3, 21):
            t = k / 21
            for s in (-1, 1):
                root = points[k]
                extent = (0.16 + 0.36 * sin(t * pi)) * rng.uniform(0.76, 1.17)
                blade = extent * (s * sideways + radial * 0.39)
                tint = rng.choice(("Laurel", "Laurel", "Moss", "Lime"))
                ids = p.points(
                    (
                        root,
                        root + radial * 0.083,
                        root + blade * 0.6 + radial * 0.059 - Y * 0.066,
                        root + blade - Y * extent * 0.81,
                        root + blade * 0.6 - Y * 0.078,
                    )
                )
                p.face(ids, tint)
    p.finish(f"Motel • palm {seed}")


def motel_palms(group):
    # Use the actual 20 mm paving. The central palm grows in the back court
    # beyond the gallery, with the service cables clear of both crowns.
    for seed, x, z, height, lean in (
        (76, -8.615, 1.53, 6.84, (.158, -.097)),
        (77, -7.46, -4.46, 7.92, (-.285, .488)),
        (78, .91, -11.91, 8.94, (.388, -.501)),
        (79, 6.91, -3.35, 8.07, (.065, .422)),
        (80, 11.61, -4.116, 7.31, (.137, .295)),
        (81, -9.815, 1.284, 9.33, (-.852, .208)),
    ):
        palm(group, (x, .020, z), height, lean, seed)


def impact_post(p, base):
    # A drawn-steel sleeve sits on a cast, rubber-isolated flange. The
    # chamfered anchor heads catch the light even in the wide composition.
    p.lathe(base, Y, [(-0.002, 0.136), (0.009, 0.136), (0.011, 0.132)], "Tar", 48)
    p.lathe(
        base,
        Y,
        [(0.009, 0.128), (0.018, 0.128), (0.023, 0.123), (0.023, 0.079), (0.03, 0.074), (0.048, 0.068), (0.058, 0.068)],
        "Gunmetal",
        48,
    )
    for dx, dz in circle(4):
        location = base + Vector((0.103 * dx, 0.023, 0.103 * dz))
        p.lathe(location, Y, [(-0.001, 0.019), (0.003, 0.019), (0.004, 0.017)], "Exterior Gutter", 16)
        p.bolt(location + Y * 0.004, Y, 0.013, "Tarnish")
        p.rod(location + Y * 0.013, location + Y * 0.018, 0.0065, "Exterior Gutter", 12)
    p.lathe(
        base,
        Y,
        [
            (0.048, 0.063),
            (0.065, 0.066),
            (0.079, 0.066),
            (0.081, 0.062),
            (0.102, 0.059),
            (0.905, 0.059),
            (0.912, 0.056),
        ],
        "Saffron",
        40,
    )
    for y in (0.71, 0.846):
        p.lathe(
            base,
            Y,
            [(y - 0.033, 0.058), (y - 0.031, 0.06), (y + 0.031, 0.06), (y + 0.033, 0.058)],
            "Tar",
            40,
            loop=True,
        )
        p.lathe(
            base,
            Y,
            [(y - 0.025, 0.059), (y - 0.023, 0.061), (y - 0.011, 0.061), (y - 0.01, 0.059)],
            "Linen",
            40,
            loop=True,
        )
    p.lathe(
        base,
        Y,
        [(0.906, 0.057), (0.912, 0.061), (0.925, 0.06), (0.943, 0.049), (0.952, 0.032), (0.955, 0.014)],
        "Saffron",
        40,
    )
    p.lathe(base, Y, [(0.902, 0.057), (0.903, 0.06), (0.907, 0.06), (0.908, 0.057)], "Tarnish", 40, loop=True)


def forecourt(group):
    roadside.fuel_pavilion(group)
    p = Part(group)
    # Three posts stand on asphalt. The fourth is on the concrete apron,
    # 100 mm higher. Keep the complete flange inside each surface.
    for x, ground, z in ((3.39, 0, 0.78), (5.81, 0, 0.56), (-5.70, 0, 1.58), (1.47, 0.10, -0.38)):
        impact_post(p, Vector((x, ground, z)))
    for x in (1.54, 3.63, 5.76):
        p.pipe([(x, 4.02, -1.02), (x, 3.72, -1.02), (x, 3.72, -1.5)], 0.049, "Exterior Gutter", 12, 0.096)
    for j in range(21):
        p.box((1.44 + j * 0.22, 3.86, -3.52), (0.028, 0.062, 3.73), "Exterior Gutter")
    for x in (1.49, 5.82):
        p.rod((x, 5.238, -1.29), (x, 5.82, -1.29), 0.023, "Exterior Gutter")
        p.rod((x, 5.79, -1.29), (x, 5.88, -1.29), 0.042, "Exterior Beacon")
    p.finish("Service bay • fluted soffit and impact posts")

    p = Part(group, (-7.39, 0.03, -0.58), pi * 0.43)
    shop_shade(p, (0, 2.56, 0.1), 3.13, 1.11, "Aka", "Linen", 13)
    for x in (-1.27, 1.27):
        p.rod((x, 0.13, 0.166), (x, 3.74, 0.166), 0.063, "Tarnish", 16)
        p.rod((x, 2.24, 0.227), (x, 3.64, 0.227), 0.021, "Cold tube")
    for j in range(4):
        p.box((0, 2.61 + j * 0.105, 0.146), (2.35, 0.062, 0.064), "Gunmetal", 0.013)
    condenser(p, 1.02, 1.3, 0.14, 0.92)
    p.finish("Service bay • rolling stock and workshop")
    motel_palms(group)
    service = Part(group)
    for x, z, s in ((-11.6, -6.73, 1), (11.2, -6.88, -1)):
        service.lathe(
            (x, 0, z), Y, [(0, 0.199), (0.49, 0.191), (0.53, 0.136), (8.99, 0.089), (9.04, 0.074)], "Soot", 24
        )
        for i in range(4):
            y = 8.71 - 0.156 * i
            service.lathe((x, y, z), Y, [(-0.043, 0.102), (0.044, 0.101)], "Gunmetal", 22)
            service.rod((x, y, z), (x + 0.236 * s, y, z), 0.024, "Exterior Gutter", 12)
            for j in range(4):
                u = x + s * (0.115 + 0.033 * j)
                service.rod((u, y, z), (u + 0.014 * s, y, z), 0.052, "Salt", 14)
        service.pipe(
            [(x + 0.03 * s, 8.266, z), (x + 0.14 * s, 7.872, z), (x + 0.14 * s, 0.27, z)], 0.021, "Tar", 10, bend=0.084
        )
        service.box((x + 0.14 * s, 1.446, z), (0.206, 0.448, 0.302), "Shale", 0.018, bevel=0.011)
    for i in range(4):
        cable(
            service,
            (-11.379, 8.71 - 0.156 * i, -6.73),
            (10.979, 8.71 - 0.156 * i, -6.88),
            1.21 + i * 0.119,
            0.013,
            "Tar",
            64,
        )
    service.finish("Lodge • end poles, ceramic insulators and service cables")
    sidewalk(group, 7.51, 0.021, 0.19, 0, 881, sacks=1)
    sidewalk(group, -4.71, 0.12, 7.17, pi, 15, False)


def market(group):
    dai_pai_dong.build(group)
    # Stack workshop extensions above the old roofs without closing the bar sightline.
    for i, (x, z, h, yaw, w) in enumerate(
        (
            (-2.93, -6.885, 7.41, 0, 4.86),
            (2.41, -5.85, 7.01, 0, 5.58),
            (-6.36, 1.90, 6.26, pi / 2, 4.89),
            (7.23, -4.42, 5.93, 0, 3.12),
        )
    ):
        walkup(group, (x, h, z), yaw, 4 + i % 2, 44 + i, w)
    p = Part(group)
    for s in (-1, 1):
        x = -3.21 if s < 0 else 5.67
        for k in range(3):
            u = x + 0.126 * k
            p.pipe(
                [(u, 0.05, -1.12), (u, 3.41, -1.12), (u + s * 0.44, 3.75, -1.12), (u + s * 0.44, 6.71, -1.12)],
                0.041 if k else 0.065,
                "Tarnish",
                12,
                0.11,
            )
            for j in range(8):
                p.rod((u, 0.32 + j * 0.408, -1.12), (u, 0.36 + j * 0.408, -1.12), 0.081, "Gunmetal")
    # Stagger the auxiliary condensers above the original sill units. Their
    # feet bolt to the outer cage rails, clear of glazing and roof plumbing.
    for x, base, wall in (
        (-4.69, 7.41, -6.885), (-2.06, 7.41, -6.885),
        (.216, 7.01, -5.85), (3.918, 7.01, -5.85),
    ):
        for dx in (-.266, .266):
            p.box((x+dx, base+1.128, wall+.606), (.064, .061, .142), "Gunmetal")
        condenser(p, x, base+1.377, wall+.641, .83)
    # Match the two rows of ceramic insulators on the retained street pole.
    # Each drop runs back behind the parapet before crossing the display.
    for j, z in enumerate((-1.70, -1.35, -0.95, -0.60)):
        for row in range(2):
            start = (5.55, 6.77 - row * 0.45, z)
            end = (4.71 + j * 0.37 + row * 0.25, 7.43 + row * 0.63, -5.83)
            cable(p, start, end, 0.28 + j * 0.053, 0.013, "Tar", 20)
    # Anchor both ends of the high run on sloped, braced crossarms. Each
    # service wire terminates at the throat of a separate porcelain insulator.
    pole_x, pole_z = 7.713, 1.228
    p.lathe(
        (pole_x, 0.021, pole_z),
        Y,
        [(0, 0.129), (0.17, 0.129), (0.22, 0.113), (8.73, 0.083), (9.46, 0.078)],
        "Shale",
        22,
    )
    for y in (1.62, 3.19, 5.59, 6.97, 8.15, 8.849, 9.27):
        p.lathe((pole_x, y, pole_z), Y, [(-0.027, 0.121), (0.027, 0.121)], "Gunmetal", 16)
    for side in (-1, 1):
        x = -4.36 if side < 0 else 6.48
        back = x + side * 0.181
        wall = -6.36 if side < 0 else pole_x

        def terminal(index):
            z = (0.15 if side < 0 else -0.77) + index * 0.237
            y = 7.29 + index * 0.112 if side < 0 else 8.15 + index * 0.16
            return back, y, z

        p.beam(terminal(-0.39), terminal(7.39), 0.084, 0.079, "Gunmetal")
        for i in (0, 7):
            _, y, z = terminal(i)
            wall_z = z if side < 0 else pole_z
            p.beam((wall, y, wall_z), (back, y, z), 0.078, 0.094, "Gunmetal")
            p.rod((wall, y - 0.592, wall_z), (back, y, z), 0.025, "Tarnish", 10)
            if side < 0:
                p.box((wall, y - 0.294, z), (0.118, 0.746, 0.191), "Exterior Gutter", 0.015)
        for i in range(8):
            _, y, z = terminal(i)
            p.rod((back, y, z), (x, y, z), 0.018, "Tarnish", 9)
            p.lathe(
                (x, y, z),
                (side, 0, 0),
                [
                    (-0.014, 0.038),
                    (0.011, 0.058),
                    (0.028, 0.027),
                    (0.061, 0.029),
                    (0.068, 0.061),
                    (0.087, 0.057),
                    (0.104, 0.026),
                    (0.137, 0.041),
                ],
                "Linen",
                14,
            )
    for i in range(8):
        z = 0.15 + i * 0.237
        cable(p, (-4.36, 7.29 + i * 0.112, z), (6.48, 8.15 + i * 0.16, z - 0.92), 0.5 + i * 0.108, 0.013, "Tar", 32)
    # Keep the east string outboard of the classic camera's orbit. The
    # bracket rises above the projecting tea-house sign, with a brace back
    # to the collar on the pole. Reuse both pivots for the physical cord.
    east_start = (5.606, 7.438, -0.234)
    east_end = (8.18, 6.53, 3.21)
    for point, wall in (
        ((-4.87, 5.13, 4.26), (-5.93, 5.13, 4.12)),
        ((-3.42, 5.02, -0.14), (-3.31, 5.22, 0.227)),
        (east_start, (5.55, 6.64, -0.52)),
        (east_end, (pole_x, 9.27, pole_z)),
    ):
        p.rod(point, wall, 0.023, "Gunmetal", 12)
        p.rod(point, Vector(wall) - Y * 0.421, 0.014, "Tarnish", 10)
        p.lathe(point, Y, [(-0.051, 0.025), (0.041, 0.031)], "Linen", 12)
    for y in (4.89, 6.73):
        p.beam((pole_x, y, pole_z), (7.96, y, 2.39), 0.057, 0.049, "Gunmetal")
    p.finish("Kowloon • copper drains and service drops")
    # Blade signs rise in perspective along the two sides of the lane.
    for i, (x, y, z, a, text, ink, bg) in enumerate(
        (
            (-4.21, 4.67, 4.62, 0.29, "南記冰室", "Aquamarine", "Indigo"),
            (-4.86, 5.44, 2.85, 0.53, "金龍麻雀", "Vermilion", "Sugi"),
            (-3.28, 6.14, 0.24, 0.64, "大華旅社", "Rice paper", "Dye"),
            (-2.34, 6.58, -1.67, 0.15, "永安藥行", "Cold tube", "Canvas"),
            (5.24, 5.81, -0.89, -0.26, "海鮮酒家", "Apricot", "Dye"),
            (6.95, 4.67, 0.89, -0.79, "永利押", "Aquamarine", "Indigo"),
            (7.93, 5.81, 2.44, -0.51, "龍鳳茶樓", "Vermilion", "Tar"),
        )
    ):
        p = Part(group, (x, y, z), a)
        for h in (-0.92, 0.92):
            p.beam((0, h, -0.07), (-0.83 if x < 0 else 0.83, h, -1.14), 0.084, 0.106, "Gunmetal")
        lightbox(p, 0, 0, 0, 0.71, 2.75, text, ink, bg, True)
        p.finish("Kowloon • " + text)
    paper_line(group, (-4.87, 5.13, 4.26), (-3.42, 5.02, -0.14), 0.83, 7, 4, 0.8)
    paper_line(group, east_start, east_end, 0.159, 5, 48, 0.746)
    p = Part(group, (-3.13, 0.023, 1.65), pi / 2)
    shop_shade(p, (0, 2.39, 0.021), 2.84, 1.05, "Canvas", "Canvas", 9)
    for j in range(2):
        p.box((0, 0.24 + 0.43 * j, 0.521 - 0.27 * j), (2.45, 0.417, 0.592), "Sugi", 0.02, bevel=0.009)
        for i in range(4):
            crate(
                p,
                -0.85 + i * 0.57,
                0.459 + 0.43 * j,
                0.57 - 0.31 * j,
                ("Pear", "Saffron", "Aka")[(i + j) % 3],
                73 + 4 * j + i,
            )
    for j in range(3):
        lantern(p, -0.85 + j * 0.88, 1.62, 1.102, 0.71, "Silk")
    p.finish("Kowloon • greengrocer")
    p = Part(group)
    # Stable planting seeds let the pots move clear of gratings without
    # changing the species, the container or the spread of the foliage.
    for x, z, r, seed in (
        (-0.02, -0.67, 0.32, 103),
        (4.13, -0.81, 0.37, 468),
        (3.96, 0.17, 0.22, 501),
        (-2.41, 3.26, 0.28, -136),
        (5.91, 3.48, 0.25, 696),
    ):
        planter(p, (x, 0.021, z), r, seed)
    # Empty glassware ready for collection in the two open return crates.
    for x, z, cols, level in ((3.55, 1.83, 5, 0.294), (3.93, 3.79, 3, 0.042)):
        for j in range(cols):
            for k in range(4):
                if (j + k) % 5:
                    retail.drink(
                        p,
                        (x + (j - (cols - 1) / 2) * 0.088, level, z + (k - 1.5) * 0.087),
                        6 + (j + k) % 3,
                        0.303,
                        0.034,
                        detail=False,
                    )
    p.finish("Kowloon • dry goods")
    sidewalk(group, -3.17, 0.024, 5.16, pi / 2, 62)
    sidewalk(group, 4.95, 0.024, 4.07, 0, 314, False)


def tyre_stack(kit, x, y, z, diameter, count):
    # The scan is an upright tyre. Rotate it about its own hub, then stack by
    # measured sidewall thickness, with a different tread registration per tyre.
    _, height, depth = set_dressing.size("old_tyre")
    pitch = depth * diameter / height
    lay_flat = Matrix.Rotation(pi / 2, 4, "X") @ Matrix.Translation((0, 0, -height / 2))
    for i in range(count):
        base = (x + 0.011 * sin(2.19 * i), y + pitch * 0.5 + i * (pitch - 0.002), z - 0.014 * cos(2.19 * i))
        ob = set_dressing.place(kit, "old_tyre", base, 1.704 * i, diameter)
        ob.matrix_world = ob.matrix_world @ lay_flat


def build(site, kit):
    town_finishes(kit)
    districts(site, kit.collection)
    pavement.build(site, kit)
    if site == "kowloon":
        retail.finishes(kit)
        market_kitchen.finishes(kit)
        set_dressing.place(kit, "plastic_crate_01", (3.93, 0.021, 3.79))
        for y in (0.021, 0.274):
            set_dressing.place(kit, "plastic_crate_02", (3.55, y, 1.83))
    if site == "konbini":
        retail.finishes(kit)
        retail.shop_stock(kit.collection)
        set_dressing.place(kit, "fire_hydrant", (1.735, 0.121, 1.232), 0.64)
        for y in (0.121, 0.386):
            set_dressing.place(kit, "plastic_crate_03", (-4.20, y, 1.325), -0.042)
    if site == "station":
        set_dressing.place(kit, "hand_truck", (6.34, 0.019, -1.41), -0.11)
        set_dressing.place(kit, "utility_box_01", (7.047, 0.019, -0.611), -0.13)
        set_dressing.place(kit, "tool_cart", (-6.369, 0.019, 0.113), 1.325, 0.873)
        set_dressing.place(kit, "trashbag", (7.635, 0.019, 1.294), -0.37)
        tyre_stack(kit, -6.421, 0.019, 1.157, 0.631, 3)
        tyre_stack(kit, 5.6, 0.101, -2.90, 0.689, 4)
    {"konbini": corner, "station": forecourt, "kowloon": market}[site](kit.collection)
