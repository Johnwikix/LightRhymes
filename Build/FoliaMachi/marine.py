"""Aurelia fittings, interior joinery and wet-deck machinery, in the ship's local frame.

The finished floor and outboard direction of each compartment are local Y=0
and +Z respectively. Use the same Y-up frame for scanned safety equipment.
"""

from math import atan2, cos, pi, sin, tau
from random import Random

from mathutils import Vector

import set_dressing

WHITE, NAVY, BRASS = "Porcelain enamel", "Midnight hull", "Polished brass"
IVORY, STEEL, DARK = "Ivory fascia", "Stainless", "Graphite"
GLASS, TEAK, HONEY = "Balcony glass", "Teak", "Honey teak"
WIRE, CAST, PAINT, ROPE = "Steel wire", "Cast steel", "Deck machinery", "Manila line"


def palette(add):
    add(WIRE, "56616c", 0.42, 0.68)
    add(CAST, "68737b", 0.39, 0.74)
    add(PAINT, "678889", 0.29, kind=13)
    add(ROPE, "b2a078", 0.79)
    add("Chain grease", "413831", 0.41, 0.65)
    add("Chalk marks", "d4d8cd", 0.48)
    add("Blue fillet", "214a60", 0.38, 0.16)
    add("Hull refinish", "22556f", 0.34, kind=13)
    add("Hull splice", "1f4e67", 0.32, kind=13)
    add("Deck tread", "475257", 0.76, 0.25)
    add("Linen", "dfc698", 0.83)
    add("Pique", "dadbce", 0.7)
    add("Boucle", "9d5f49", 0.81)
    add("Lagoon upholstery", "416b74", 0.76)
    add("Rail wood", "7f502f", 0.24, kind=13)
    add("Walnut", "543426", 0.42)
    add("Damask", "b79c73", 0.78)
    add("Blackout", "726756", 0.89)
    add("Bath towel", "e1ddd4", 0.93)
    add("Navigation screen", "529598", 0.19, kind=11, glow=(0.181, 0.572, 0.679))
    add("Chart table lamp", "8acde2", 0.23, kind=11, glow=(0.366, 0.952, 1.12))
    add("Boat deck lamp", "ffdeaf", 0.24, kind=11, glow=(3.42, 1.81, 0.827))
    add("Voile", "d6bd99", 0.77, kind=11, glow=(0.086, 0.056, 0.032))
    add("Silver voile", "adbaba", 0.72, kind=11, glow=(0.038, 0.058, 0.077))
    add("Pilot amber", "ffa267", 0.26, kind=11, glow=(0.68, 0.23, 0.045))
    add("Engine ochre", "e48321", 0.28, kind=13)
    add("Rust bloom", "8a5e3e", 0.7, 0.2)


def circle(n):
    return [(cos(tau * i / n), sin(tau * i / n)) for i in range(n)]


def rounded(x0, x1, z0, z1, rx, rz=None, steps=8):
    rz = rx if rz is None else rz
    rx, rz = min(rx, (x1 - x0) * 0.499), min(rz, (z1 - z0) * 0.499)
    pts = []
    for i, (x, z) in enumerate(((x1 - rx, z1 - rz), (x0 + rx, z1 - rz), (x0 + rx, z0 + rz), (x1 - rx, z0 + rz))):
        for j in range(steps + 1):
            a = (i + j / steps) * pi / 2
            pts.append((x + rx * cos(a), z + rz * sin(a)))
    return pts


def case(g, center, size, corner, mat, bevel=None, steps=4):
    """Rounded plan and a narrow chamfer on both faces of a pressed shell."""
    x, y, z = center
    a, b, c = (v * 0.5 for v in size)
    bevel = min(corner * 0.31 if bevel is None else bevel, b * 0.52, a * 0.5, c * 0.5)
    layers = [(y - b, bevel), (y - b + bevel, 0.0), (y + b - bevel, 0.0), (y + b, bevel)]
    g.loft(
        [
            (h, rounded(x - a + k, x + a - k, z - c + k, z + c - k, max(0.0007, corner - k), steps=steps))
            for h, k in layers
        ],
        mat,
    )


def plate(g, center, size, corner, mat, steps=5):
    x, y, z = center
    a, b, c = (v * 0.5 for v in size)
    k = min(c * 0.56, corner * 0.32)
    rings = []
    for h, d in ((z - c, k), (z - c + k, 0.0), (z + c - k, 0.0), (z + c, k)):
        path = rounded(x - a + d, x + a - d, y - b + d, y + b - d, corner - d, steps=steps)
        rings.append([(u, v, h) for u, v in path])
    g.skin(rings, mat)


def eye(g, center, radii, wire, mat, plane="xy", sides=8):
    x, y, z = center
    a, b = radii
    if plane == "xz":
        path = [(x + a * u, y, z + b * v) for u, v in circle(28)]
    else:
        path = [(x + a * u, y + b * v, z) for u, v in circle(28)]
    g.pipe(path, wire, mat, sides, True)


def promenadelight(g):
    """Cast, finned wash luminaire. The diffusing face keeps its surveyed corners."""
    # A saddle plate, separate hinge cheeks and cable gland pick up the
    # curvature of the hull. The optical unit can tilt between the cheeks.
    plate(g, (0, 0.004, 0.005), (0.460, 0.094, 0.035), 0.028, NAVY)
    plate(g, (0, 0.004, 0.021), (0.444, 0.076, 0.011), 0.024, "Blue fillet")
    for side in (-1, 1):
        x = 0.201 * side
        for h in (-0.024, 0.023):
            g.rod((x, h, 0.025), (x, h, 0.034), 0.0074, STEEL, 6)
        with g.frame((x, 0, 0.073), side * pi / 2):
            plate(g, (0.009 * side, 0, 0), (0.101, 0.046, 0.013), 0.020, CAST)
            g.rod((0, 0, -0.018), (0, 0, 0.014), 0.018, DARK, 24)
            g.rod((0, 0, 0.012), (0, 0, 0.021), 0.013, STEEL, 24)
            g.rod((0, 0, 0.020), (0, 0, 0.025), 0.009, CAST, 6)
    g.pipe([(-0.129, 0.026, 0.024), (-0.15, 0.038, 0.031), (-0.151, 0.043, 0.054),
            (-0.144, 0.038, 0.070), (-0.132, 0.014, 0.084)], 0.0053, DARK, 10)
    g.rod((-0.129, 0.026, 0.018), (-0.129, 0.026, 0.034), 0.011, CAST, 8)
    # The lamp's local -Y axis is normal to the four measured emitter corners.
    with g.frame((0, -0.0365, 0.085), 0, atan2(0.037, 0.078)):
        case(g, (0, 0.025, 0), (0.383, 0.047, 0.111), 0.021, CAST, 0.005)
        case(g, (0, 0.049, 0.004), (0.355, 0.018, 0.104), 0.018, "Blue fillet", 0.003)
        for i in range(-8, 9):
            if i == -7:
                continue
            x = 0.019 * i
            case(g, (x, 0.063, 0.012), (0.006, 0.014, 0.081), 0.0028, STEEL, 0.001, 2)
        # Open gasket and bezel around, rather than across, the emitting aperture.
        rings = []
        for h, x, z, r in ((0.003, 0.184, 0.052, 0.012), (0.001, 0.191, 0.057, 0.013),
                           (-0.003, 0.190, 0.056, 0.013), (-0.006, 0.181, 0.05, 0.009),
                           (-0.003, 0.175, 0.045, 0.003), (0.003, 0.175, 0.045, 0.003)):
            rings.append((h, rounded(-x, x, -z, z, r, steps=4)))
        g.loft(rings, [DARK, CAST, STEEL, DARK, DARK], caps=False)
        # Enamel visor, rolled front lip, removable guard and its fasteners.
        plate(g, (0, 0.027, 0.058), (0.391, 0.061, 0.012), 0.016, IVORY, 5)
        plate(g, (0, 0.023, 0.065), (0.369, 0.043, 0.006), 0.012, NAVY, 4)
        g.rod((-0.173, 0.051, 0.065), (0.173, 0.051, 0.065), 0.0034, STEEL, 10)
        for x in (-0.169, -0.151, 0.151, 0.169):
            g.rod((x, 0.022, 0.066), (x, 0.022, 0.070), 0.0045, STEEL, 8)
        for j in range(-4, 5):
            g.box((j * 0.026, 0.028, 0.068), (0.015, 0.004, 0.0025), CAST)
    a = g.points([(-0.172, -0.018, 0.046), (0.172, -0.018, 0.046),
                  (0.172, -0.055, 0.124), (-0.172, -0.055, 0.124)])
    g.face(range(a, a + 4), "Hull wash")


def pad_beacon(g, center):
    """Recessed green edge light in a retainer integral with the helideck."""
    x, y, z = center
    with g.frame((x, y, z), 0):
        g.disc(0, -0.0275, 0, 0.052, 0.014, DARK, 36)
        g.disc(0, -0.022, 0, 0.049, 0.006, CAST, 36)
        g.ring((0, -0.018, 0), 0.042, 0.0024, STEEL, 36, 7)
        g.ring((0, -0.008, 0), 0.035, 0.0024, CAST, 36, 7)
        for c, s in circle(6):
            g.disc(0.045 * c, -0.017, 0.045 * s, 0.0032, 0.005, STEEL, 6)
            g.rod((0.037 * c, -0.021, 0.037 * s), (0.035 * c, -0.009, 0.035 * s), 0.0029, CAST, 8)
        # Area of the original 12 x 7 lens, integrated on the finer profile.
        k = 0.97833425
        g.oval((0, 0, 0), (0.033 * k, 0.022 * k, 0.033 * k), "Sidelight green", 36, 16)


def fairlead(g, p):
    """Welded chock with replaceable horizontal and vertical fairleads."""
    x, y, z = p
    plate(g, (x, y, z + 0.012), (0.273, 0.129, 0.035), 0.052, "Blue fillet", 7)
    plate(g, (x, y, z + 0.031), (0.237, 0.101, 0.012), 0.039, DARK, 7)
    path = rounded(x - 0.116, x + 0.116, y - 0.048, y + 0.048, 0.039)
    g.pipe([(a, b, z + 0.037) for a, b in path], 0.0095, CAST, 12, True)
    for side in (-1, 1):
        dx = 0.093 * side
        g.disc(x + dx, y, z + 0.051, 0.013, 0.072, STEEL, 24)
        g.rod((x - 0.078, y + side * 0.036, z + 0.044),
              (x + 0.078, y + side * 0.036, z + 0.044), 0.009, CAST, 24)
        for s in (-1, 1):
            h = y + 0.031 * s
            g.disc(x + dx, h, z + 0.051, 0.016, 0.008, CAST, 20)
            u, v = x + side * 0.113, y + 0.022 * s
            g.rod((u, v, z + 0.036), (u, v, z + 0.054), 0.005, STEEL, 6)


def stud_chain(g, points, width=0.045):
    """Alternating stud links on an arc-length parameterised centreline."""
    path = list(map(Vector, points))
    lengths = [(b - a).length for a, b in zip(path, path[1:])]
    length = sum(lengths)
    links = max(2, round(length / (width * 1.14)))
    pitch = length / links
    wire = width * 0.164
    guide = Vector((0, 0, 1))
    k = 0
    for i in range(links):
        d = pitch * (i + 0.5)
        while k < len(lengths) - 1 and d > lengths[k]:
            d -= lengths[k]
            k += 1
        tangent = (path[k + 1] - path[k]).normalized()
        normal = tangent.cross(guide)
        if normal.length < 0.02:
            normal = tangent.cross(Vector((1, 0, 0)))
        normal.normalize()
        guide = normal.cross(tangent).normalized()
        across = guide if i % 2 else normal
        p = path[k].lerp(path[k + 1], d / lengths[k])
        a, b = pitch * 0.5 + wire * 1.25, width * 0.415
        loop = [p + tangent * (a * u) + across * (b * v) for u, v in circle(20)]
        g.pipe(loop, wire, "Chain grease" if i % 3 else CAST, 9, True)
        g.rod(p - across * b, p + across * b, wire * 0.78, CAST, 8)


def anchor(g):
    """A recessed closing plate, chafing lip and a stockless anchor in its pocket."""
    plate(g, (0, -0.066, 0.009), (0.594, 0.292, 0.060), 0.071, "Blue fillet")
    plate(g, (0, -0.061, 0.038), (0.555, 0.268, 0.017), 0.065, DARK)
    # Elliptic hawse pipe above the anchor pocket.
    g.oval((-0.121, 0.112, 0.016), (0.165, 0.115, 0.036), "Blue fillet", 36, 13)
    g.oval((-0.121, 0.111, 0.047), (0.118, 0.075, 0.025), DARK, 32, 13)
    eye(g, (-0.121, 0.112, 0.056), (0.132, 0.086), 0.015, CAST, sides=12)
    eye(g, (-0.121, 0.111, 0.060), (0.111, 0.069), 0.0065, STEEL)
    for i in range(10):
        a = tau * i / 10
        x, y = -0.121 + 0.149 * cos(a), 0.111 + 0.105 * sin(a)
        g.rod((x, y, 0.022), (x, y, 0.039), 0.0065, CAST, 6)
    stud_chain(
        g, [(-0.135, 0.148, 0.045), (-0.115, 0.128, 0.081), (-0.055, 0.021, 0.121), (-0.040, -0.028, 0.125)], 0.032
    )
    eye(g, (-0.041, -0.026, 0.124), (0.032, 0.038), 0.010, CAST)
    # The head and both flukes share a heavy pivot. Each fluke tapers to a chisel edge.
    g.loft(
        [
            (-0.178, rounded(-0.017, 0.079, 0.076, 0.154, 0.022)),
            (-0.142, rounded(-0.012, 0.063, 0.079, 0.151, 0.020)),
            (-0.049, rounded(-0.064, -0.012, 0.093, 0.142, 0.014)),
        ],
        CAST,
    )
    g.rod((-0.111, -0.157, 0.117), (0.154, -0.157, 0.117), 0.041, CAST, 24)
    for side in (-1, 1):
        root = 0.023 + side * 0.091
        g.rod((root, -0.157, 0.118), (root + 0.064 * side, -0.107, 0.118), 0.035, CAST, 16)
        outline = []
        for y, d, w, z, t in (
            (-0.169, 0.018, 0.033, 0.107, 0.039),
            (-0.122, 0.056, 0.068, 0.12, 0.052),
            (-0.069, 0.080, 0.053, 0.096, 0.038),
            (0.005, 0.086, 0.006, 0.056, 0.007),
        ):
            x = root + side * d
            outline.append((y, rounded(x - w, x + w, z - t, z + t, 0.005, steps=3)))
        g.loft(outline, CAST)
        g.rod((root + 0.019 * side, -0.155, 0.142), (root + 0.083 * side, -0.035, 0.092), 0.008, STEEL, 8)
        g.rod((root, -0.157, 0.076), (root, -0.157, 0.164), 0.018, DARK, 16)
        g.rod((root, -0.157, 0.164), (root, -0.157, 0.170), 0.013, STEEL, 8)
    for x in (-0.235, 0.235):
        for y in (-0.16, 0.022):
            g.rod((x, y, 0.042), (x, y, 0.054), 0.008, CAST, 6)

    # Reinforcing web, wear strip and drain slots inside the docking pocket.
    lip = rounded(-0.287, 0.287, -0.202, 0.071, 0.061, steps=7)
    g.pipe([(x, y, 0.038) for x, y in lip], 0.0068, CAST, 10, True)
    for side in (-1, 1):
        x = side * 0.184
        g.rod((x, -0.157, 0.055), (x, -0.157, 0.103), 0.019, "Chain grease", 16)
        g.rod((x, -0.157, 0.101), (x, -0.157, 0.106), 0.015, CAST, 8)
        for i in range(3):
            plate(g, (x + 0.026 * (i - 1), -0.186, 0.048), (0.019, 0.008, 0.004), 0.0036, "Chain grease", 3)
    path = []
    for j in range(26):
        a = pi * (0.052 + 0.896 * j / 25)
        path.append((-0.121 + 0.138 * cos(a), 0.112 + 0.094 * sin(a), 0.058))
    g.pipe(path, 0.0052, STEEL, 9)


def coating(column, row):
    # Three close paint mixes with staggered plate breaks along the original stations.
    index = (column + 3 * (row // 2)) // 6
    return (NAVY, NAVY, "Hull refinish", NAVY, "Hull splice")[(index + row // 2) % 5]


def shell(g, hull_point, sheer):
    step = 26.2 / 106
    for side in (-1, 1):

        def patch(x, y):
            p = Vector(hull_point(x, y, side))
            tangent = side * (Vector(hull_point(x + 0.04, y, side)) - Vector(hull_point(x - 0.04, y, side)))
            up = Vector(hull_point(x, y + 0.04, side)) - Vector(hull_point(x, y - 0.04, side))
            yaw = atan2(-tangent.z, tangent.x)
            return g.frame(p, yaw, atan2(up.x * sin(yaw) + up.z * cos(yaw), up.y))

        def station(x, frac):
            h = 0.38 + frac * (sheer(x) - 0.38)
            a, y, z = hull_point(x, h, side)
            return a, y, z + 0.0017 * side

        # Narrow raised fillets and butt welds, deliberately interrupted at the white sheer.
        for frac in (0.0, 0.46, 0.82):
            path = [station(-13 + step * i, frac) for i in range(1, 106)]
            g.pipe(path, 0.0033, "Blue fillet", 6)
        for low, high, offset in ((0.0, 0.46, 3), (0.46, 0.82, 0)):
            for i in range(6 - offset, 104, 6):
                x = -13 + step * (i + 1)
                path = [station(x, low + (high - low) * j / 3) for j in range(4)]
                g.pipe(path, 0.0027, "Blue fillet", 6)
        # Service doors at the solid plating between consecutive portholes.
        for i in (21, 39, 61, 75):
            x = -13 + (i + 0.5) * step
            with patch(x, 0.741):
                plate(g, (0, 0, 0.0015), (0.284, 0.678, 0.011), 0.044, "Blue fillet")
                plate(g, (0, 0, 0.008), (0.252, 0.646, 0.011), 0.034, "Hull refinish")
                for s in (-1, 1):
                    g.box((-0.128, s * 0.197, 0.017), (0.050, 0.039, 0.014), CAST)
                    g.disc(-0.137, s * 0.197, 0.026, 0.009, 0.069, STEEL, 10)
                g.rod((0.086, -0.006, 0.019), (0.086, -0.006, 0.034), 0.021, CAST, 14)
                g.rod((0.086, -0.006, 0.035), (0.022, -0.006, 0.035), 0.007, STEEL, 9)
                g.box((0, 0.232, 0.016), (0.065, 0.021, 0.004), "Chalk marks")
        # Deck scuppers and open mooring fairleads are kept clear of the bottom-lit washes.
        for i in range(14, 91, 3):
            x = -13 + (i + 0.5) * step
            with patch(x, 0.38 + 0.754 * (sheer(x) - 0.38)):
                plate(g, (0, 0, 0.004), (0.143, 0.033, 0.016), 0.016, "Blue fillet", 3)
                plate(g, (0, 0, 0.012), (0.114, 0.015, 0.006), 0.007, DARK, 3)
        for x in (-11.63, -10.98, 8.57, 11.06, 11.72):
            with patch(x, 0.38 + 0.68 * (sheer(x) - 0.38)):
                fairlead(g, (0, 0, 0))
        # Paired depth scales close to the stem and transom. Keep the load-line decals free.
        for x in (-11.28, 11.57):
            for j in range(14):
                y = 0.079 + j * 0.054
                width = 0.083 if j % 5 == 0 else 0.046
                with patch(x, y):
                    g.box((0, 0, 0.003), (width, 0.011, 0.005), "Chalk marks")
                    if j % 5 == 0:
                        g.box((-0.036, 0.013, 0.003), (0.011, 0.023, 0.005), "Chalk marks")
        for x in (-10.58, -7.02, -3.99, 0.91, 4.12, 7.41, 9.16):
            with patch(x, 0.358):
                g.rod((0, 0, -0.024), (0, 0, 0.021), 0.037, "Blue fillet", 20)
                g.rod((0, 0, 0.020), (0, 0, 0.023), 0.025, DARK, 20)
                eye(g, (0, 0, 0.022), (0.029, 0.029), 0.004, CAST)
    g.finish("Welds, service doors, dock scales and mooring fairleads")


def windlass(g, side):
    """Hydraulic winch with a flanged warping end, brake and toothed cable lifter."""
    case(g, (0, -0.022, 0), (0.456, 0.110, 0.595), 0.039, "Blue fillet")
    case(g, (0, 0.031, 0), (0.421, 0.021, 0.565), 0.025, CAST)
    for x in (-0.174, 0.174):
        for z in (-0.236, -0.063, 0.067, 0.236):
            g.disc(x, 0.048, z, 0.011, 0.013, STEEL, 6)

    def spindle(z, w, r, m, n=28):
        g.rod((0, 0.171, (z - w * 0.5) * side), (0, 0.171, (z + w * 0.5) * side), r, m, n)

    for z in (-0.19, 0.039, 0.173):
        g.loft(
            [
                (0.042, rounded(-0.142, 0.142, z * side - 0.022, z * side + 0.022, 0.009)),
                (0.083, rounded(-0.116, 0.116, z * side - 0.017, z * side + 0.017, 0.008)),
                (0.182, rounded(-0.063, 0.063, z * side - 0.018, z * side + 0.018, 0.009)),
            ],
            PAINT,
        )
        spindle(z, 0.042, 0.061, PAINT)
    spindle(0.027, 0.683, 0.036, STEEL)
    spindle(-0.225, 0.127, 0.092, PAINT)
    for z in (-0.272, -0.249, -0.226, -0.203):
        spindle(z, 0.009, 0.099, CAST)
    # Rope turns around the drum are one continuous helical sweep.
    spindle(0.108, 0.099, 0.070, DARK)
    drum = [
        (0.079 * cos(a), 0.171 + 0.079 * sin(a), side * (0.059 + 0.099 * a / (tau * 6.5)))
        for a in [tau * i / 27 for i in range(176)]
    ]
    g.pipe(drum, 0.0072, ROPE, 7)
    for z in (0.057, 0.159):
        spindle(z, 0.010, 0.103, PAINT)
    for z, w, r in ((0.20, 0.031, 0.079), (0.24, 0.059, 0.065), (0.28, 0.023, 0.072), (0.304, 0.026, 0.093)):
        spindle(z, w, r, CAST)
    spindle(0.319, 0.009, 0.061, STEEL)
    spindle(0.324, 0.013, 0.023, DARK, 10)
    spindle(-0.075, 0.127, 0.087, DARK)
    for z in (-0.132, -0.019):
        spindle(z, 0.014, 0.117, CAST, 36)
    # Raised shoes locate the links. The hand wheel is on the port end of the brake.
    for c, s in circle(12):
        for z in (-0.104, -0.046):
            g.rod(
                (0.083 * c, 0.171 + 0.083 * s, z * side),
                (0.107 * c, 0.171 + 0.107 * s, z * side),
                0.014,
                "Chain grease",
                8,
            )
    g.pipe(
        [(-0.128, 0.079, side * 0.203), (-0.133, 0.184, side * 0.204), (-0.129, 0.262, side * 0.204)], 0.009, CAST, 9
    )
    eye(g, (-0.129, 0.256, side * 0.221), (0.052, 0.052), 0.0056, "Engine ochre")
    for c, s in circle(4):
        g.rod((-0.129, 0.256, side * 0.221), (-0.129 + 0.052 * c, 0.256 + 0.052 * s, side * 0.221), 0.0036, CAST, 7)


def bitts(g):
    case(g, (0, -0.004, 0), (0.340, 0.055, 0.159), 0.029, NAVY)
    for x in (-0.093, 0.093):
        g.disc(x, 0.028, 0, 0.059, 0.015, CAST)
        g.disc(x, 0.090, 0, 0.041, 0.111, CAST)
        g.disc(x, 0.145, 0, 0.052, 0.016, STEEL)
        g.oval((x, 0.153, 0), (0.050, 0.009, 0.050), DARK, 20, 6)
    for x in (-0.132, 0.132):
        for z in (-0.051, 0.051):
            g.disc(x, 0.027, z, 0.008, 0.014, STEEL, 6)


def moorings(g, sheer):
    for side in (-1, 1):
        # Local deck rises by about 1:7. All foundations extend into the deck even
        # at the low edge and the outboard drum clears the converging bow rail.
        x = 9.25
        y = sheer(x + 0.115)
        with g.frame((x, y, 1.078 * side), 0):
            windlass(g, side)
            path = [(-0.173, 0.039, -0.075 * side), (-0.142, 0.144, -0.075 * side)]
            for k in range(11):
                a = pi - 0.55 * pi * k / 10
                path.append((0.107 * cos(a), 0.171 + 0.107 * sin(a), -0.075 * side))
            path.extend(
                [
                    (0.294, 0.233, -0.075 * side),
                    (0.415, 0.209, -0.079 * side),
                    (0.559, 0.196, -0.103 * side),
                    (0.677, 0.172, -0.131 * side),
                    (0.732, 0.046, -0.155 * side),
                ]
            )
            stud_chain(g, path, 0.0375)
            # Heavy dog and cheeks of the chain stopper stand on a welded stool.
            case(g, (0.423, 0.100, -0.082 * side), (0.174, 0.115, 0.145), 0.014, NAVY)
            for s in (-1, 1):
                k = s * 0.045 - 0.082 * side
                g.box((0.423, 0.184, k), (0.145, 0.085, 0.021), PAINT)
                g.rod((0.42, 0.19, k - 0.014), (0.42, 0.19, k + 0.014), 0.016, BRASS, 12)
            g.rod((0.430, 0.235, -0.145 * side), (0.430, 0.235, -0.017 * side), 0.012, DARK, 14)
            g.rod((0.42, 0.19, -0.151 * side), (0.348, 0.260, -0.151 * side), 0.008, CAST)
        ax, az = 9.982, 0.922 * side
        ay = sheer(ax + 0.067)
        g.oval((ax, ay, az), (0.158, 0.039, 0.109), CAST, 28, 10)
        g.oval((ax, ay + 0.027, az), (0.114, 0.018, 0.077), DARK, 28, 10)
        eye(g, (ax, ay + 0.033, az), (0.125, 0.080), 0.009, STEEL, "xz")
        with g.frame((9.307, sheer(9.438), 0.375 * side), side * 0.085):
            bitts(g)
        with g.frame((9.012, sheer(9.13), 1.357 * side), side * 0.401):
            bitts(g)
        # Mooring line flaked on a sloped steel tray and looped round both bitts.
        with g.frame((9.239, sheer(9.372), 0.653 * side), 0):
            case(g, (0, -0.009, 0), (0.292, 0.055, 0.292), 0.038, "Deck tread")
            rope = []
            for j in range(193):
                t = j / 192
                r = 0.017 + 0.101 * t
                rope.append((r * cos(tau * 5 * t), 0.026, r * sin(tau * 5 * t)))
            rope.extend([(0.15, 0.030, -0.04 * side), (0.175, 0.055, -0.170 * side)])
            for j in range(54):
                a = -1.6 * tau * j / 53
                rope.append((0.161 + 0.052 * cos(a), 0.066 + 0.025 * j / 53, side * (-0.278 + 0.052 * sin(a))))
            g.pipe(rope, 0.0087, ROPE, 8)
        # Tension net support stanchions and angled gussets meet the tapering hull.
        for x, z in ((9.64, 0.212), (9.98, 0.528), (10.46, 0.684), (10.93, 0.717), (11.36, 0.598), (11.77, 0.397)):
            tx = x - 0.061
            contact = min(z, 0.954 * max(0.224, 0.79 - (x - 10.8) * 0.468))
            y0 = sheer(tx)
            g.rod((tx, y0 - 0.035, side * contact * 0.67), (x, 1.881, side * z), 0.027, PAINT, 12)
            g.rod((tx + 0.132, y0 - 0.017, side * contact * 0.44), (x, 1.881, side * z), 0.014, CAST, 10)
        for i in range(2):
            x = 12.32 + 0.257 * i
            y = sheer(x + 0.025)
            g.disc(x, y, side * 0.111, 0.040, 0.057, PAINT, 16)
            g.disc(x, y + 0.031, side * 0.111, 0.050, 0.011, CAST, 16)
    # Amber landing aiming marks, tie-down receptacles and helideck edge drains.
    for i, (c, s) in enumerate(circle(24)):
        x, z = 10.78 + 0.736 * c, 0.736 * s
        g.disc(x, 1.946, z, 0.022, 0.010, DARK, 14)
        g.rod((x - 0.018, 1.953, z), (x + 0.018, 1.953, z), 0.004, CAST, 7)
    for c, s in circle(48):
        g.rod((10.78 + 1.265 * c, 1.891, 0.858 * s), (10.78 + 1.389 * c, 1.942, 0.96 * s), 0.0038, WIRE, 6)
    for dx in (-0.82, 0.82):
        g.box((10.78 + dx, 1.937, 0), (0.062, 0.012, 0.361), "Safety saffron")


def curtain(g, x0, x1, hue, phase, bow, height=0.390):
    # The return at the tieback is stronger than the hem, so a pair of drawn
    # drapes never look like a rectangular stencil against the luminous wall.
    width = abs(x1 - x0)
    folds = max(2, round(width / 0.045))
    columns = folds * 6 + 1
    rows = (0.0, 0.06, 0.22, 0.43, 0.60, 0.79, 0.952, 1.0)
    data = []
    for t in rows:
        extent = (x1 - x0) * (1.0 - bow * sin(t * pi) ** 1.5)
        for j in range(columns):
            u = j / (columns - 1)
            a = folds * tau * u + phase + 0.27 * sin(t * pi * 1.67)
            x = x0 + u * extent
            y = 0.018 + height * t + 0.005 * sin(a + 0.7) * (1 - t) ** 5
            z = -0.400 + 0.016 * cos(a) + 0.003 * cos(2 * a) + 0.004 * sin(u * pi + t * 4)
            data.append((x, y, z))
    base = g.points(data)
    for row in range(len(rows) - 1):
        for col in range(columns - 1):
            a = base + row * columns + col
            quad = (a, a + 1, a + 1 + columns, a + columns)
            g.face(quad if x1 > x0 else quad[::-1], hue, True)


def veranda_seat(g, x, yaw, fabric):
    with g.frame((x, 0.002, -0.150), yaw):
        for s in (-1, 1):
            a = s * 0.063
            # Bent, continuous side rail and sloped backrest.
            g.pipe(
                [
                    (a, 0, 0.063),
                    (a, 0.097, 0.052),
                    (a, 0.127, 0.044),
                    (a, 0.131, 0.021),
                    (a, 0.131, -0.058),
                    (a, 0.105, -0.071),
                    (a, 0, -0.082),
                ],
                0.0049,
                STEEL,
                7,
            )
            g.rod((a, 0.055, -0.055), (a, 0.18, -0.083), 0.006, "Rail wood", 7)
            g.rod((a, 0.130, 0.036), (a, 0.135, -0.061), 0.008, "Rail wood", 8)
        case(g, (0, 0.083, 0), (0.122, 0.027, 0.121), 0.018, fabric, steps=3)
        with g.frame((0, 0.135, -0.065), 0, -0.19):
            plate(g, (0, 0, 0), (0.123, 0.087, 0.023), 0.016, fabric, 3)
            g.box((0, 0.004, -0.013), (0.122, 0.009, 0.004), "Rail wood")


def _illuminated_panel(g, x, y, z, width, height, shade, ceiling=False):
    """One diffusion surface per light. No hidden emitter inside the wall."""
    a, b = width * 0.5, height * 0.5
    outline = ((-a, -b), (a, -b), (a, b), (-a, b))
    if ceiling:
        first = g.points((x + u, y, z + v) for u, v in outline)
    else:
        first = g.points((x + u, y + v, z) for u, v in outline)
    g.face(range(first, first + 4), shade)


def _room_shell(g, w, depth, mirror, hue, shade, variant):
    """Solid perimeter with light only on the faces that open into the room."""
    back = -depth
    length = depth - 0.346
    middle = -0.346 - 0.5 * length
    g.box((0, 0.185, back - 0.009), (w - 0.004, 0.374, 0.019), "Cabin recess")
    g.box((0, 0.002, middle), (w - 0.011, 0.009, length + 0.001), "Deck tread")
    # Deck-to-deck pitch is .478; the deck and fascia above consume .105.
    # Provide a real ceiling under that soffit even at the stepped corners.
    g.box((0, 0.368, middle), (w - 0.005, 0.012, length + 0.003), "Canvas cream")
    for side in (-1, 1):
        # Stop the dark partition at the underside of the cream ceiling.
        g.box(((w * 0.5 - 0.0145) * side, 0.1795, middle), (0.024, 0.365, length + 0.003), "Cabin recess")
        g.box((w * 0.462 * side, 0.186, -0.335), (0.035, 0.375, 0.088), IVORY)
        x = side * (w * 0.5 - 0.0275)
        # Recessed wall lining and a narrow door jamb. These side reveals
        # stay in the spectrum when the camera looks obliquely into a cabin.
        with g.frame((x, 0, middle), -side * pi / 2):
            g.box((0, 0.182, 0.004), (length - 0.033, 0.341, 0.011), "Walnut")
            _illuminated_panel(g, 0, 0.22, 0.011, length - 0.117, 0.226, shade)
            g.box((0, 0.113, 0.014), (length - 0.05, 0.014, 0.01), "Rail wood")
            for i in (-1, 1):
                g.box((i * (0.5 * length - 0.049), 0.18, 0.015), (0.023, 0.347, 0.015), "Rail wood")
            if length > 0.5:
                g.box((0.103, 0.223, 0.016), (0.011, 0.231, 0.011), "Walnut")
                g.box((-0.146, 0.223, 0.015), (0.009, 0.231, 0.009), BRASS)
    # Ceiling tray: broad downward light, stepped trim and a dimmer wall wash
    # over the door. All lamp faces share the enclosing audio_window cell.
    width, run = w * 0.641, length * 0.547
    g.box((0, 0.356, middle), (width + 0.033, 0.014, run + 0.022), "Walnut")
    _illuminated_panel(g, 0, 0.348, middle, width, run, hue, True)
    for i in (-1, 1):
        g.box((i * (0.5 * width + 0.008), 0.345, middle), (0.015, 0.012, run + 0.024), HONEY)
        g.box((0, 0.345, middle + i * (0.5 * run + 0.005)), (width, 0.009, 0.011), "Damask")
    for j in (-1, 1):
        x = w * 0.34 * j
        g.disc(x, 0.355, -0.484, 0.022, 0.014, BRASS, 12)
        _illuminated_panel(g, x, 0.346, -0.484, 0.023, 0.023, hue, True)
    # The passage and dressing area are separated by a floor-to-ceiling
    # partition projecting towards the camera, giving a genuine door reveal.
    door = -mirror * w * 0.291
    g.box((door, 0.178, back + 0.007), (w * 0.283, 0.34, 0.012), "Walnut")
    _illuminated_panel(g, door, 0.169, back + 0.015, w * 0.245, 0.298, hue)
    for side in (-1, 1):
        g.box((door + side * w * 0.128, 0.173, back + 0.04), (0.015, 0.33, 0.058), "Rail wood")
    g.box((door, 0.335, back + 0.038), (w * 0.282, 0.031, 0.056), "Walnut")
    g.box((door, 0.311, back + 0.03), (w * 0.245, 0.009, 0.026), "Damask")
    g.box((door, 0.017, back + 0.036), (w * 0.262, 0.01, 0.057), BRASS)
    width = (0.126, 0.079, 0.048, 0.168)[variant] * w
    jamb = door - mirror * (w * 0.12 - 0.5 * width)
    g.box((jamb, 0.163, back + 0.051), (width, 0.287, 0.018), "Walnut")
    g.box((jamb, 0.205, back + 0.062), (width * 0.69, 0.164, 0.006), "Damask")
    if variant in (0, 3):
        for i in range(5):
            g.box((jamb, 0.224 + i * 0.012, back + 0.067), (width * 0.77, 0.005, 0.011), "Rail wood")
    g.rod((jamb, 0.138, back + 0.073),
          (jamb + mirror * width * 0.382, 0.138, back + 0.073), 0.0043, BRASS, 8)
    # Padded bulkhead and two separately lit inset panels. A narrow bronze
    # strip is visible between the relief and the indirect light from above.
    x = 0.136 * w * mirror
    g.box((x, 0.18, back + 0.011), (w * 0.548, 0.33, 0.022), "Walnut")
    for s in (-1, 1):
        _illuminated_panel(g, x + s * w * 0.134, 0.204, back + 0.023,
                           w * 0.257, 0.262, shade)
    g.box((x, 0.329, back + 0.046), (w * 0.556, 0.032, 0.041), "Rail wood")
    _illuminated_panel(g, x, 0.334, back + 0.068, w * 0.495, 0.013, hue)
    g.box((x, 0.318, back + 0.068), (w * 0.555, 0.006, 0.011), BRASS)
    # The eye reads this line through the curtains at grazing angles.
    g.box((0, 0.353, -0.447), (w * 0.898, 0.022, 0.038), "Walnut")
    _illuminated_panel(g, 0, 0.341, -0.427, w * 0.817, 0.009, shade)


def _marquetry(g, x, y, z, w, option):
    """Layered seascape or lozenge inlay above the padded bedhead."""
    g.box((x, y, z), (w, 0.102, 0.008), "Walnut")
    g.box((x, y, z + 0.005), (w - 0.011, 0.092, 0.005), BRASS)
    tone = ("Canvas jade", "Damask", "Lagoon upholstery", "Boucle")[option]
    g.box((x, y, z + 0.009), (w - 0.017, 0.086, 0.004), tone)
    u = w * 0.381
    if option == 0:
        # Twin sails above a lacquered horizon.
        for side in (-1, 1):
            pts = ((x, y - 0.013), (x + u * 0.756 * side, y - 0.013),
                   (x + 0.004 * side, y + 0.026 + 0.006 * side))
            first = g.points((a, b, z + 0.012) for a, b in pts)
            order = (0, 1, 2) if side > 0 else (0, 2, 1)
            g.face([first + j for j in order], "Linen" if side > 0 else "Canvas cream")
        g.box((x, y - 0.018, z + 0.012), (w * 0.749, 0.006, 0.002), "Cabin recess")
    elif option == 1:
        # Walnut triptych with coloured textile inlays.
        for j, mat in enumerate(("Boucle", "Cabin recess", "Lagoon upholstery")):
            a = x + (j - 1) * u * 0.692
            g.box((a, y, z + 0.013), (u * 0.549, 0.072, 0.006), mat)
            g.rod((a, y + 0.012, z + 0.015), (a, y + 0.012, z + 0.017), 0.01, "Canvas cream", 12)
    elif option == 2:
        # A round brass mirror on a silk wall panel.
        g.rod((x, y, z + 0.011), (x, y, z + 0.016), 0.042, BRASS, 28)
        g.rod((x, y, z + 0.015), (x, y, z + 0.017), 0.036, STEEL, 28)
    else:
        for j, mat in enumerate(("Canvas cream", "Cabin recess")):
            first = g.points((x + a * w, y + b, z + 0.012 + 0.001 * j) for a, b in
                             ((-0.394, -0.029), (-0.218, 0.004 - j * 0.019), (0.016, 0.028 - j * 0.032),
                              (0.192, 0.011 - j * 0.023), (0.406, -0.029)))
            g.face(range(first + 4, first - 1, -1), mat)
        g.rod((x + w * 0.222, y + 0.019, z + 0.011), (x + w * 0.222, y + 0.019, z + 0.014), 0.009, "Linen", 14)


def bedside(g, x, z, tone, high):
    """Brass standard, pleated shade and a two-drawer nightstand."""
    case(g, (x, 0.062, z), (0.119, 0.112, 0.109), 0.009, "Walnut", steps=2)
    for h in (0.047, 0.088):
        g.box((x, h, z + 0.054), (0.107, 0.032, 0.009), HONEY)
        g.box((x, h + 0.004, z + 0.061), (0.031, 0.005, 0.006), BRASS)
    g.disc(x, 0.123, z, 0.031, 0.009, BRASS, 16)
    base = 0.217 if high else 0.191
    g.disc(x, 0.5 * (0.119 + base), z, 0.005, base - 0.116, BRASS, 10)
    g.disc(x, base + 0.033, z, 0.004, 0.079, BRASS, 10)
    g.disc(x, base + 0.071, z, 0.007, 0.008, "Rail wood", 10)
    profile = []
    for h, r in ((0, 0.047), (0.061, 0.033)):
        profile.append((base + h, [(x + u * (r + 0.0016 * (i % 2)), z + v * (r + 0.0016 * (i % 2)))
                                   for i, (u, v) in enumerate(circle(36))]))
    g.loft(profile, tone, smooth=False, caps=False)
    for offset, radius in ((0, 0.049), (0.062, 0.035)):
        g.disc(x, base + offset, z, radius, 0.0035, "Damask", 24)


def _bed(g, x, z, width, length, throw, phase):
    """Piped mattress, loose duvet folds, turn-down and a wool runner."""
    mid = z + length * 0.5
    case(g, (x, 0.032, mid), (width - 0.026, 0.052, length - 0.023), 0.017, "Walnut", steps=2)
    case(g, (x, 0.075, mid), (width - 0.007, 0.056, length - 0.004), 0.017, "Pique", steps=3)
    g.box((x, 0.093, z + length - 0.002), (width - 0.032, 0.005, 0.005), "Linen")
    # Walk across both hanging sides as well as the top. The panel curves
    # over the foot of the bed without meeting the carpet or nightstand.
    rows = []
    for j in range(16):
        v = j / 13
        section = []
        for i in range(23):
            u = (i - 11) / 9
            a = max(-1, min(1, u))
            h = 0.118 + 0.006 * cos(4 * a + phase) * sin(3 * v)
            h += 0.003 * sin(17 * a + 1.6 * v) + 0.003 * sin(24 * v + 6 * a)
            h -= 0.061 * max(0, abs(u) - 0.886) ** 1.78 * 5.2
            h -= 0.075 * max(0, v - 0.914) ** 1.5 * 4.7
            dx = a * width * 0.5 + (u - a) * 0.03
            dz = 0.078 + min(1, v) * (length - 0.078) + max(0, v - 1) * 0.043
            dz += 0.018 * sin(3.2 * u + phase) * (1 - min(v, 1)) ** 3
            section.append((x + dx, h, z + dz))
        rows.append(section)
    base = g.points(point for row in rows for point in row)
    for j in range(15):
        for k in range(22):
            a = base + j * 23 + k
            g.face((a, a + 23, a + 24, a + 1), throw if j in (9, 10, 11) else "Linen", True)
    g.pipe(rows[0], 0.004, "Pique", 7)
    for i in (-1, 1):
        u = x + 0.222 * width * i
        with g.frame((u, 0.127, z + 0.051), 0.095 * sin(phase + i), -0.206):
            g.oval((0, 0, 0), (width * 0.222, 0.032, 0.048), "Pique", 18, 8)
            # Distinct shams with a shallow central crease.
            g.oval((0, 0.022, -0.002), (width * 0.183, 0.014, 0.038), "Linen", 14, 6)


def _settee(g, x, z, width, fabric, mirror):
    case(g, (x, 0.039, z + 0.091), (width, 0.061, 0.161), 0.016, "Walnut", steps=2)
    plate(g, (x, 0.105, z + 0.017), (width, 0.168, 0.038), 0.025, fabric, 3)
    for side in (-1, 1):
        case(g, (x + side * 0.222 * width, 0.077, z + 0.11), (0.432 * width, 0.041, 0.148),
             0.013, fabric, steps=2)
        case(g, (x + side * (0.5 * width - 0.016), 0.099, z + 0.096), (0.033, 0.106, 0.162),
             0.016, "Rail wood", steps=2)
    with g.frame((x + 0.223 * width * mirror, 0.133, z + 0.082), 0.384 * mirror, -0.191):
        plate(g, (0, 0, 0), (0.088, 0.09, 0.042), 0.021, "Damask", 4)
        g.rod((0, 0, 0.019), (0, 0, 0.023), 0.005, "Walnut", 10)


def _writing_desk(g, x, z, width, screen):
    for side in (-1, 1):
        g.box((x + 0.438 * width * side, 0.067, z), (0.018, 0.127, 0.098), "Walnut")
    case(g, (x, 0.134, z), (width, 0.024, 0.141), 0.014, "Rail wood", steps=2)
    g.box((x, 0.117, z + 0.05), (width * 0.806, 0.021, 0.009), HONEY)
    g.box((x, 0.118, z + 0.057), (0.036, 0.006, 0.005), BRASS)
    # Reading material, pencils, or a propped travel folio.
    if screen:
        plate(g, (x, 0.199, z - 0.023), (0.142, 0.098, 0.015), 0.009, DARK, 3)
        g.box((x, 0.199, z - 0.013), (0.128, 0.079, 0.006), "Lagoon upholstery")
        g.box((x, 0.149, z + 0.016), (0.141, 0.006, 0.094), CAST)
        g.box((x, 0.153, z + 0.006), (0.129, 0.002, 0.051), DARK)
    else:
        for j, mat in enumerate(("Boucle", "Linen", "Walnut")):
            with g.frame((x - 0.027, 0.151 + j * 0.01, z), -0.1 + j * 0.142):
                g.box((0, 0, 0), (0.084, 0.010, 0.062), mat)
        g.disc(x + 0.051, 0.168, z, 0.021, 0.044, IVORY, 14)
        g.disc(x + 0.051, 0.19, z, 0.016, 0.002, "Walnut", 14)


def _suite_layout(g, w, depth, key, fabric, mirror, hue, dark, variant):
    # Use the existing set of audio-window tones for both the indirect linings
    # and fittings, without introducing another window ID for any of them.
    shade = "Gallery dim" if dark else {
        "Cabin amber": "Gallery honey", "Cabin ivory": "Gallery ivory", "Cabin moon": "Gallery slate"
    }[hue]
    _room_shell(g, w, depth, mirror, hue, shade, variant)
    rear = -depth + 0.049
    x = 0.164 * w * mirror
    lamp = "Damask" if dark else ("Cabin amber" if key % 3 == 1 else "Cabin ivory")
    if variant in (0, 1):
        # A padded bedhead with an optional writing corner opposite the bed.
        g.box((x, 0.116, rear - 0.014), (0.432 * w, 0.188, 0.024), "Walnut")
        if variant == 0:
            plate(g, (x, 0.139, rear + 0.002), (0.403 * w, 0.122, 0.022), 0.014, fabric, 3)
            for k in range(4):
                g.box((x + (k - 1.5) * 0.082 * w, 0.167, rear + 0.013), (0.006, 0.063, 0.003), "Damask")
        else:
            for i in range(3):
                plate(g, (x + (i - 1) * 0.135 * w, 0.139, rear + 0.002),
                      (0.129 * w, 0.126, 0.023), 0.013, fabric, 3)
        _bed(g, x, rear + 0.021, 0.373 * w, 0.408, fabric, key * 0.97)
        _marquetry(g, x - 0.03 * mirror, 0.264, rear - 0.0235, 0.203 * w, key % 4)
        bedside(g, -mirror * w * 0.142, rear + (0.232 if variant else 0.147), lamp, variant == 1)
        if variant == 1:
            _writing_desk(g, -mirror * 0.260 * w, -0.572, 0.202 * w, key % 3 == 0)
    else:
        _settee(g, x, rear, 0.405 * w, fabric, mirror)
        _marquetry(g, x, 0.257, rear - 0.0235, 0.227 * w, key % 4)
        bedside(g, -mirror * w * 0.143, rear + 0.122, lamp, variant == 2)
        if depth > 0.9:
            _writing_desk(g, (0.233 if variant == 2 else -0.223) * mirror * w,
                          -0.609, 0.321 * w, variant == 2)
            stool = (-0.049 if variant == 2 else 0.049) * mirror * w
            case(g, (stool, 0.046, -0.679), (0.184 * w, 0.081, 0.105), 0.018, "Boucle", steps=2)
            case(g, (stool, 0.089, -0.679), (0.188 * w, 0.019, 0.108), 0.016, "Pique", steps=2)
    # A luminous upright in the near reveal remains visible past the curtains
    # even when the rear door is beyond the sightline at an acute angle.
    for side in (-1, 1):
        u = side * w * 0.395
        corner = -0.482 if side == mirror else -0.493
        g.box((u, 0.185, corner), (0.022, 0.334, 0.037), "Walnut")
        _illuminated_panel(g, u, 0.219, corner + 0.019, 0.011, 0.238, hue)


def suite(g, w, key, cafe_table, depth=1.06):
    """Cabins open toward +Z. Bow and stern bays stop short of the side bulkheads."""
    rng = Random(key)
    roll = rng.random()
    dark = roll < 0.24
    hue = "Cabin curtain" if dark else "Cabin amber" if roll < 0.59 else "Cabin ivory" if roll < 0.84 else "Cabin moon"
    mirror = rng.choice((-1, 1))
    fabric = rng.choice(("Pique", "Lagoon upholstery", "Boucle", "Canvas cream"))
    # Split tempered lights, teak cap, stainless shoes, privacy divider with a rounded brow.
    g.box((0, 0.013, -0.006), (w - 0.009, 0.026, 0.027), IVORY)
    g.box((0, 0.100, 0), (w - 0.020, 0.166, 0.011), GLASS)
    g.rod((-w / 2 + 0.0003, 0.184, 0), (w / 2 - 0.0003, 0.184, 0), 0.011, STEEL, 9)
    g.rod((-w / 2 + 0.0003, 0.196, 0), (w / 2 - 0.0003, 0.196, 0), 0.010, "Rail wood", 9)
    for s in (-1, 1):
        a = s * w * 0.464
        g.box((a, 0.102, -0.009), (0.014, 0.192, 0.026), STEEL)
        for h in (0.05, 0.157):
            g.box((a, h, 0.005), (0.035, 0.014, 0.008), CAST)
    g.box((-w * 0.492, 0.175, -0.205), (0.011, 0.346, 0.229), "Privacy glass")
    g.rod((-w * 0.492, 0.347, -0.318), (-w * 0.492, 0.347, -0.089), 0.007, IVORY, 7)
    g.box((-w * 0.492, 0.175, -0.091), (0.016, 0.347, 0.017), IVORY)
    # Retain the original dark-room seed, curtain selection and balcony
    # dressing while using two independent layout choices inside each bay.
    layout = rng.uniform(0.65, 0.865)
    bedroom = rng.random() < 0.67 and depth > 0.9
    variant = (0 if bedroom else 2) + int(layout > 0.768)
    _suite_layout(g, w, depth, key, fabric, mirror, hue, dark, variant)
    # Independent left and right gathers. Dark rooms also have a blackout panel.
    coverage = rng.uniform(0.71, 0.89) if dark else rng.uniform(0.132, 0.387)
    ratio = rng.uniform(0.245, 0.755)
    for s, k in ((-1, ratio), (1, 1 - ratio)):
        width = w * coverage * k
        material = rng.choice(("Linen", "Curtain", "Damask"))
        if not dark and key % 4 != 0:
            material = "Silver voile" if hue == "Cabin moon" else "Voile"
        curtain(
            g,
            s * w * 0.443,
            s * (w * 0.443 - width),
            "Blackout" if dark else material,
            rng.random() * tau,
            rng.uniform(0.011, 0.184),
            height=0.329,
        )
    for x in (-0.439, 0, 0.439):
        g.box((x * w, 0.184, -0.331), (0.017, 0.368, 0.028), DARK)
    for s in (-1, 1):
        g.box((s * w * 0.221, 0.186, -0.346), (w * 0.438, 0.327, 0.012), "Ocean glazing")
    for h in (0.017, 0.355):
        g.box((0, h, -0.328), (w * 0.912, 0.024, 0.035), DARK)
    g.box((0, 0.029, -0.299), (w * 0.912, 0.005, 0.029), STEEL)
    g.box((w * 0.035, 0.191, -0.309), (0.009, 0.049, 0.014), BRASS)
    # Balcony seats shift with the room layout. Book, cup or folded towel is left out.
    if rng.random() > 0.133:
        chair_x = mirror * w * rng.uniform(0.19, 0.273)
        veranda_seat(g, chair_x, mirror * rng.uniform(-0.40, 0.22), fabric)
        if rng.random() < 0.35:
            veranda_seat(g, -chair_x, -mirror * rng.uniform(-0.35, 0.19), fabric)
            table_x = 0.0
        else:
            table_x = -mirror * w * 0.114
        cafe_table(g, table_x, 0, -0.167, 0.066, 0.105)
        if rng.random() < 0.305:
            with g.frame((table_x, 0.114, -0.164), rng.uniform(-0.45, 0.45)):
                g.box((0, 0.005, 0), (0.048, 0.008, 0.068), "Pique")
                g.box((0, 0.010, 0), (0.050, 0.002, 0.069), "Boucle")
        elif rng.random() < 0.33:
            g.disc(table_x, 0.129, -0.148, 0.016, 0.032, IVORY, 12)
            g.disc(table_x, 0.146, -0.148, 0.012, 0.002, "Walnut", 12)
        if rng.random() < 0.126:
            a = chair_x
            g.pipe(
                [(a, 0.108, 0.019), (a, 0.189, 0.016), (a, 0.205, 0), (a, 0.188, -0.018), (a, 0.147, -0.022)],
                0.005,
                "Bath towel",
                6,
            )
            for x in (a - 0.061, a + 0.061):
                g.rod((x, 0.107, 0.016), (x, 0.194, 0.016), 0.004, "Bath towel", 6)
            g.box((a, 0.151, 0.017), (0.127, 0.087, 0.009), "Bath towel")
            g.box((a, 0.198, 0), (0.127, 0.014, 0.041), "Bath towel")
            g.box((a, 0.173, -0.016), (0.127, 0.048, 0.009), "Pique")
            g.box((a, 0.124, 0.022), (0.127, 0.010, 0.003), "Lagoon upholstery")


def fall(g, u):
    """Twin suspended sheaves, short lifting pennant, padeye and gravity davit."""
    case(g, (u, -0.209, -0.081), (0.147, 0.071, 0.628), 0.021, "Deck tread")
    case(g, (u, -0.180, -0.348), (0.169, 0.122, 0.147), 0.019, CAST)
    for z in (-0.137, 0.141):
        # Rest the hard chines on the shaped cradle.
        case(g, (u, -0.134, z), (0.119, 0.113, 0.102), 0.016, DARK)
        g.rod((u, -0.155, z - 0.057), (u, -0.116, z + 0.063), 0.022, CAST, 10)
    for x in (u - 0.052, u + 0.052):
        g.pipe(
            [
                (x, -0.192, -0.351),
                (x, 0.157, -0.360),
                (x, 0.432, -0.383),
                (x, 0.498, -0.346),
                (x, 0.517, -0.283),
                (x, 0.513, -0.028),
                (x, 0.478, 0.036),
            ],
            0.023,
            IVORY,
            12,
        )
        g.rod((x, 0.151, -0.363), (x, 0.50, -0.205), 0.014, PAINT, 9)
        g.rod((x, -0.124, -0.344), (x, 0.432, -0.380), 0.012, CAST, 9)
        g.rod((x, 0.075, -0.364), (x, 0.347, -0.336), 0.022, WHITE, 11)
        g.rod((x, 0.344, -0.336), (x, 0.469, -0.274), 0.012, STEEL, 10)
    for y, z, r, m in (
        (-0.093, -0.351, 0.047, CAST),
        (0.192, -0.366, 0.055, DARK),
        (0.471, -0.310, 0.032, CAST),
        (0.460, 0.036, 0.038, DARK),
    ):
        g.rod((u - 0.072, y, z), (u + 0.072, y, z), r, m, 16)
        for side in (-1, 1):
            g.rod((u + side * 0.041, y, z), (u + side * 0.053, y, z), r * 1.18, PAINT, 16)
            g.rod((u + side * 0.072, y, z), (u + side * 0.082, y, z), r * 0.51, STEEL, 8)
    for j in range(5):
        x = u + (j - 2) * 0.014
        g.rod((x - 0.005, 0.192, -0.366), (x + 0.005, 0.192, -0.366), 0.059, WIRE, 16)
    for side in (-1, 1):
        x = u + 0.022 * side
        g.pipe(
            [
                (x, 0.197, -0.416),
                (x, 0.478, -0.346),
                (x, 0.503, -0.327),
                (x, 0.507, -0.284),
                (x, 0.501, 0.045),
                (x, 0.482, 0.073),
                (x, 0.461, 0.078),
                (x, 0.35, 0.078),
                (x, 0.329, 0.061),
                (x, 0.334, 0.034),
                (x, 0.354, 0.018),
                (x, 0.457, -0.004),
            ],
            0.0041,
            WIRE,
            7,
        )
        g.rod((x - 0.005, 0.347, 0.048), (x + 0.005, 0.347, 0.048), 0.024, CAST, 14)
    g.rod((u - 0.039, 0.347, 0.048), (u + 0.039, 0.347, 0.048), 0.009, STEEL, 10)
    g.rod((u, 0.347, 0.048), (u, 0.269, 0.048), 0.012, CAST, 12)
    eye(g, (u, 0.284, 0.048), (0.022, 0.022), 0.0065, STEEL)
    g.box((u, 0.261, 0.048), (0.067, 0.026, 0.096), IVORY)


def tender_details(g, number, glyph_mesh):
    for u in (-0.58, 0.58):
        fall(g, u)
    # Grab line along the rub rail. Every span sags between actual fastenings.
    for s in (-1, 1):
        for j in range(7):
            x = -0.61 + j * 0.175

            def grab(a):
                return s * (0.278 - 0.64 * max(0.0, abs(a) - 0.529) ** 2)

            g.rod((x, 0.060, grab(x) - s * 0.020), (x, 0.060, grab(x) + s * 0.013), 0.010, IVORY, 9)
            line = [
                (
                    x + 0.175 * a / 12,
                    0.059 - 0.076 * sin(pi * a / 12),
                    grab(x + 0.175 * a / 12) + s * (0.013 + 0.014 * sin(pi * a / 12)),
                )
                for a in range(13)
            ]
            g.pipe(line, 0.0051, ROPE, 7)
        g.rod((0.615, 0.060, grab(0.615) - s * 0.020), (0.615, 0.060, grab(0.615) + s * 0.013), 0.010, IVORY, 9)
        for x in (-0.441, -0.169, 0.146, 0.428):
            g.box((x, 0.102, s * 0.269), (0.116, 0.023, 0.016), "Chalk marks")
            g.box((x, 0.101, s * 0.279), (0.032, 0.022, 0.006), "Safety saffron")
        for x in (-0.724, 0.724):
            g.rod((x, 0.129, s * 0.189), (x * 0.808, 0.251, s * 0.154), 0.014, IVORY, 10)
        for x in (-0.640, 0.650):
            g.rod((x, 0.113, s * 0.201), (x, 0.147, s * 0.212), 0.0084, WHITE, 9)
        # Fall gripes pass over the top, under the hull and into a deck cleat.
        for x in (-0.416, 0.416):
            g.pipe(
                [
                    (x, -0.184, s * 0.148),
                    (x, -0.095, s * 0.238),
                    (x, 0.008, s * 0.275),
                    (x, 0.089, s * 0.274),
                    (x, 0.146, s * 0.231),
                    (x, 0.269, s * 0.177),
                    (x, 0.303, s * 0.121),
                    (x, 0.312, s * 0.082),
                    (x, 0.312, 0),
                ],
                0.0062,
                "Engine ochre",
                7,
            )
            g.box((x, 0.031, s * 0.282), (0.026, 0.022, 0.014), CAST)
    # Escape hatch, black rubber compression seal, opening handles, cabin seats.
    case(g, (0, 0.308, 0), (0.356, 0.023, 0.201), 0.038, DARK)
    case(g, (0, 0.323, 0), (0.337, 0.013, 0.182), 0.026, IVORY)
    for x in (-0.120, 0.130):
        g.rod((x, 0.331, -0.047), (x, 0.331, 0.046), 0.006, CAST, 8)
    for u in (-0.300, 0.300):
        g.disc(u, 0.301, 0, 0.048, 0.026, IVORY, 16)
        g.disc(u, 0.320, 0, 0.039, 0.016, DARK, 16)
        g.oval((u, 0.329, 0), (0.037, 0.024, 0.037), PAINT, 14, 6)
    for x in (-0.474, -0.278, -0.065, 0.143, 0.357, 0.528):
        g.box((x, 0.187, -0.062), (0.063, 0.137, 0.112), "Canvas jade")
    # Painted station number on an outboard backing panel.
    plate(g, (0.080, 0.014, 0.272), (0.169, 0.076, 0.013), 0.013, IVORY, 4)
    verts, faces = glyph_mesh(f"{number:02}")
    lx, ly = verts.min(axis=0)
    hx, hy = verts.max(axis=0)
    base = g.points(
        [
            (
                0.080 + (x - (lx + hx) * 0.5) * 0.096 / (hx - lx),
                0.014 + (y - (ly + hy) * 0.5) * 0.051 / (hy - ly),
                0.280,
            )
            for x, y in verts
        ]
    )
    for f in faces:
        g.face([base + i for i in f], NAVY)


def rescue(g, location, yaw, size=0.202):
    """CC0 lifering on a vertical, two-hook rail bracket."""
    with g.frame(location, yaw):
        for dx in (-0.048, 0.048):
            g.box((dx, 0.100, -0.021), (0.015, 0.157, 0.027), STEEL)
            g.pipe([(dx, 0.057, -0.036), (dx, 0.027, -0.022), (dx, 0.025, 0.016), (dx, 0.050, 0.025)], 0.0057, STEEL, 8)
            g.rod((dx, 0.16, -0.062), (dx, 0.16, -0.020), 0.009, CAST, 9)
        set_dressing.place(g, "lifebuoy", (0, 0, 0), height=size)


def promenade_rings(g, sheer, hull_point):
    for side in (-1, 1):
        for x in (-9.247, -4.210, -0.397, 3.424, 6.706):
            y = sheer(x) + 0.012
            px, _, z = hull_point(x, y, side)
            tangent = side * (Vector(hull_point(x + 0.08, y, side)) - Vector(hull_point(x - 0.08, y, side)))
            rescue(g, (px, y + 0.034, z + side * 0.055), atan2(-tangent.z, tangent.x))


def rudder_console(g, number):
    # Window-side conning instruments. Three different chart scales and the
    # two wing repeaters keep the bridge from reading as a continuous light bar.
    g.box((0, 0.078, 0), (0.323, 0.153, 0.731), NAVY)
    case(g, (-0.045, 0.161, 0), (0.398, 0.022, 0.747), 0.036, "Rail wood", steps=3)
    with g.frame((-0.081, 0.235, 0), -pi / 2):
        plate(g, (0, 0, 0), (0.298, 0.134, 0.047), 0.014, DARK)
        g.box((0, 0, 0.024), (0.272, 0.110, 0.006), "Smoked sapphire")
        if number in (0, 2, 3):
            for x in (-0.074, 0.074):
                eye(g, (x, 0.002, 0.029), (0.044, 0.044), 0.0026, "Navigation screen", sides=5)
                g.rod((x, 0, 0.029), (x + 0.024, 0.030, 0.029), 0.0021, "Pilot amber", 6)
        else:
            for i in range(6):
                width = 0.103 + 0.102 * (1 + sin(1.82 * i + number)) * 0.5
                g.box((-0.113 + width * 0.5, 0.041 - i * 0.016, 0.029), (width, 0.006, 0.002), "Navigation screen")
        for s in (-1, 1):
            for i in range(4):
                a = (0.182 + i * 0.018) * s
                g.disc(a, -0.051, 0.011, 0.005, 0.011, BRASS, 8)
                g.box((a, -0.055, 0.050), (0.011, 0.014, 0.018), "Pilot amber" if i == number else "Navigation screen")
            g.disc(0.308 * s, -0.055, 0.009, 0.018, 0.018, CAST, 12)
            g.rod((0.304 * s, -0.052, 0.010), (0.304 * s, -0.003, -0.007), 0.005, STEEL, 8)
            g.oval((0.304 * s, 0.003, -0.009), (0.013, 0.011, 0.011), DARK, 12, 6)
    if number in (0, 2, 3):
        g.box((-0.121, 0.176, 0.206), (0.124, 0.006, 0.129), "Chart table lamp")
        g.box((-0.121, 0.180, 0.206), (0.006, 0.005, 0.129), "Smoked sapphire")
    # Overhead blind and visor control motors.
    g.box((0.201, 0.532, 0), (0.153, 0.041, 0.722), DARK)
    g.rod((0.254, 0.502, -0.355), (0.254, 0.502, 0.355), 0.025, "Damask", 14)


def bridge(g):
    # Angled legs meet the actual wing ends, with thin flanges and a triangular web.
    for side in (-1, 1):
        for x in (7.77, 8.60):
            a = Vector((x - 0.365, 3.628, side * 1.924))
            b = Vector((x, 3.845, side * 3.029))
            g.rod(a, b, 0.038, IVORY, 16)
            g.rod((x - 0.080, 3.789, side * 1.851), b, 0.023, CAST, 10)
            g.rod(a, (x, 3.846, side * 2.239), 0.039, WHITE, 12)
        # Angular fittings and small binocular compass on the bridge wing.
        z = side * 3.007
        g.disc(8.555, 3.958, z, 0.080, 0.075, PAINT, 20)
        g.disc(8.555, 4.067, z, 0.033, 0.186, CAST, 16)
        g.disc(8.555, 4.164, z, 0.081, 0.041, IVORY, 20)
        g.oval((8.555, 4.187, z), (0.072, 0.037, 0.072), "Wheelhouse glass", 20, 8)
        g.ring((8.555, 4.181, z), 0.071, 0.006, BRASS, 24, 7)
        for i in range(8):
            x = 7.614 + 0.169 * i
            g.box((x, 3.856, side * 2.875), (0.116, 0.035, 0.967), WHITE)
        with g.frame((8.313, 4.197, side * 1.374), 0):
            g.box((0, 0, 0), (0.063, 0.405, 0.674), DARK)
            for i in range(3):
                z = (i - 1) * 0.211
                g.box((-0.036, 0.075, z), (0.021, 0.121, 0.181), "Chart table lamp" if i != 1 else "Navigation screen")
                for j in range(5):
                    g.box(
                        (-0.049, -0.006, z + (j - 2) * 0.030),
                        (0.012, 0.008, 0.016),
                        "Pilot amber" if j == 1 else "Navigation screen",
                    )
    # Twin-arm wipers on the raked forward glass. The rubber blade rests above the sill.
    for i in range(8):
        z = (i - 3.5) * 0.376
        g.rod((9.49, 3.967, z - 0.104), (9.608, 4.380, z - 0.111), 0.0067, CAST, 9)
        g.rod((9.49, 3.969, z - 0.087), (9.61, 4.38, z - 0.098), 0.0053, STEEL, 8)
        g.rod((9.559, 4.188, z - 0.131), (9.62, 4.414, z - 0.145), 0.009, DARK, 9)
        g.rod((9.445, 3.964, z - 0.096), (9.509, 3.964, z - 0.096), 0.022, DARK, 14)
        if i in (2, 4, 6):
            with g.frame((9.545, 4.273, z + 0.030), pi / 2):
                eye(g, (0, 0, 0.003), (0.090, 0.090), 0.008, IVORY)
                g.rod((0, 0, 0), (0, 0, 0.028), 0.011, CAST, 12)
                g.rod((0, 0.081, 0), (0, 0, 0), 0.005, STEEL, 8)


def radar(g, w):
    # Keep all rotating fittings in the same actor as the scanner and pedestal.
    for y, r, h, m in ((0.014, 0.104, 0.023, CAST), (0.054, 0.086, 0.021, PAINT), (0.078, 0.075, 0.011, DARK)):
        g.disc(0, y, 0, r, h, m, 28)
    for s in (-1, 1):
        x = s * w * 0.457
        g.rod((x, 0.111, -0.059), (x, 0.112, 0.056), 0.0068, CAST, 9)
        for i in range(4):
            g.box((s * w * (0.186 + 0.041 * i), 0.151, -0.078), (0.005, 0.037, 0.004), CAST)
    for i in range(13):
        x = (i - 6) * w * 0.051
        g.box((x, 0.205, 0), (0.018, 0.006, 0.078), IVORY)
    g.box((0, 0.149, 0.082), (0.216, 0.033, 0.007), "Blue fillet")
    for x in (-0.067, 0, 0.067):
        g.box((x, 0.149, 0.086), (0.037, 0.009, 0.004), "Chalk marks")


def stays(g):
    # Signal yard braces, insulator blocks and stays clear both rotating scanners.
    for side in (-1, 1):
        for i in range(2):
            a = Vector((6.132, 6.739 + (0.112 * i), side * (1.188 - 0.239 * i)))
            b = Vector((7.106 + 0.163 * i, 4.661, side * (1.545 + 0.280 * i)))
            g.rod(a, b, 0.0056, WIRE, 7)
            for p, q, r, mat in ((0.059, 0.111, 0.013, IVORY), (0.858, 0.933, 0.016, STEEL), (0.965, 1, 0.029, CAST)):
                g.rod(a.lerp(b, p), a.lerp(b, q), r, mat, 10)
            g.disc(b.x, 4.653, b.z, 0.052, 0.037, IVORY, 16)
        g.rod((6.11, 7.213, side * 0.098), (6.13, 6.862, side * 1.11), 0.0091, STEEL, 9)
        # Ragged signal lanyard through the blocks, left clear of the bow flag.
        for i in range(3):
            z = side * (0.602 + 0.130 * i)
            g.rod((6.137, 6.721, z), (6.408, 5.023, side * (0.418 + 0.047 * i)), 0.0048, WIRE, 7)
            g.oval((6.147, 6.697, z), (0.023, 0.039, 0.018), PAINT, 12, 6)
        # Armoured cabling and inspection rings around the satellite radome.
        for y in (4.758, 4.995):
            g.ring((5.76, y, side * 1.15), 0.245, 0.012, CAST, 34, 7)
        for u, v in circle(8):
            g.rod(
                (5.76 + 0.25 * u, 4.714, side * 1.15 + 0.25 * v),
                (5.76 + 0.26 * u, 4.985, side * 1.15 + 0.26 * v),
                0.007,
                WHITE,
                7,
            )
        for y, r in ((5.318, 0.323), (5.645, 0.326)):
            g.ring((5.76, y, side * 1.15), r, 0.005, "Chalk marks", 36, 7)
        for j in range(3):
            z = side * (0.632 + j * 0.274)
            x = 7.328
            y = 4.746 + j * 0.047
            g.disc(x, 4.669, z, 0.027, 0.058, CAST, 12)
            g.rod((x, 4.686, z), (x, y + 0.231, z), 0.008, STEEL, 9)
            g.rod((x, y + 0.215, z), (x - 0.048, y + 0.589, z), 0.0049, WHITE, 8)
    # Mast ladder follows the rake and rests on stand-offs along the spine.
    rungs = []
    for i in range(19):
        y = 5.219 + i * 0.126
        x = 6.823 - 0.165 * (y - 5.219) if y < 5.48 else 6.786 - 0.255 * (y - 5.48)
        rungs.append((x, y))
        g.rod((x, y, -0.085), (x, y, 0.085), 0.009, STEEL, 8)
        if i % 3 == 0:
            for s in (-1, 1):
                g.rod((x, y, s * 0.081), (x - 0.143, y, s * 0.081), 0.009, CAST, 8)
    for s in (-1, 1):
        g.pipe([(x, y, s * 0.083) for x, y in rungs], 0.011, IVORY, 8)
    for h in (6.04, 6.467):
        g.box((6.106, h, 0), (0.36, 0.064, 0.612), WHITE)
    for x, h, z in ((6.02, 7.45, 0.86), (6.04, 7.85, -0.64)):
        g.rod((x + 0.045, h - 0.502, 0), (x + 0.055, h - 0.13, z), 0.019, STEEL, 10)
        g.rod((x - 0.058, h - 0.498, 0), (x - 0.058, h - 0.13, z), 0.019, STEEL, 10)
        g.disc(x, h - 0.113, z, 0.128, 0.031, IVORY, 24)
        g.disc(x, h - 0.018, z, 0.114, 0.012, CAST, 24)


def dining_bay(g, k):
    """Separate translucent dining partitions, draws and etched-glass rails."""
    rng = Random(337 + k)
    tone = (
        "Gallery ivory",
        "Gallery honey",
        "Gallery dim",
        "Gallery honey",
        "Gallery slate",
        "Gallery dim",
        "Gallery honey",
        "Gallery dim",
    )[k % 8]
    g.box((0, 0.408, -0.622), (0.746, 0.821, 0.015), "Cabin recess")
    g.box((0, 0.444, -0.602), (0.681, 0.516, 0.019), tone)
    for x in (-0.218, 0.152):
        g.box((x, 0.443, -0.581), (0.022, 0.574, 0.024), "Rail wood")
    for y in (0.174, 0.614):
        g.box((0, y, -0.578), (0.715, 0.017, 0.024), BRASS)
    # A slim picture light over the backglass sits beneath the ceiling baffle.
    g.box((0, 0.734, -0.518), (0.719, 0.117, 0.200), "Walnut")
    g.box((0, 0.672, -0.465), (0.566, 0.013, 0.022), "Gallery honey" if k % 4 else "Gallery dim")
    if k % 4 == 2:
        g.box((0.022, 0.446, -0.572), (0.247, 0.224, 0.020), "Walnut")
        g.box((0.022, 0.448, -0.556), (0.221, 0.202, 0.013), "Lagoon upholstery")
        g.box((0.022, 0.491, -0.545), (0.198, 0.051, 0.009), "Linen")
    # Folded Roman blinds recess just behind the glass at varied reveal heights.
    folds = rng.randrange(2, 9)
    for i in range(folds):
        y = 0.721 - i * 0.039
        g.box((0, y, -0.053), (0.701, 0.042, 0.027), "Damask")
        g.rod((-0.337, y - 0.017, -0.042), (0.337, y - 0.017, -0.042), 0.006, "Linen", 7)
    g.box((-0.239, 0.392, -0.017), (0.013, 0.713, 0.021), BRASS)
    g.box((0, 0.597, -0.018), (0.716, 0.014, 0.022), CAST)
    # Drawn curtain stacks frame table settings at the two ends of the saloon.
    side = rng.choice((-1, 1))
    width = rng.uniform(0.066, 0.269)
    with g.frame((0, 0.038, 0.279), 0):
        curtain(g, side * 0.361, side * (0.361 - width), "Voile" if k % 2 else "Linen", 0.51, 0.15, 0.701)


def embarkation_light(g, u):
    """Weatherproof work light on the balcony fascia, aimed inboard at the tender."""
    for a in (-0.092, 0.092):
        g.rod((u + a, 0.612, 0.130), (u + a, 0.602, 0.416), 0.013, CAST, 10)
        g.rod((u + a, 0.602, 0.410), (u + a, 0.570, 0.410), 0.011, STEEL, 9)
    with g.frame((u, 0.548, 0.410), 0, 0.316):
        case(g, (0, 0.025, 0), (0.324, 0.045, 0.117), 0.018, IVORY)
        g.box((0, 0.004, 0.049), (0.324, 0.032, 0.023), NAVY)
        # Single downward emitter. No luminous backs or hidden sides.
        ids = g.points([(-0.141, 0, -0.033), (0.141, 0, -0.033), (0.141, 0, 0.033), (-0.141, 0, 0.033)])
        g.face(range(ids, ids + 4), "Boat deck lamp")


def fanlight(g, k, cafe_table):
    """Oriel fanlights and cocktail ledges facing out over bow and stern."""
    tone = ("Gallery honey", "Gallery slate", "Gallery ivory", "Gallery dim", "Gallery honey")[k % 5]
    g.box((0, 0.4, -0.324), (0.462, 0.80, 0.028), "Cabin recess")
    g.box((0, 0.381, -0.302), (0.417, 0.612, 0.012), tone)
    for h in (0.108, 0.227, 0.554, 0.678):
        g.box((0, h, -0.287), (0.419, 0.013, 0.017), HONEY)
    for j in range(2 + k % 4):
        g.box((0, 0.730 - 0.038 * j, -0.026), (0.432, 0.035, 0.027), "Damask")
    with g.frame((0, 0.061, 0.328), 0):
        curtain(g, -0.216, -0.142 + 0.035 * (k % 3), "Voile", 0.365 * k, 0.134, 0.629)
    if k % 3:
        cafe_table(g, 0.033, 0, -0.184, 0.104, 0.216, True)
        g.disc(0.087, 0.234, -0.159, 0.019, 0.028, IVORY, 12)
    else:
        case(g, (0, 0.088, -0.156), (0.405, 0.163, 0.205), 0.025, "Lagoon upholstery")
        plate(g, (0, 0.21, -0.236), (0.401, 0.182, 0.047), 0.024, "Pique")


def deck_apron(g):
    # The forward part of the elliptical net projects over the flared shell.
    # Triangulated supports and a low kick strip also break up reflected moonlight.
    for x, z in ((10.576, 0.858), (10.984, 0.853), (11.302, 0.808), (11.557, 0.702), (11.744, 0.548), (11.933, 0.381)):
        for s in (-1, 1):
            p = (x, 1.879, s * z)
            g.rod((x - 0.176, 1.76, s * 0.42 * z), p, 0.014, CAST, 10)
            g.rod((x + 0.114, 1.827, s * 0.29 * z), p, 0.012, CAST, 8)
    path = [(10.78 + 1.248 * c, 0.828 * s) for c, s in circle(80)]
    g.loft([(1.868, path), (1.992, path)], NAVY, caps=False)
    g.pipe([(x, 1.991, z) for x, z in path], 0.009, IVORY, 8, True)
    path = [(10.78 + 1.284 * c, 0.859 * s) for c, s in circle(80)]
    g.loft([(1.797, [(10.78 + (x - 10.78) * 0.88, z * 0.754) for x, z in path]), (1.872, path)], "Blue fillet")
