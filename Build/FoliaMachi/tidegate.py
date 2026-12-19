"""Tidegate's elevated railway and the street beneath it, in Y-up metres."""

from random import Random

from mathutils import Vector

from fabrication import Part, Y, Z
from streetlife import lantern, lightbox


def bowstring(group, track_yaw):
    # A double-rib through arch. The railcar, contact shoe and feeder remain
    # in the pre-existing track coordinates. The ties clear all three.
    p = Part(group, (0, 0, -12), track_yaw)
    span = 6.90

    def point(t, z, rise=0):
        return Vector((span * t, 6.124 + 3.72 * (1 - t * t) + rise, z))

    for z in (-2.12, 2.12):
        for h in (-0.143, 0.202):
            for i in range(32):
                start = point((i - 16) / 16, z, h)
                end = point((i - 15) / 16, z, h)
                p.beam(start, end, 0.134, 0.21, "Tarnish", 0.022)
        for i in range(32):
            a, b = (i - 16) / 16, (i - 15) / 16
            p.beam(
                point(a, z, -0.126 if i % 2 else 0.176),
                point(b, z, 0.176 if i % 2 else -0.126),
                0.063,
                0.076,
                "Gunmetal",
                0.007,
            )
            p.box(point(a, z), (0.076, 0.366, 0.227), "Gunmetal", 0.018)
            if z > 0:
                p.rod(
                    point(a, z + 0.136, 0.124),
                    point(b, z + 0.136, 0.124),
                    0.019,
                    "Silk" if i not in (7, 23, 24) else "Tarnish",
                )
                for h in (0.16, -0.128):
                    p.bolt(point(a, z + 0.117, h), Z, 0.022, "Exterior Gutter")
        for i in (-14, -12, -10, -8, -5, 5, 8, 10, 12, 14):
            x = i * span / 16
            h = point(i / 16, z).y
            p.rod((x, 6.157, z), (x, h, z), 0.029, "Exterior Gutter")
            p.rod((x, 6.151, z), (x, 6.357, z), 0.062, "Gunmetal")
            p.beam((x, 6.178, z), (x, 5.95, z * 0.75), 0.091, 0.13, "Gunmetal")
        for s in (-1, 1):
            x = s * span
            p.box((x, 5.989, z), (0.64, 0.433, 0.529), "Gunmetal", 0.042, bevel=0.023)
            p.box((x, 5.709, z), (0.776, 0.159, 0.678), "Tarnish", 0.029, bevel=0.026)
            p.box((x, 5.401, 1.76 * z / abs(z)), (0.65, 0.485, 1.41), "Soot", 0.049)
            for k in range(4):
                p.bolt((x - 0.232 + 0.151 * k, 5.739, z + 0.343), Z, 0.043, "Exterior Gutter")
    # High wind bracing stays above the contact wire and the roof pantographs.
    for j in range(-4, 5):
        t = j * 0.124
        p.beam(point(t, -2.12), point(t, 2.12), 0.126, 0.123, "Gunmetal")
        if j < 4:
            p.beam(point(t, -2.12), point(t + 0.124, 2.12), 0.067, 0.055, "Tarnish")
        p.box(point(t, 0) - Y * 0.139, (0.296, 0.12, 3.83), "Gunmetal", 0.026)
        for z in (-1.48, 1.48):
            p.box(point(t, z) - Y * 0.212, (0.16, 0.043, 0.392), "Room A", 0.013)
    # Ceramic line insulators, cable spools and service lighting. The fascia
    # at local z=1.891 carries the live meter and has no projecting hardware.
    for s in (-1, 1):
        x = s * 6.411
        p.rod((x, 5.15, 1.93), (x, 8.534, 1.93), 0.068, "Gunmetal")
        p.rod((x - 0.463, 8.476, 1.93), (x + 0.474, 8.476, 1.93), 0.05, "Tarnish")
        for j in range(3):
            n = x + (j - 1) * 0.317
            for k in range(6):
                p.rod((n, 8.297 + k * 0.028, 1.93), (n, 8.314 + k * 0.028, 1.93), 0.066, "Glaze", 14)
        p.box((x, 6.774, 2.16), (0.354, 0.919, 0.273), "Gunmetal", 0.103, bevel=0.039)
        for i in range(3):
            o = (x, 6.497 + i * 0.271, 2.30)
            p.lathe(o, Z, [(0, 0.139), (0.081, 0.138), (0.084, 0.104), (0.035, 0.104)], "Tar", 24)
            p.lathe(
                o,
                Z,
                [(0.037, 0.098), (0.062, 0.096), (0.086, 0.07)],
                "Vermilion" if s < 0 and i == 2 else "Aquamarine" if s > 0 and i == 0 else "Glaze",
                20,
            )
    p.finish("Through arch • riveted ribs and signal relays")

    p = Part(group, (0, 0, -12), track_yaw)
    # The enamel station name and backlit windows on the far face read through
    # the gaps between cars as the train passes.
    p.box((0, 7.369, -2.62), (13.77, 2.80, 0.32), "Soot", 0.045)
    for i in range(29):
        x = -0.446 * 14 + 0.446 * i
        p.box((x, 7.081, -2.448), (0.392, 1.92, 0.063), "Room B" if i % 5 else "Room E")
        for j in range(4):
            p.box((x, 6.48 + j * 0.446, -2.406), (0.413, 0.029, 0.049), "Gunmetal")
    for k in range(5):
        p.box(((k - 2) * 2.52, 8.36, -2.277), (2.336, 0.048, 0.071), "Cold tube")
    p.box((0, 8.704, -2.341), (13.9, 0.218, 0.74), "Gunmetal", 0.042)
    lightbox(p, -1.461, 7.23, -2.28, 3.345, 0.792, "潮  門     17", "Rice paper", "Indigo")
    p.finish("Platform • gapped light wall")


def lantern_arcade(group):
    # Hold the practicals inside the colonnade and clear of the two lines
    # of type. Vary the lengths slightly along the fall of the awning.
    p = Part(group)
    rng = Random(753)
    for side, start, end, count in ((-1, -4.43, 0.21, 5), (1, -3.91, 0.53, 4)):
        x = side * 5.24
        bar = 3.201 if side < 0 else 3.035
        p.rod((x, bar, start - 0.27), (x, bar, end + 0.32), 0.032, "Gunmetal")
        for i in range(count):
            z = start + (end - start) * i / (count - 1)
            p.rod((x, bar, z), (side * 6.12, bar + 0.077, z), 0.034, "Tarnish")
            h = rng.uniform(2.588, 2.749)
            p.rod((x, h + 0.221, z), (x, bar, z), 0.014, "Tar", 8)
            lantern(p, x, h, z, 0.94, "Silk" if side < 0 else "Room D")
            p.rod((x, h - 0.426, z), (x, h - 0.281, z), 0.017, "Dye")
    p.finish("Fried dumpling arcade • lanterns and pennant supports")

    # A night bus stop backs on to the covered loading bay. Aim each panel
    # inwards so it is visible from across the road, including in reflections.
    for i, (x, y, z, yaw, w, h, text, hue) in enumerate(
        (
            (-5.63, 4.91, 6.49, 0.46, 0.73, 2.28, "夜行線", "Silk"),
            (5.427, 4.36, 8.78, -0.54, 0.617, 1.861, "始発", "Aquamarine"),
        )
    ):
        p = Part(group, (x, y, z), yaw)
        for q in (-1, 1):
            t = h * q * 0.369
            p.beam((0, t, 0), (1.23 if x > 0 else -1.23, t, -0.538), 0.065, 0.056, "Gunmetal")
        lightbox(p, 0, 0, 0, w, h, text, hue, "Dye" if i == 1 else "Tar", True)
        p.finish("Electric arcade • " + text)


def build(track_yaw):
    bowstring("16 - Tidegate arch", track_yaw)
    lantern_arcade("17 - Arcade")
