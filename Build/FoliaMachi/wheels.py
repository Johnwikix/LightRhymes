"""Loaded road tyres and brake assemblies for the Machi vehicle sets."""

from math import cos, sin, tau

from mathutils import Vector

from fabrication import X, Y, Z, chamfer, circle, lettering


def embossed_sidewall(p, vertex, axis, radius, tread, finish, circumference):
    """Follow the loaded tyre profile with the raised lettering and mould seams."""
    wall = finish["sidewall"]
    stamp = finish["raised"]
    # Values follow the outer cross-section of the casing from the bead to the tread.
    outer = ((0.688, 0.914), (0.749, 0.98), (0.793, 0.993), (0.84, 1.0),
             (0.858, 1.0), (0.925, 0.966), (0.98, 0.91))

    def surface(r, angle, depth):
        for (a, ua), (b, ub) in zip(outer, outer[1:]):
            if r <= b:
                u = ua + (ub - ua) * (r - a) / (b - a)
                return vertex(u, r, cos(angle), sin(angle)) + axis * depth
        raise ValueError("Marking outside the tyre shoulder")

    def band(r, width, rise, material):
        contour = ((r + width, -0.0004), (r + width * 0.61, rise),
                   (r - width * 0.61, rise), (r - width, -0.0004))
        p.loft([[surface(v, axis.x * tau * i / circumference, h) for i in range(circumference)]
                for v, h in contour], material, True, cap=False)

    band(0.738, 0.007, 0.0018, stamp)
    band(0.757, 0.003, 0.0009, wall)
    band(0.918, 0.005, 0.0012, stamp)
    band(0.934, 0.006, 0.001, wall)
    band(0.967, 0.003, 0.0008, wall)

    def raised(outline, triangles, mat, rise):
        # Each glyph has a separate side return. Interior counters stay open.
        front = p.points(surface(r, a, rise) for a, r in outline)
        back = p.points(surface(r, a, -0.0004) for a, r in outline)
        edges = set()
        for i, j, k in triangles:
            p.face((front[i], front[j], front[k]), mat)
            for a, b in ((i, j), (j, k), (k, i)):
                if (b, a) in edges:
                    edges.remove((b, a))
                else:
                    edges.add((a, b))
        for a, b in sorted(edges):
            p.face((front[b], front[a], back[a], back[b]), wall)

    for angle, text, width, height in (
        (0.081, "TOURING", 0.865, 0.102),
        (1.584, "RADIAL", 0.456, 0.063),
        (3.197, "185/50 R15 82V", 1.073, 0.083),
        (4.703, "TUBELESS", 0.531, 0.061),
    ):
        vertices, triangles = lettering(text, False)
        layout = [(axis.x * (angle - u * width), 0.839 + v * height) for u, v in vertices]
        raised(layout, triangles, stamp, 0.00165)

    # Slightly swept ribs in the four clear sectors and six wear-bar pointers.
    quads = ((0, 1, 2), (0, 2, 3))
    for start, end in ((0.59, 1.26), (1.90, 2.56), (3.84, 4.34), (5.09, 5.81)):
        n = round((end - start) / 0.037)
        for i in range(n):
            angle = start + i * (end - start) / n
            length = 0.094 if i % 4 == 0 else 0.067
            outline = [(axis.x * (angle - x), y) for x, y in
                       ((0, 0.79), (0.013, 0.79), (0.04, 0.79 + length), (0.029, 0.79 + length))]
            raised(outline, quads, wall if i % 4 else stamp, 0.00105)
    for i in range(6):
        a = tau * (i + 0.63) / 6
        raised([(axis.x * (a + 0.021), 0.888), (axis.x * (a - 0.021), 0.888),
                (axis.x * a, 0.909)], ((0, 1, 2),), stamp, 0.0012)


def tyre(p, center, axis, radius, tread, lip, finish, rolling):
    """Deflect the carcass and all its grooves together at the contact patch."""
    rubber = finish["rubber"]
    inner = finish["liner"]
    # Distances are relative to the axle height. The free radius is 2.8%
    # larger, leaving a broad, level footprint at the wheel's own road datum.
    sections = [
        (-0.79, lip),
        (-0.91, lip),
        (-0.97, 0.76),
        (-1, 0.84),
        (-0.966, 0.925),
        (-0.91, 0.98),
        (-0.828, 1.006),
        (-0.752, 1.021),
    ]
    for lane in (-0.485, 0, 0.485):
        sections.extend(
            (
                (lane - 0.062, 1.026),
                (lane - 0.049, 1.026),
                (lane - 0.036, 1.005),
                (lane + 0.036, 1.005),
                (lane + 0.049, 1.026),
                (lane + 0.062, 1.026),
            )
        )
    sections.extend(
        [
            (0.752, 1.021),
            (0.828, 1.006),
            (0.91, 0.98),
            (0.966, 0.925),
            (1, 0.858),
            (1, 0.840),
            (0.993, 0.793),
            (0.98, 0.749),
            (0.914, lip),
            (0.79, lip),
        ]
    )
    radial = 144 if rolling or "sidewall" in finish else 72

    def vertex(u, r, a, b):
        # Only stationary cars have a baked contact patch. A rotating flat spot
        # would travel up the wheel and the enlarged free radius would sink.
        if rolling:
            r *= 1 / 1.0275  # Include the raised shoulder sipes.
            return center + axis * (u * tread) + Y * (radius * a * r) + Z * (radius * b * r)
        load = max(0, -a * 1.026 - 1.0005)
        return center + axis * (u * tread * (1 + 1.38 * load)) + Y * (radius * (a * r + load)) + Z * (radius * b * r)

    # Reverse traversal for the offside wheel, leaving the winding outward.
    rim = circle(radial)
    if axis.x < 0:
        rim = rim[::-1]
    coatings = [finish["sidewall"] if u >= 0.91 and "sidewall" in finish else rubber for u, _ in sections]
    p.loft([[vertex(u, r, a, b) for a, b in rim] for u, r in sections], coatings, True, loop=True)

    # Narrow lateral sipes. The contrasting inset follows both rounded shoulders.
    for s in (-1, 1):
        for j in range(48):
            angle = (j + 0.31 * s) * tau / 48
            rings = []
            for u, r in ((0.54, 1.026), (0.75, 1.021), (0.83, 1.006), (0.91, 0.98), (0.943, 0.953)):
                turn = angle + s * (u - 0.54) * 0.087
                pts = [vertex(s * u, r + 0.0015, cos(turn + d), sin(turn + d)) for d in (-0.007, 0.007)]
                rings.append(p.points(pts))
            for a, b in zip(rings, rings[1:]):
                face = (a[0], a[1], b[1], b[0])
                p.face(face if s * axis.x > 0 else reversed(face), inner)
    if "sidewall" in finish:
        embossed_sidewall(p, vertex, axis, radius, tread, finish, radial)
        return
    # The concentric mould bead sits just above the rim flange.
    for r in (0.746, 0.928):
        p.lathe(
            center,
            axis,
            [
                (0.943 * tread, (r - 0.008) * radius),
                (0.982 * tread, (r - 0.005) * radius),
                (0.986 * tread, (r + 0.003) * radius),
                (0.941 * tread, (r + 0.009) * radius),
            ],
            rubber,
            radial,
            loop=True,
        )
    for j in range(5):
        # Raised, intermittent manufacturer ribs and tyre size markings.
        for i in range(7):
            angle = tau * (j / 5 + i / 172)
            u = Y * cos(angle) + Z * sin(angle)
            left = center + axis * tread * 0.998 + u * (0.821 * radius)
            p.beam(
                left,
                left + u * radius * (0.047 + 0.008 * (i % 3)),
                radius * 0.009,
                radius * 0.014,
                rubber,
                radius * 0.002,
            )


def scooter_rim(p, center, axis, rim, half_width, finish):
    """A narrow through-rim. The open spokes expose the rotor from both sides."""
    polished, cast, black = finish["alloy"], finish["steel"], finish["liner"]
    profile = [
        (-0.995, 0.961),
        (-0.952, 1.049),
        (-0.836, 1.076),
        (-0.773, 1.01),
        (0.773, 1.01),
        (0.836, 1.076),
        (0.952, 1.049),
        (0.995, 0.961),
        (0.84, 0.935),
        (0.721, 0.872),
        (-0.721, 0.872),
        (-0.84, 0.935),
    ]
    p.lathe(center, axis, [(u * half_width, r * rim) for u, r in profile], polished, 64, loop=True)
    p.lathe(center, axis, [(-0.039, 0.027), (-0.024, 0.032), (0.022, 0.032), (0.040, 0.024)], cast, 32)
    for j in range(7):
        a = tau * j / 7
        radial = Y * cos(a) + Z * sin(a)
        tangent = axis.cross(radial)
        rows = []
        for reach, skew, w, d in (
            (0.234, 0.00, 0.215, 0.36),
            (0.54, 0.061, 0.132, 0.276),
            (0.814, 0.079, 0.151, 0.34),
            (0.91, 0.091, 0.233, 0.417),
        ):
            point = center + (radial * reach + tangent * skew) * rim
            rows.append([point + (tangent * u + axis * v) * rim for u, v in chamfer(w, d, 0.023)])
        p.loft(rows, polished)
    rotor = center + axis * half_width * 0.632
    p.lathe(rotor, axis, [(-0.004, 0.074), (0.003, 0.074), (0.003, 0.030), (-0.004, 0.030)], cast, 64, loop=True)
    for j in range(18):
        a = tau * j / 18
        v = Y * cos(a) + Z * sin(a)
        p.lathe(rotor + v * 0.061, axis, [(0.0031, 0.004), (0.0036, 0.0042)], black, 8)
        if j % 3 == 0:
            p.bolt(rotor + v * 0.042 + axis * 0.003, axis, 0.005, polished)
    caliper = rotor - Z * 0.060 + Y * 0.027
    p.box(caliper, (0.018, 0.059, 0.029), finish["brake"], 0.008, bevel=0.003)
    for s in (-1, 1):
        p.bolt(caliper + Y * s * 0.016 + axis * 0.009, axis, 0.006, polished)
        p.lathe(center, axis * s, [(0.036, 0.027), (0.047, 0.026), (0.051, 0.021)], polished, 24)
        p.bolt(center + axis * s * 0.053, axis * s, 0.014, cast)


def wheel(p, center, side, radius, width, style, finish, *, fixed=None):
    """Centre and width specify the tyre. Positive/negative X is the outer face."""
    center = Vector(center)
    axis = side * X
    alloy = style == "alloy"
    tread = width * 0.5
    ratio = 0.688 if alloy else 0.632
    rim = radius * ratio
    tyre(p, center, axis, radius, tread, ratio, finish, fixed is not None)
    if style == "scooter":
        scooter_rim(p, center, axis, rim, tread, finish)
        return
    steel = finish["steel"]
    silver = finish["alloy"]
    black = finish["liner"]
    paint = finish["trim"]
    face = tread - 0.011
    tube = [
        (-0.935 * tread, 0.95),
        (-0.91 * tread, 1.04),
        (-0.81 * tread, 1.055),
        (-0.78 * tread, 1.0),
        (face - 0.013, 1.0),
        (face - 0.008, 1.046),
        (face, 1.049),
        (face + 0.004, 1.016),
        (face + 0.003, 0.974),
        (face - 0.007, 0.962),
        (face - 0.026, 0.91),
        (-0.82 * tread, 0.91),
    ]
    p.lathe(center, axis, [(s, r * rim) for s, r in tube], silver if alloy else steel, 64, loop=True)
    # The swept brake disc and its mounting bell are separate from the spokes.
    rotor = center + axis * (face - 0.075)
    p.lathe(
        rotor,
        axis,
        [
            (-0.016, rim * 0.77),
            (-0.013, rim * 0.793),
            (0.006, rim * 0.793),
            (0.008, rim * 0.78),
            (0.008, rim * 0.47),
            (0.022, rim * 0.423),
        ],
        steel,
        48,
    )
    for r in (0.491, 0.72, 0.768):
        p.lathe(
            rotor,
            axis,
            [(0.007, rim * (r - 0.007)), (0.009, rim * (r - 0.004)), (0.009, rim * r), (0.007, rim * (r + 0.005))],
            paint,
            48,
            loop=True,
        )
    caliper = rotor + Z * rim * 0.689
    bracket = p if fixed is None else fixed
    bracket.box(caliper, (0.055, rim * 0.608, rim * 0.305), finish["brake"], 0.014, bevel=0.006)
    for s in (-1, 1):
        bracket.bolt(caliper + axis * 0.026 + Y * rim * 0.194 * s, axis, 0.008, steel)
    hub = center + axis * face
    if alloy:
        for i in range(5):
            theta = tau * (i / 5 + 0.036)
            spoke = Y * cos(theta) + Z * sin(theta)
            lateral = axis.cross(spoke)
            for s in (-1, 1):
                rings = []
                # Forged Y-spoke, hollow at the root and swept back into the lip.
                for d, offset, depth, w, h in (
                    (0.244, 0.035, -0.019, 0.195, 0.165),
                    (0.394, 0.058, -0.011, 0.159, 0.179),
                    (0.567, 0.107, -0.016, 0.147, 0.177),
                    (0.886, 0.199, -0.021, 0.125, 0.151),
                    (0.957, 0.218, -0.019, 0.217, 0.14),
                ):
                    point = hub + axis * depth + rim * (spoke * d + lateral * (s * offset + (d - 0.24) * 0.055))
                    rings.append([point + rim * (lateral * x + axis * y) for x, y in chamfer(w, h, 0.025)])
                p.loft(rings, silver)
    else:
        # Deep steel dish with inset vent wells and a separate bright trim ring.
        dish = [
            (-0.04, 0.923),
            (-0.031, 0.864),
            (-0.036, 0.715),
            (-0.024, 0.622),
            (-0.013, 0.56),
            (-0.012, 0.473),
            (-0.028, 0.39),
        ]
        p.lathe(hub, axis, [(s, r * rim) for s, r in dish], silver if style == "steel" else steel, 48)
        for a, b in circle(10):
            radial = Y * a + Z * b
            hole = hub + radial * rim * 0.728
            p.lathe(hole, axis, [(-0.039, 0.102 * rim), (-0.027, 0.105 * rim), (-0.023, 0.081 * rim)], black, 12)
    p.lathe(
        hub,
        axis,
        [
            (-0.079, rim * 0.32),
            (-0.022, rim * 0.316),
            (-0.008, rim * 0.355),
            (0.003, rim * 0.32),
            (0.003, rim * 0.176),
            (0.009, rim * 0.15),
        ],
        silver,
        40,
    )
    p.rod(hub + axis * 0.009, hub + axis * 0.011, rim * 0.132, paint, 24)
    for a, b in circle(5):
        lug = hub + rim * 0.24 * (Y * a + Z * b)
        p.rod(lug, lug + axis * 0.005, 0.014, black, 12)
        p.bolt(lug + axis * 0.004, axis, 0.009, steel)
    valve = hub + rim * (Y * 0.72 + Z * 0.557)
    p.rod(valve - axis * 0.034, valve + axis * 0.009, 0.005, black, 10)
