"""Underpass, forecourt and service arcade for the Night Shift railway cut."""

from math import pi, sin
from random import Random

from mathutils import Matrix

from districts import condenser, districts, walkup
import set_dressing
from fabrication import Part, Z, cable, label
from streetlife import crate, finishes, lightbox, paper_line, planter, shop_shade, sidewalk


def late_platform(group):
    """A recessed parcel counter beside the return lane, clear of the central lyric opening."""
    p = Part(group, (-5.278, 0, -29.58), 1.32)
    # The narrow end faces along the street. Keep the roll-up shutter and
    # counter behind a projecting lintel so the wet road reads past them.
    p.box((0, 1.94, -.319), (4.53, 3.912, .657), "Soot")
    p.box((0, .087, .151), (4.586, .181, .492), "Shale")
    p.box((0, 3.041, .167), (4.719, .192, .742), "Gunmetal")
    p.box((0, 3.142, .198), (4.789, .065, .784), "Exterior Gutter")
    for u in (-2.157, .283, 2.176):
        p.box((u, 1.553, .123), (.142, 2.86, .261), "Gunmetal")
        p.box((u, .311, .143), (.195, .329, .294), "Shale")
    p.box((-.932, 1.414, .074), (2.306, 2.476, .123), "Indigo")
    for i in range(18):
        p.box((-.932, .276+i*.129, .147), (2.264, .111, .024), "Shale" if i%4 else "Soot")
    p.box((-.932, 2.627, .136), (2.346, .277, .325), "Gunmetal")
    p.box((1.228, 1.421, .061), (1.731, 2.461, .106), "Glaze")
    p.box((1.228, .572, .127), (1.67, .769, .068), "Canvas")
    p.lens((1.228, 1.564, .128), 1.647, 1.072, "Smoked amber", 0)
    p.lens((1.228, 2.229, .128), 1.647, .162, "Room C", 0)
    for i in range(7):
        p.box((1.228, 1.865+.063*i, .159), (1.66, .029, .029), "Indigo")
    for i in range(3):
        p.box((1.228+(i-1)*.429, 1.688, .179), (.053, 1.399, .076), "Gunmetal")
    p.box((1.228, .979, .217), (1.731, .083, .347), "Exterior Gutter")
    p.box((1.228, 2.928, .293), (1.276, .054, .186), "Gunmetal")
    p.face(p.points((1.228+u, 2.897, .293+v) for u, v in
                    ((-.569, -.066), (.569, -.066), (.569, .066), (-.569, .066))), "Room C")
    p.box((-2.269, 1.476, -.313), (.077, 2.387, .487), "Gunmetal")
    p.box((-2.315, 1.472, -.313), (.029, 1.216, .392), "Glaze")
    p.box((-2.307, .614, -.313), (.043, .082, .387), "Saffron")
    p.finish("Recessed service counter and roll-up shutter")

    p = Part(group)
    # Low curbs guide the service road beyond the last lamp into a bend.
    for sign in (-1, 1):
        for i in range(13):
            z = -24 - i*1.987
            v0 = max(0, i-5)
            v1 = max(0, i-4)
            a = (sign*4.074 - .041*v0*v0, .064, z)
            b = (sign*4.074 - .041*v1*v1, .064, z-1.98)
            p.beam(a, b, .176, .134, "Shale")
            if i%3 == 0:
                p.box((a[0], .147, z-.134), (.084, .039, .197), "Tarnish")
    p.finish("Side road • tapered edge and shoulder reflectors")


def railway():
    # The track, rolling stock and meter share the same axis but only the
    # rolling stock travels. The rail service stays fixed to the abutments.
    group = "12 - Rail services"
    p = Part(group, (0, 0, -12), -0.21655)
    for s in (-1, 1):
        x = s * 4.34
        p.box((x, 2.47, 0.48), (0.74, 4.94, 1.83), "Soot", 0.14, bevel=0.042)
        p.box((x, 4.58, 0.49), (1.04, 0.8, 2.34), "Gunmetal", 0.11)
        for i in range(14):
            y = 0.14 + i * 0.284
            p.box((x, y, 1.397), (0.594, 0.24, 0.049), "Shale" if i % 4 else "Tarnish", 0.019)
            for q in (-1, 1):
                p.bolt((x + q * 0.234, y, 1.43), Z, 0.027, "Exterior Gutter")
        for d in (-0.36, 0.22, 0.73, 1.13):
            u = x - 0.44 * s
            p.pipe(
                [(u, 0, d), (u, 4.11, d), (u - s * 0.72, 4.68, d), (-s * 0.048, 4.68, d)], 0.065, "Gunmetal", 14, 0.17
            )
        p.box((x, 0.58, 1.51), (0.516, 0.78, 0.171), "Saffron", 0.044, bevel=0.023)
        for k in range(4):
            p.box((x, 0.33 + 0.16 * k, 1.6), (0.46, 0.077, 0.012), "Tar", rotate=Matrix.Rotation(0.35, 3, "Z"))
        for j in range(2):
            u = x + 0.47 * s + j * 0.14 * s
            p.rod((u, 0.01, 1.45), (u, 4.71, 1.45), 0.055, "Tarnish")
            for k in range(7):
                p.rod((u, 0.21 + k * 0.64, 1.45), (u, 0.29 + k * 0.64, 1.45), 0.074, "Exterior Gutter")
        lightbox(p, x, 3.94, 1.56, 0.53, 0.64, "07" if s < 0 else "08", "Linen", "Indigo", trim=False)
        p.rod((x, 1.21, 1.47), (x, 2.89, 1.47), 0.022, "Rose" if s < 0 else "Ice")
    for j in range(13):
        x = (j - 6) * 0.606
        p.box((x, 4.81, 0), (0.12, 0.20, 3.29), "Tarnish", 0.012)
        for z in (-1.3, 1.3):
            p.box((x, 4.71, z), (0.161, 0.059, 0.19), "Gunmetal")
            p.rod((x, 4.62, z), (x, 4.71, z), 0.047, "Exterior Gutter", 6)
    for j in range(3):
        cable(p, (-4.29, 4.712 - j * 0.018, 1.39), (4.33, 4.711 - j * 0.039, 1.44), 0.23 + j * 0.071, 0.014, "Tar", 40)
    p.finish("Riveted flanks, expansion joints and suspended mains")

    # Recurring exit lights recede underneath the lyric plane.
    for s in (-1, 1):
        p = Part(group, (s * 4.79, 0, -26), -s * pi * 0.5)
        for i in range(9):
            if s < 0 and i in (5, 6):
                continue
            end = i == (0 if s < 0 else 8)
            x = i*2.42 - 9.68 - (.374*s if end else 0)
            w = 1.599 if end else 2.36
            p.box((x, 2.1, 0), (w, 4.2, 0.41), "Soot", 0.06, bevel=0.016)
            p.box((x, 1.37, 0.24), (w-.08, 2.07, 0.134), "Indigo", 0.023)
            for j in range(11):
                p.box((x, 1.18 + j * 0.102, 0.33), (w-.14, 0.048, 0.035), "Gunmetal")
            p.lens((x, 0.41, 0.325), w*.771, 0.064, "Aquamarine" if s > 0 else "Silk")
            p.rod((x - w*.48, 0, 0.47), (x - w*.48, 4.17, 0.47), 0.077, "Tarnish")
            if i % 3 == 1:
                lightbox(p, x, 2.77, 0.38, 2.18, 0.64, "出口  /  EXIT", "Room A", "Indigo", trim=False)
        p.finish("Egress and ventilator banks")

    late_platform(group)
    for i in range(2):
        walkup(group, ((-1 if i else 1) * 13.79, 0, -18.3), 0, 7, 334 + i, 6.21)


def kitchens():
    group = "13 - After hours"
    p = Part(group, (-6.54, 0, 1.08), 1.06)
    # Split cotton noren. Rippling edges are geometry to keep the reverse
    # side, the hanging rod and their shadows in the reflections.
    p.rod((-2.15, 2.23, 0.70), (2.15, 2.23, 0.70), 0.021, "Tarnish")
    for j, c in enumerate("深夜食堂"):
        x = -1.53 + j * 0.94
        prev = None
        for k in range(21):
            u = (k / 20 - 0.5) * 0.85
            z = 0.748 + 0.035 * sin(13 * u + j) + 0.009 * sin(41 * u + j)
            ids = p.points(
                ((x + u, 2.23, z), (x + u, 1.93, z + 0.07), (x + u, 1.749 - 0.034 * sin(u * 6 + j), z + 0.059))
            )
            if prev:
                p.face((prev[0], prev[1], ids[1], ids[0]), "Dye", True)
                p.face((prev[1], prev[2], ids[2], ids[1]), "Dye", True)
            prev = ids
        label(p, c, (x, 2, 0.874), 0.291, 0.348, "Linen")
    p.finish("Hand dyed noodle counter curtain")
    p = Part(group, (-5.62, 0.141, 6.74), 0.59)
    shop_shade(p, (0, 2.44, 0.02), 1.57, 0.72, "Dye", "Dye", 9)
    for i in range(3):
        crate(p, -0.63, 0.006 + 0.227 * i, 0.54, "Pear" if i == 1 else "Saffron", 20 + i)
    p.finish("Cold drinks • hood and empty cases")
    paper_line(group, (-5.16, 3.26, 3.11), (-5.05, 3.22, 7.26), 0.276, 6, 63, 0.74)
    p = Part(group)
    for x, y, z in ((-5.16, 3.26, 3.11), (-5.05, 3.22, 7.26)):
        p.rod((-6.47, y, z), (x, y, z), 0.022, "Gunmetal", 12)
        p.rod((-6.47, y + 0.313, z), (x - 0.21, y, z), 0.012, "Tarnish", 10)
        p.bolt((x - 0.006, y, z), (1, 0, 0), 0.024, "Tarnish")
    p.finish("Rain hood lamp brackets")
    p = Part(group)
    for i in range(4):
        x = -5.46 - 0.27 * i
        planter(p, (x, 0.141, 7.89), 0.19 + 0.026 * i, 71 + i)
    for s in (-1, 1):
        for j in range(6):
            z = -6.7 + 2.68 * j
            p.box((s * 6.16, 5.72, z), (0.42, 0.27, 0.40), "Tarnish", 0.046)
            p.rod((s * 6.16, 5.71, z), (s * 5.91, 6.13, z), 0.024, "Gunmetal")
    p.finish("Condensate traps and herbs")
    for side in (-1, 1):
        p = Part(group, (6.32 * side, 0, 3.01), -side * pi / 2)
        for j in range(4):
            condenser(p, (j - 1) * 2.21, 6.23, 0.028, 0.84)
        for k in range(7):
            cable(
                p, (-7.83, 7.76 - k * 0.094, 0.55), (6.84, 7.02 - k * 0.129, 1.15), 0.83 + 0.049 * k, 0.021, "Tar", 35
            )
        p.finish("Retrofitted cooling • exposed electric trunk")
    sidewalk(group, -4.99, 0.15, 3.02, pi / 2, 61)
    sidewalk(group, 5.16, 0.15, 1.26, -pi / 2, 11)
    sidewalk(group, -4.01, 0.008, 5.46, pi / 2, 112, False)
    sidewalk(group, 3.56, 0.008, 8.10, -pi / 2, 51, False)


def lane():
    group = "14 - Dispatch lane"
    set_dressing.place(group, "utility_box_02", (-5.25, 0.136, 9.73), pi / 2)
    # Keep the shoulder clear of the gratings and the live delivery lane.
    set_dressing.place(group, "concrete_road_barrier_02", (-3.735, -0.001, 15.894), pi / 2 - 0.043, 0.908)
    set_dressing.place(group, "cardboard_box_01", (-5.38, 0.136, 10.506), -0.127)
    set_dressing.place(group, "cardboard_box_01", (-5.30, 0.136, 11.034), 0.058, 0.294)
    rng = Random(581)
    p = Part(group, (5.27, 0, 6.30), -0.042)
    # Louvre channels, stamped ID plates and reflective gate markers.
    for side in (-1, 1):
        x = 0.443 * side
        for j in range(11):
            y = 1.192 + j * 0.056
            p.box((x, y, 2.13), (0.647, 0.021, 0.021), "Shale", 0.003)
        p.box((x, 1.08, 2.139), (0.454, 0.184, 0.045), "Gunmetal", 0.015, bevel=0.007)
        p.box((x, 1.08, 2.169), (0.43, 0.159, 0.018), "Linen", 0.012)
        label(p, "FROST" if side < 0 else "06-18", (x, 1.08, 2.179), 0.34, 0.072, "Indigo")
        for j in range(6):
            p.lens((x + (j - 2.5) * 0.09, 0.711, 2.172), 0.075, 0.042, "Silk" if j % 2 else "Linen", 0)
    p.finish("Freight • registration plates and seals")
    p = Part(group)
    for j in range(2):
        x = -3.66 if j == 0 else 3.62
        for i in range(5):
            z = 9.41 + i * 0.66
            p.box((x, 0.014, z), (0.095, 0.022, 0.199), "Gunmetal", 0.032)
            p.lens((x, 0.025, z + 0.088), 0.068, 0.018, "Amber", 0.004)
    # Forked joints in the road surface, with narrow broken edges.
    for _ in range(24):
        x, z = rng.uniform(-3.85, 3.8), rng.uniform(-3, 13)
        for j in range(rng.randint(6, 26)):
            x1, z1 = x + rng.uniform(-0.13, 0.09), z + rng.uniform(0.05, 0.26)
            r = rng.uniform(0.003, 0.016)
            p.face(
                p.points(((x - r, 0.001, z), (x1 - r, 0.001, z1), (x1 + r, 0.001, z1), (x + r, 0.001, z))), "Crack seal"
            )
            x, z = x1, z1
    p.finish("Fissures and glass road studs")
    for side in (-1, 1):
        p = Part(group, (5.61 * side, 0, -4.8), -0.45 * side)
        lightbox(
            p,
            0,
            4.31,
            0.23,
            0.69,
            2.11,
            "修理部" if side > 0 else "居酒屋",
            "Aquamarine" if side > 0 else "Apricot",
            "Indigo",
            True,
        )
        for y in (3.51, 4.99):
            p.beam((0, y, 0.13), (side * 0.82, y, -0.42), 0.075, 0.066, "Gunmetal")
        p.finish("Arcade • sign brackets")


def build(paint):
    finishes(paint)
    districts("cyberpunk", "15 - High rises")
    railway()
    kitchens()
    lane()
