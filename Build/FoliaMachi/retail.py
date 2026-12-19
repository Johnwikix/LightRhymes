"""Packaged goods, periodicals and shopfront hardware. Metres with +Y up."""

from math import cos, pi, sin
from random import Random

from mathutils import Matrix, Vector

from fabrication import Part, Y, Z, label, lettering

# Label paper, ink and closure colours for the same supplier batches across stores.
STOCK = (
    ("soda", "CIDER", "Indigo", "Cold foil", "Linen", "Tarnish"),
    ("can", "珈琲", "Coffee lacquer", "Pulp", "Tar", "Cold foil"),
    ("can", "UME", "Aka", "Dye", "Linen", "Cold foil"),
    ("tea", "緑茶", "Bottle green", "Linen", "Exterior Jade", "Moss"),
    ("tea", "ほうじ茶", "Tea amber", "Pulp", "Sugi", "Saffron"),
    ("water", "水", "Clear PET", "Glaze", "Linen", "Cold foil"),
    ("ale", "MALT", "Tea amber", "Aka", "Linen", "Tarnish"),
    ("ale", "麦酒", "Bottle green", "Pulp", "Dye", "Aka"),
    ("ale", "銀", "Coffee lacquer", "Indigo", "Cold foil", "Cold foil"),
    ("soda", "檸檬", "Lime", "Saffron", "Sugi", "Exterior Jade"),
)


def finishes(kit):
    for name, tint, roughness, metal in (
        ("Cold foil", "#c3c7c3", 0.3, 0.81),
        ("Clear PET", "#b3d0d1", 0.24, 0.19),
        ("Coffee lacquer", "#382923", 0.21, 0.35),
        ("Bottle green", "#254939", 0.17, 0.11),
        ("Tea amber", "#6f3919", 0.16, 0.13),
        ("Carton white", "#eee9d9", 0.65, 0.04),
        ("Newsprint", "#b4afa2", 0.86, 0.02),
    ):
        kit.mat(name, tint, roughness, metal)


def wrap(p, origin, radius, text, width, height, ink):
    """Project the printed wordmark around the front of the paper band."""
    coords, tris = lettering(text, not text.isascii())
    out = radius + 0.0008
    positions = [
        Vector(origin) + Vector((out * sin(u * width / radius), v * height, out * cos(u * width / radius)))
        for u, v in coords
    ]
    ix = p.points(positions)
    for a, b, c in tris:
        if (positions[b] - positions[a]).cross(positions[c] - positions[a]).length_squared > 3e-18:
            p.face((ix[a], ix[b], ix[c]), ink)


def drink(p, base, kind, height, radius=0.034, detail=True):
    """Three bottle shoulders, highball tins, rolled seams and tamper rings."""
    family, text, body, wrap_coat, ink, cap = STOCK[kind]
    base = Vector(base)
    h, r = height, radius
    tin = family == "can"
    if tin:
        stem = [
            (0, 0.76),
            (0.019, 0.86),
            (0.054, 0.94),
            (0.078, 1),
            (0.842, 1),
            (0.915, 0.954),
            (0.946, 0.857),
            (0.971, 0.844),
        ]
        label_start, label_end = 0.15, 0.783
    else:
        neck = 0.387 if family == "ale" else 0.461 if family == "tea" else 0.511
        stem = [(0, 0.774), (0.012, 0.896), (0.033, 0.98), (0.068, 1)]
        if family == "ale":
            stem.extend(((0.572, 1), (0.629, 0.969), (0.668, 0.814), (0.707, 0.562), (0.773, 0.432)))
            label_start, label_end = 0.127, 0.551
        elif family == "water":
            stem.extend(((0.68, 1), (0.735, 0.963), (0.763, 0.838), (0.792, 0.897), (0.82, 0.858), (0.865, 0.528)))
            label_start, label_end = 0.299, 0.61
        else:
            stem.extend(((0.624, 1), (0.696, 0.991), (0.771, 0.87), (0.803, 0.641), (0.838, neck + 0.05)))
            label_start, label_end = 0.167, 0.618
        stem.extend(((0.881, neck), (0.921, neck), (0.929, neck + 0.041), (0.941, neck + 0.039), (0.95, neck)))
    segments = 24 if detail else 16
    p.lathe(base, Y, [(k * h, t * r) for k, t in stem], body, segments)
    if tin:
        # Aluminium tabs are separate from the lid and their shadows remain visible.
        p.lathe(
            base,
            Y,
            [
                (0.958 * h, 0.857 * r),
                (0.978 * h, 0.91 * r),
                (0.992 * h, 0.906 * r),
                (h, 0.845 * r),
                (0.987 * h, 0.782 * r),
                (0.96 * h, 0.767 * r),
            ],
            cap,
            segments,
        )
        if detail:
            p.box(base + Y * (0.989 * h) + Z * (0.209 * r), (0.78 * r, 0.002, 0.661 * r), "Gunmetal", 0.006)
            p.box(base + Y * (0.995 * h) - Z * (0.231 * r), (0.477 * r, 0.003, 0.926 * r), "Cold foil", 0.005)
            p.bolt(base + Y * h, Y, 0.003, "Gunmetal")
    else:
        lip = (neck + 0.092) * r
        p.lathe(
            base,
            Y,
            [
                (0.935 * h, lip),
                (0.957 * h, lip),
                (0.96 * h, lip * 0.94),
                (0.965 * h, lip),
                (0.992 * h, lip),
                (h, lip * 0.86),
            ],
            [cap, body, cap, cap, cap],
            segments,
        )
        if detail:
            p.lathe(
                base, Y, [(h * 0.904, lip * 0.9), (h * 0.917, lip * 0.934), (h * 0.921, lip * 0.861)], ink, segments
            )
            if family == "water":
                for k in (0.088, 0.131, 0.177, 0.226, 0.259, 0.637, 0.675):
                    p.lathe(
                        base,
                        Y,
                        [(h * k, r * 1.01), (h * k + 0.002, r * 1.018), (h * k + 0.003, r * 0.99)],
                        body,
                        segments,
                    )
    a, b = h * label_start, h * label_end
    p.lathe(
        base,
        Y,
        [(a, r * 1.005), (a + 0.004, r * 1.011), (b - 0.004, r * 1.011), (b, r * 1.005)],
        [ink, wrap_coat, ink],
        segments,
    )
    if detail:
        wrap(p, base + Y * lerp(a, b, 0.586), r * 1.012, text, r * 1.375, min(0.037, (b - a) * 0.399), ink)
        p.lathe(base, Y, [(lerp(a, b, 0.123), r * 1.021), (lerp(a, b, 0.151), r * 1.021)], body, segments)


def lerp(a, b, t):
    return a + (b - a) * t


def carton(p, base, index, height=0.212, width=0.084):
    """Gable-top cartons, pressure-sealed fins and side print."""
    title, colour, ink = (
        ("乳", "Carton white", "Indigo"),
        ("果実", "Saffron", "Linen"),
        ("豆乳", "Pulp", "Exterior Jade"),
        ("牛乳", "Indigo", "Carton white"),
    )[index % 4]
    x, y, z = base
    w = width
    d = w * 0.96
    h = height
    p.box((x, y + h * 0.384, z), (w, h * 0.768, d), colour, 0.0035, bevel=0.003)
    # Reverse z for sections swept up the carton.
    p.loft(
        [
            [(x + u * w / 2, y + h * t, z - v * s * d / 2) for u, v in ((-1, -1), (1, -1), (1, 1), (-1, 1))]
            for t, s in ((0.764, 1), (0.928, 0.061), (0.994, 0.061))
        ],
        [colour, ink],
    )
    p.box((x, y + h * 0.087, z), (w + 0.001, 0.026, d + 0.001), ink, 0.002)
    p.box((x, y + h * 0.368, z + d / 2), (0.79 * w, 0.006, 0.0015), ink, 0.0005)
    label(p, title, (x, y + h * 0.534, z + d / 2 + 0.001), w * 0.686, min(0.042, h * 0.206), ink)
    p.box((x, y + h * 0.145, z), (0.8 * w, 0.004, d + 0.0016), ink, 0.001)


def price(p, anchor, value, accent):
    x, y, z = anchor
    p.box(anchor, (0.142, 0.049, 0.008), "Gunmetal", 0.003)
    p.box((x, y, z + 0.004), (0.137, 0.045, 0.003), "Carton white", 0.002)
    p.box((x - 0.054, y, z + 0.006), (0.025, 0.043, 0.002), accent, 0.001)
    label(p, str(value), (x + 0.026, y, z + 0.006), 0.068, 0.028, "Dye")
    for i in range(4):
        p.box((x - 0.036 + i * 0.005, y - 0.004, z + 0.006), (0.002 + i % 2 * 0.001, 0.021, 0.002), "Tar")


def cooler(p):
    """Refrigerated display case facing the pedestrians, with two stocking depths."""
    rng = Random(703)
    for row, products in enumerate(
        (
            (9, 9, 2, 2, 2, 0, 0, 5, 5, 1, 1, 1, 2),
            (3, 3, 4, 4, 0, 0, 0, 9, 9, 9, 5, 5, 5),
            (6, 6, 7, 7, 7, 8, 8, 8, 3, 3, 4, 4, 4),
        )
    ):
        y = 0.386 + row * 0.346
        p.box((1.302, y - 0.022, 0.044), (1.592, 0.044, 0.222), "Gunmetal", 0.006)
        p.box((1.302, y + 0.032, 0.151), (1.596, 0.052, 0.018), "Exterior Gutter", 0.006)
        for col, kind in enumerate(products):
            x = 0.596 + 0.117 * col
            h = (0.214, 0.141, 0.178, 0.227, 0.239, 0.252, 0.305, 0.286, 0.27, 0.215)[kind]
            r = 0.041 if h < 0.25 else 0.037
            for rear in (True, False):
                if not rear and (col, row) in ((1, 1), (7, 2), (11, 0)):
                    continue
                z = (-0.001 if rear else 0.088) + rng.uniform(-0.005, 0.004)
                drink(p, (x, y, z), kind, h, r, detail=not rear)
            if col % 3 == 0 and col > 0:
                p.box((x - 0.057, y + 0.036, 0.053), (0.005, 0.079, 0.189), "Cold foil", 0.002)
        for index, x in enumerate((0.702, 1.116, 1.459, 1.857)):
            price(
                p,
                (x, y + 0.032, 0.164),
                ((128, 158, 168, 120), (168, 158, 198, 138), (245, 268, 268, 178))[row][index],
                "Saffron" if index % 2 else "Aka",
            )
    p.box((1.302, 0.181, 0.036), (1.599, 0.353, 0.182), "Oiled", 0.019, bevel=0.007)
    for k in range(5):
        p.box((1.302, 0.111 + 0.035 * k, 0.129), (1.467, 0.014, 0.011), "Gunmetal", 0.002)
    for x in (0.491, 2.113):
        p.box((x, 0.717, 0.048), (0.044, 1.419, 0.194), "Gunmetal", 0.007, bevel=0.004)
        for level in range(9):
            p.bolt((x, 0.332 + 0.121 * level, 0.145), Z, 0.006, "Cold foil")
    p.finish("Grocery • restocked cans, glass, PET, stamped lids, product cards")


def umbrellas(group):
    """Open wire basket with a rolled rim, a drip tray and wet folded umbrellas."""
    rack = Part(group, (-1.641, 0.124, 0.728))
    rack.lathe(
        (0, 0, 0), Y,
        [(-.003,.139), (.008,.146), (.021,.148), (.041,.148), (.048,.143),
        (.047,.138), (.018,.133), (.016,.126)], "Gunmetal", 44,
    )
    for h in (.046, .416, .463):
        rack.lathe(
            (0,h,0), Y, [(-.008,.143),(-.006,.149),(.006,.149),(.009,.145),(.009,.139),(-.008,.139)],
            "Exterior Gutter", 44, loop=True,
        )
    for k in range(20):
        for slope in (-1,1):
            path = []
            for j in range(19):
                a = pi * k / 10 + slope * j * .078
                path.append((.143*cos(a), .044+j*.0233, .143*sin(a)))
            rack.pipe(path, .0025, "Gunmetal", 7)
    rack.finish("Threshold • folded wire umbrella rack")
    for x, z, heading, lean, height, cloth, trim in (
        (-.067,-.029,2.811,.064,.923,"Indigo","Cold foil"),
        (.063,-.039,.261,.022,.833,"Carton white","Glaze"),
        (.019,.068,-1.04,.081,.887,"Saffron","Sugi"),
    ):
        p = Part(group, (-1.641+x, .139, .728+z),heading)
        h = height-.079
        axis=Vector((lean,1,0)).normalized()
        base=Vector((0,0,0))
        p.lathe(base, axis, [(0,.007),(.045,.008),(.047,.005),(h,.005)], "Cold foil", 16)
        rings=[]
        for t, radius in ((.063,.009),(.127,.017),(.434,.033),(.549,.042),(.581,.035),
                          (.627,.035),(.688,.041),(.804,.047),(.821,.033),(.829,.014)):
            ring=[]
            for j in range(64):
                a=2*pi*j/64+t*.851
                r=radius*(1-.179*sin(pi*j/8)**2)
                end=h*t + (.014*sin(pi*j/8)**2 if .68<t<.821 else 0)
                ring.append(axis*end+Vector((r*cos(a),-lean*r*cos(a),-r*sin(a))))
            rings.append(ring)
        p.loft(rings, cloth, True)
        p.lathe(base, axis, [(h*.581,.036),(h*.588,.037),(h*.62,.037),(h*.627,.036)],trim,28)
        p.bolt(axis*(h*.602)+Z*.036,Z,.005,"Cold foil")
        p.lathe(base, axis, [(h*.822,.013),(h*.866,.013),(h*.876,.01)],trim,18)
        center=axis*h+Vector((.049,0,0))
        path=[axis*(h*.865),axis*h]
        for j in range(1,27):
            a=pi*j/26
            path.append(center+Vector((-.049*cos(a),.049*sin(a),0)))
        path.append(center+Vector((.049,-.034,0)))
        p.pipe(path,.0115,trim,16)
        p.finish("Rain goods • wrapped parasol and curved handle")


def cold_aisle(p):
    rng = Random(81)
    for j in range(4):
        y = 0.42 + j * 0.331
        p.box((-2.41, y - 0.022, -0.68), (2.04, 0.044, 0.37), "Linen", 0.006)
        p.box((-2.41, y - 0.032, -0.489), (2.04, 0.059, 0.026), "Exterior Jade", 0.005)
        for k in range(24):
            x = -3.365 + 0.083 * k
            if j == 0:
                carton(p, (x, y, -0.572), k // 6, 0.232, 0.073)
            else:
                kind = ((3, 4, 9, 5, 3, 3), (2, 2, 1, 0, 9, 5), (6, 6, 7, 8, 3, 4))[j - 1][k // 4]
                if rng.random() > 0.071:
                    drink(
                        p,
                        (x, y, -0.57 + rng.uniform(-0.012, 0.013)),
                        kind,
                        (0.229, 0.172, 0.164, 0.209, 0.231, 0.236, 0.28, 0.266, 0.264, 0.198)[kind],
                        0.033,
                    )
        for i in range(6):
            price(p, (-3.217 + i * 0.329, y - 0.029, -0.475), rng.choice((120, 128, 146, 168, 210, 215, 298)), "Aka")
    p.box((-2.41, 0.268, -0.676), (2.016, 0.216, 0.341), "Gunmetal", 0.019, bevel=0.013)
    p.box((-2.41, 0.955, -0.849), (2.023, 1.56, 0.042), "Glaze", 0.013)


def periodical(p, base, index, height):
    """Print a curved bound cover over visible page stock with a rolled spine."""
    title, cover, ink, disc = (
        ("週刊", "Dye", "Carton white", "Pulp"),
        ("東京", "Indigo", "Linen", "Aka"),
        ("波", "Exterior Jade", "Linen", "Saffron"),
        ("旅", "Pulp", "Sugi", "Aka"),
        ("MONO", "Coffee lacquer", "Linen", "Tarnish"),
        ("暮らし", "Linen", "Indigo", "Exterior Jade"),
        ("山", "Moss", "Linen", "Saffron"),
        ("海", "Glaze", "Newsprint", "Cold foil"),
        ("猫", "Aka", "Linen", "Saffron"),
        ("JAZZ", "Tar", "Saffron", "Aka"),
        ("MOTO", "Indigo", "Linen", "Saffron"),
        ("画報", "Sugi", "Carton white", "Aka"),
        ("鉄道", "Carton white", "Exterior Jade", "Aka"),
    )[index % 13]
    origin = Vector(base)
    r = Matrix.Rotation(-0.176 - 0.026 * (index % 3), 3, "X")

    def at(x, y, z):
        return origin + r @ Vector((x, y, z))

    w = 0.173 if index % 4 else 0.186
    h = height
    p.box(at(0, h * 0.5, -0.009), (w, h, 0.018), "Newsprint", 0.0018, r, 0.001)
    for i in range(3):
        p.box(at(0, h * 0.5, -0.014 + 0.004 * i), (w + 0.001, h + 0.0004, 0.001), "Carton white", 0.0003, r)
    p.box(at(0, h * 0.5, 0.0006), (w + 0.002, h + 0.002, 0.0015), cover, 0.0007, r)
    p.rod(at(-w * 0.5, 0.002, -0.008), at(-w * 0.5, h - 0.002, -0.008), 0.0097, cover, 10)

    def print_face(word, x, y, w, h, mat):
        q, tris = lettering(word, not word.isascii())
        block = p.points(at(x + w * u, y + h * v, 0.0023) for u, v in q)
        for a, b, c in tris:
            p.face((block[a], block[b], block[c]), mat)

    print_face(title, 0, 0.825 * h, 0.822 * w, 0.219 * h, ink)
    print_face(str((index * 3) % 12 + 1), 0.367 * w, 0.643 * h, 0.116 * w, 0.075 * h, ink)
    p.rod(at(-0.159 * w, 0.427 * h, 0.0013), at(-0.159 * w, 0.427 * h, 0.0027), 0.263 * w, disc, 30)
    # Different cover illustrations sit behind the small caption lines.
    if index % 3 == 0:
        for i, x in enumerate((-0.247, -0.04, 0.107, 0.272)):
            rise = (0.307, 0.502, 0.437, 0.236)[i]
            p.box(at(w * x, h * (0.125 + rise * 0.5), 0.0032), (0.167 * w, h * rise, 0.0008), ink, 0.0003, r)
    elif index % 3 == 1:
        for k in range(3):
            p.face(
                p.points(
                    [
                        at((-0.46 + k * 0.193) * w, h * 0.135, 0.0031),
                        at((0.116 + k * 0.187) * w, h * 0.135, 0.0031),
                        at((-0.102 + k * 0.18) * w, h * (0.476 - k * 0.084), 0.0031),
                    ]
                ),
                ink,
            )
    else:
        p.rod(at(0.06 * w, 0.341 * h, 0.003), at(0.06 * w, 0.341 * h, 0.004), 0.272 * w, ink, 28)
        p.rod(at(0.06 * w, 0.341 * h, 0.004), at(0.06 * w, 0.341 * h, 0.005), 0.121 * w, cover, 20)
    for i in range(3):
        p.box(at(-0.091 * w, 0.072 * h + i * 0.005, 0.0045), (0.663 * w - 0.021 * i, 0.002, 0.001), ink, 0.0004, r)


def newsstand(group):
    """Two tiers of publications retained by folded metal trays and wire rails."""
    rng = Random(4119)
    p = Part(group)
    for row in range(2):
        y = 1.066 + row * 0.174
        z = 0.258 - row * 0.119
        p.box((-3.051, y - 0.008, z - 0.06), (2.791, 0.018, 0.117), "Gunmetal", 0.004, bevel=0.004)
        for x in (-4.416, -3.513, -2.596, -1.68):
            p.box((x, 1.167, z - 0.113), (0.014, 0.216, 0.012), "Exterior Gutter", 0.003)
            p.rod((x, y - 0.008, z + 0.006), (x, y + 0.077, z + 0.006), 0.0045, "Cold foil")
        p.rod((-4.42, y + 0.074, z + 0.009), (-1.68, y + 0.074, z + 0.009), 0.005, "Cold foil", 16)
        p.box((-3.051, y + 0.016, z + 0.008), (2.787, 0.035, 0.012), "Exterior Gutter", 0.003)
        for k in range(13):
            x = -4.328 + k * 0.213
            h = rng.uniform(0.234, 0.285)
            if (row, k) not in ((0, 4), (1, 1), (1, 10)):
                periodical(p, (x, y + 0.002, z - 0.014), k + row * 7, h)
            if row == 0 and k % 2 == 0:
                price(p, (x, 1.027, 0.285), rng.choice((390, 480, 570, 650, 720)), "Indigo")
    p.finish("Newsstand • edition covers, loose pages, brass guards and tickets")


def entrance(group):
    p = Part(group)
    for z in (0.404, 0.467):
        p.box((-0.4, 0.158, z), (3.579, 0.019, 0.026), "Cold foil", 0.004, bevel=0.004)
        for i in range(13):
            p.bolt((-2.068 + i * 0.278, 0.166, z), Y, 0.0045, "Gunmetal")
    p.box((-0.4, 0.154, 0.435), (3.579, 0.021, 0.049), "Tar", 0.003)
    p.box((-0.4, 0.141, 0.501), (1.98, 0.041, 0.062), "Exterior Gutter", 0.008, bevel=0.004)
    p.box((-0.4, 2.203, 0.493), (3.532, 0.038, 0.041), "Tarnish", 0.007, bevel=0.008)
    for s in (-1, 1):
        x = -0.4 + s * 0.947
        p.box((x, 1.169, 0.388), (0.031, 2.016, 0.018), "Glaze", 0.004)
        p.box((x, 2.28, 0.51), (0.018, 0.113, 0.016), "Exterior Gutter", 0.003)
        p.bolt((x, 2.281, 0.521), Z, 0.0055, "Cold foil")
    # Extend the threshold underneath the leading jamb and its open pocket.
    p.box((0.986, 0.141, 0.431), (0.825, 0.039, 0.096), "Shale", 0.008, bevel=0.006)
    p.box((-0.4, 2.164, 0.507), (0.275, 0.064, 0.048), "Gunmetal", 0.021, bevel=0.011)
    p.box((-0.4, 2.164, 0.531), (0.225, 0.041, 0.012), "Glaze", 0.013, bevel=0.005)
    for x in (-0.476, -0.324):
        p.lathe((x, 2.164, 0.538), Z, [(-0.003, 0.013), (0.004, 0.012), (0.009, 0.008)], "Glaze", 18)
    p.lens((-0.4, 2.169, 0.538), 0.013, 0.006, "Aquamarine", 0.002)
    p.finish("Entry • sliding door track, drainage and occupancy sensor")


def display_samples(group, index):
    # The RainyCorner donor is scaled into the original one-metre machine.
    # Its glass and backing leave a 69 mm deep bay. Keep every sample,
    # including the foil seam, inside that reveal and on its own tray.
    p = Part(group, (1.5545, 0.12, (-3.25, -4.30)[index]), pi / 2)
    stock = (
        ((1, 2, 0, 9), (3, 3, 5, 4), (1, 1, 4, 2), (3, 4, 5, 0)),
        ((5, 4, 0, 9), (2, 0, 2, 1), (9, 9, 4, 4), (0, 2, 9, 5)),
    )[index]
    for row, products in enumerate(stock):
        y = (0.995 - 0.032 + 0.28 * row) * 1.83 / 2.283
        for col, item in enumerate(products):
            x = (-0.230 + col * 0.155) * 1.04 / 0.82
            h = (0.182, 0.114, 0.151, 0.201, 0.189, 0.203, 0.190, 0.191, 0.191, 0.163)[item]
            drink(p, (x, y, 0), item, h, 0.0307)
            # Separate paper price strip and dispensing switch identification.
            p.box((x + 0.056, y - 0.023, 0.018), (0.062, 0.027, 0.006), "Carton white", 0.002)
            label(
                p,
                str((130, 110, 110, 150, 140, 110, 190, 190, 180, 130)[item]),
                (x + 0.056, y - 0.021, 0.0214),
                0.052,
                0.013,
                "Tar",
            )
            p.box((x + 0.056, y - 0.034, 0.021), (0.059, 0.004, 0.002), "Aka" if item == 1 else "Indigo")
            p.box((x, y - 0.024, 0.029), (0.084, 0.005, 0.004), "Tarnish", 0.001)
            if (row, col, index) in ((0, 2, 0), (2, 3, 1)):
                p.box((x, y + 0.032, 0.032), (0.081, 0.037, 0.004), "Aka", 0.002)
                label(p, "売切", (x, y + 0.032, 0.0342), 0.063, 0.022, "Carton white")
        for edge in (-0.336, 0.339):
            p.box((edge, y + 0.045, -0.019), (0.012, 0.092, 0.029), "Tarnish", 0.003)
    p.box((0, 1.746, 0.031), (0.721, 0.047, 0.012), "Indigo" if index else "Aka", 0.004)
    label(p, "つめたい" if index else "あたたかい", (0, 1.744, 0.038), 0.336, 0.032, "Linen")
    for j in range(5):
        p.box((-0.172, 0.060 + 0.018 * j, -0.051), (0.322, 0.007, 0.014), "Gunmetal", 0.001)
    p.finish("Cold drinks • fitted display samples, prices and warm selectors")


def chilled_wall(group):
    p = Part(group)
    rng = Random(951)
    rows = ((0, 9, 0, 2, 0), (3, 3, 4, 4, 5), (1, 1, 2, 0, 5), (4, 3, 5, 7, 8), (5, 4, 3, 6, 7))
    widths = (0.040, 0.039, 0.042, 0.040, 0.037, 0.038, 0.039, 0.038, 0.037, 0.041)
    heights = (0.215, 0.155, 0.171, 0.242, 0.251, 0.275, 0.305, 0.286, 0.260, 0.198)
    for row, stock in enumerate(rows):
        # Retain the actual donor racks and five door handles. The bottom
        # deck meets the plinth while subsequent rows are on 330 mm centres.
        y = 0.32 + 0.33 * row
        p.box((-3.12, y - 0.009, -4.622), (3.456, 0.026, 0.019), "Tarnish", 0.004)
        for door, item in enumerate(stock):
            x = -4.56 + 0.72 * door
            for col in range(6):
                variant = (item + 1) % 6 if col in (0, 1) and (door + row) % 3 == 0 else item
                u = x + (col - 2.5) * 0.103
                for rear in (True, False):
                    if not rear and rng.random() < 0.145:
                        continue
                    z = (-4.863 if rear else -4.691) + rng.uniform(-0.007, 0.006)
                    drink(p, (u, y, z), variant, heights[variant], widths[variant], detail=not rear)
            if row:
                price(p, (x + 0.137, y - 0.015, -4.611), 90 + item * 10, "Dye" if row == 1 else "Indigo")
            for j in range(3):
                p.box((x, y + 0.052 + 0.093 * j, -5.119), (0.653, 0.012, 0.009), "Exterior Gutter")
        for u in (-4.46, -3.66, -2.23):
            p.box((u, y + 0.156, -5.093), (0.009, 0.317, 0.032), "Gunmetal")
    p.finish("Walk-in cooler • glass-bay drinks, prices and rear ventilation")


def packet(p, base, index, height):
    """Pinched pillow pack with heat seals, fluted sides and a registered print band."""
    x, y, z = base
    body, ink, title = (
        ("Aka", "Linen", "梅"),
        ("Saffron", "Dye", "塩"),
        ("Indigo", "Linen", "海苔"),
        ("Exterior Jade", "Carton white", "抹茶"),
    )[index % 4]
    sections = []
    for h, width, depth, skew in (
        (0, 0.055, 0.016, 0),
        (0.087, 0.052, 0.032, 0.005),
        (0.268, 0.048, 0.039, 0.003),
        (0.744, 0.049, 0.034, -0.005),
        (0.934, 0.056, 0.014, -0.008),
        (1, 0.057, 0.004, -0.009),
    ):
        ring = []
        for j in range(20):
            a = 2 * pi * j / 20
            ring.append((x + width * cos(a), y + height * h, z - depth * sin(a) + skew))
        sections.append(ring)
    p.loft(sections, [ink, body, body, body, ink], True)
    p.box((x, y + height - 0.006, z - 0.009), (0.112, 0.012, 0.006), body, 0.002)
    p.box((x, y + 0.46 * height, z + 0.038), (0.064, 0.067, 0.003), ink, 0.005)
    label(p, title, (x, y + 0.46 * height, z + 0.04), 0.059, 0.041, body)
    for side in (-1, 1):
        p.rod((x + 0.049 * side, y + 0.026, z), (x + 0.048 * side, y + 0.82 * height, z - 0.002), 0.003, body, 6)


def shop_stock(group):
    for index in range(2):
        display_samples(group, index)
    chilled_wall(group)
    rng = Random(1117)
    for island, z in enumerate((-1.75, -3.15)):
        p = Part(group, (-2.95, 0.16, z))
        p.box((0, 0.050, 0), (3.151, 0.100, 0.812), "Gunmetal", 0.012, bevel=0.008)
        p.box((0, 0.750, 0), (3.100, 1.305, 0.062), "Carton white", 0.012, bevel=0.005)
        for u in (-1.567, 0, 1.567):
            p.box((u, 0.757, 0), (0.046, 1.482, 0.117), "Exterior Gutter", 0.005, bevel=0.003)
            for s in (-1, 1):
                if u:
                    p.box((u, 0.743, 0.349 * s), (0.045, 1.455, 0.042), "Pulp", 0.006, bevel=0.003)
                for j in range(18):
                    p.box((u, 0.142 + j * 0.074, s * 0.06), (0.009, 0.032, 0.008), "Tar", 0.002)
        for h in (0.119, 0.450, 0.780, 1.100):
            p.box((0, h - 0.013, 0), (3.126, 0.026, 0.841), "Carton white", 0.008, bevel=0.003)
            for s in (-1, 1):
                p.box((0, h - 0.012, s * 0.419), (3.123, 0.037, 0.022), "Indigo", 0.007)
                p.rod((-1.561, h + 0.047, s * 0.402), (1.561, h + 0.047, s * 0.402), 0.005, "Tarnish", 8)
        p.finish("Shop gondola • slotted uprights and wire deck guards")
        for side in (-1, 1):
            p = Part(group, (-2.95, 0.16, z), 0 if side > 0 else pi)
            for row, h in enumerate((0.119, 0.450, 0.780, 1.100)):
                for i in range(23):
                    x = (i - 11) * 0.131
                    if i % 4 == 0:
                        price(p, (x, h - 0.012, 0.434), 95 + (row * 13 + i * 3) % 137, "Dye")
                    if rng.random() < 0.076:
                        continue
                    kind = (i // 3 + row + island) % 4
                    v = (i // 4 + row * 2 + island) % 9
                    if kind == 0:
                        drink(p, (x, h, 0.323), v, 0.25 if v != 1 else 0.148, 0.047, side > 0)
                    elif kind == 1:
                        carton(p, (x, h, 0.316), v, 0.235 + 0.017 * (v % 3), 0.112)
                    else:
                        packet(p, (x, h, 0.333), v, 0.232 + 0.017 * (v % 4))
                for j in range(12):
                    x = (j - 5.5) * 0.241
                    p.box((x, h + 0.097, 0.139), (0.219, 0.194, 0.136), "Pulp" if j % 3 else "Carton white", 0.006)
                    p.box((x, h + 0.177, 0.139), (0.223, 0.019, 0.139), "Aka" if j % 3 else "Indigo", 0.003)
            p.finish("Shop gondola • pillow packs, cartons, cans and labels")
