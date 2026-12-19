"""Close-up street furniture for the corner and the motor lodge."""

from math import pi
import retail

from fabrication import Part, Y, Z, cable, label


def junction(group):
    # Letter the red prism in its own local frame. TownAdjustments positions
    # the post next to the outside end of the pedestrian crossing.
    p = Part(group, (-0.72, 0, 5.74), pi / 3)
    label(p, "止まれ", (0, 2.411, 0.083), 0.322, 0.096, "Linen")
    label(p, "STOP", (0, 2.322, 0.083), 0.173, 0.054, "Linen")
    for y in (0.202, 1.15, 2.18, 2.419):
        p.lathe((0, y, 0), Y, [(0, 0.036), (0.026, 0.036), (0.033, 0.032)], "Exterior Gutter", 18)
    p.box((0, 1.544, 0.046), (0.115, 0.53, 0.028), "Indigo", 0.015, bevel=0.005)
    for j, c in enumerate("中央通"):
        label(p, c, (0, 1.703 - j * 0.136, 0.063), 0.084, 0.096, "Linen")
    p.finish("Crossing • bilingual stop sign and street plaque")
    p = Part(group, (-5.30, 0.12, 1.96), 0.71)
    for h in (0.31, 0.58, 2.733, 3.497, 4.05, 4.71, 5.14):
        p.lathe((0, h, 0), Y, [(0, 0.167), (0.039, 0.167)], "Gunmetal", 26)
        p.box((0, h + 0.017, 0.168), (0.096, 0.063, 0.034), "Exterior Gutter", 0.008)
    for j in range(3):
        x = -0.19 + 0.198 * j
        p.pipe(
            [(x, 0.043, 0.151), (x, 3.28, 0.151), (x + 0.397, 3.67, 0.203), (x + 0.411, 4.126, 0.212)],
            0.024,
            "Gunmetal",
            10,
            0.147,
        )
        p.box((x + 0.417, 4.104, 0.245), (0.166, 0.384, 0.194), "Soot", 0.021, bevel=0.012)
    p.box((0, 1.792, 0.209), (0.374, 0.482, 0.18), "Tarnish", 0.026, bevel=0.019)
    for j in range(5):
        p.box((0, 1.619 + 0.034 * j, 0.307), (0.254, 0.016, 0.032), "Gunmetal")
    p.lathe((0, 1.886, 0.304), Z, [(0, 0.094), (0.02, 0.092), (0.03, 0.074)], "Linen")
    p.rod((0, 1.874, 0.335), (0.036, 1.925, 0.335), 0.006, "Gunmetal", 6)
    p.finish("Crossing • distribution box and meter")
    p = Part(group)
    for j in range(4):
        cable(p, (-5.30, 5.712 + j * 0.113, 1.96), (-9.37, 5.36 + j * 0.096, 7.9), 0.632 + 0.066 * j, 0.013, "Tar", 24)
    p.finish("Crossing • braided service lines")


def combini(group):
    junction(group)
    retail.cooler(Part(group, (1.047, 0.12, 0), pi / 2))
    p = Part(group, (0.838, 0.122, -3.801), pi / 2)
    for s in (-1, 1):
        x = 0.521 * s
        for j in range(3):
            for k in range(6):
                u = x + (k - 2.5) * 0.136
                y = 0.807 + j * 0.276
                p.box((u, y, 0.379), (0.092, 0.025, 0.017), "Exterior Gutter", 0.008)
                p.lens((u, y, 0.39), 0.054, 0.009, "Aquamarine" if k < 3 else "Silk", 0.002)
        p.box((x, 0.275, 0.375), (0.666, 0.164, 0.031), "Oiled", 0.042, bevel=0.006)
        p.box((x, 0.296, 0.394), (0.609, 0.094, 0.019), "Gunmetal", 0.022)
        p.box((x + 0.30, 0.582, 0.375), (0.194, 0.281, 0.058), "Tar", 0.013, bevel=0.008)
        p.lathe((x + 0.301, 0.635, 0.409), Z, [(0, 0.056), (0.015, 0.05)], "Exterior Gutter", 16)
        p.box((x + 0.299, 0.561, 0.411), (0.081, 0.023, 0.012), "Silk")
    p.finish("Grocery • coin returns and selection keys")

    # Freshly pasted price cards and the newspaper vending box are kept
    # out of the moving door pocket and the umbrella stand.
    p = Part(group, (-4.673, 0.126, 0.643), 0.076)
    for i, (text, box, ink) in enumerate((("挽きたて", "Dye", "Linen"), ("朝ごはん", "Pulp", "Sugi"))):
        x = i * 0.369
        p.box((x, 1.62, 0.018), (0.349, 0.792, 0.022), box, 0.012, bevel=0.003)
        for j, char in enumerate(text):
            label(p, char, (x, 1.883 - j * 0.161, 0.034), 0.134, 0.146, ink)
        label(p, "120" if i else "80", (x, 1.341, 0.034), 0.211, 0.102, ink)
    p.finish("Grocery • coffee and breakfast cards")
    p = Part(group, (1.411, 0.127, -2.137), pi / 2)
    p.box((0, 0.48, 0), (0.422, 0.963, 0.36), "Aka", 0.031, bevel=0.018)
    p.box((0, 0.777, 0.183), (0.388, 0.279, 0.031), "Glaze", 0.009)
    for j in range(6):
        p.box((0, 0.671 + 0.039 * j, 0.203), (0.326, 0.034, 0.018), "Pulp", 0.005)
    p.box((0, 0.31, 0.189), (0.349, 0.407, 0.023), "Dye", 0.005)
    label(p, "日報", (0, 0.504, 0.206), 0.279, 0.098, "Linen")
    p.finish("Grocery • newspaper box")


def marquee(p, x, y):
    # Individual glass tubes stand off the slotted metal pan. Each stroke
    # runs back into its end sockets. Coordinates are fractions of cap height.
    letters = {
        "P": [[(0, 0), (0, 1), (0.72, 1), (1, 0.87), (1, 0.63), (0.74, 0.51), (0.15, 0.51)]],
        "A": [[(0, 0), (0.395, 1)], [(0.605, 1), (1, 0)], [(0.26, 0.34), (0.74, 0.34)]],
        "C": [[(1, 0.86), (0.75, 1), (0.23, 1), (0, 0.83), (0, 0.18), (0.25, 0), (0.72, 0), (1, 0.16)]],
        "I": [[(0.5, 0), (0.5, 1)]],
        "F": [[(0, 0), (0, 1), (1, 1)], [(0.1, 0.53), (0.8, 0.53)]],
        "N": [[(0, 0), (0, 1)], [(0.22, 0.96), (0.78, 0.04)], [(1, 0), (1, 1)]],
    }
    p.box((x, y, -0.04), (6.065, 1.167, 0.187), "Indigo", 0.073, bevel=0.026)
    for i in range(12):
        p.box((x, y - 0.467 + i * 0.085, 0.063), (5.91, 0.018, 0.029), "Gunmetal", 0.005)
    for s in (-1, 1):
        p.box((x, y + s * 0.544, 0.015), (6.038, 0.077, 0.197), "Tarnish", 0.018, bevel=0.011)
        p.box((x + s * 2.984, y, 0.012), (0.075, 1.096, 0.166), "Tarnish", 0.015, bevel=0.008)
        p.rod((x - 2.97, y + s * 0.551, 0.118), (x + 2.97, y + s * 0.551, 0.118), 0.013, "Silk")
    text = "PACIFIC INN"
    widths = [(0.18 if ch == "I" else 0.29 if ch == " " else 0.417) for ch in text]
    x -= 0.5 * (sum(widths) + 0.151 * (len(text) - 1))
    for ch, width in zip(text, widths):
        for stroke in letters.get(ch, ()):
            pts = [(x + u * width, y + (v - 0.5) * 0.697, 0.165) for u, v in stroke]
            p.pipe(pts, 0.028, "Vermilion", 12, 0.076)
            for u, v, w in (pts[0], pts[-1]):
                p.lathe(
                    (u, v, 0.059),
                    Z,
                    [(0, 0.038), (0.052, 0.041), (0.059, 0.035), (0.102, 0.03)],
                    ["Tar", "Tarnish", "Vermilion"],
                    12,
                )
        x += width + 0.151


def lodge(group):
    p = Part(group, (-4.45, 0.021, -7.38))
    # Rooms run the full length of the two-storey arcade in neighborhood.py.
    bay = 12.8 / 6
    for j in range(2):
        y = j * 2.29
        for i in range(6):
            x = (i + 0.25) * bay - 6.4
            p.box((x, y + 1.82, 0.138), (0.381, 0.174, 0.109), "Gunmetal", 0.019)
            label(p, str(101 + 100 * j + i), (x, y + 1.82, 0.197), 0.272, 0.104, "Rice paper")
            p.box((x + 0.427, y + 1.93, 0.204), (0.139, 0.353, 0.203), "Tarnish", 0.014)
            p.lens(
                (x + 0.427, y + 1.934, 0.31),
                0.108,
                0.295,
                ("Rice paper", "Apricot", "Room A", "Rice paper")[(i + j) % 4],
            )
            for band in (-0.096, 0.096):
                p.box((x + 0.427, y + 1.934 + band, 0.312), (0.122, 0.014, 0.017), "Gunmetal", 0.003)
            for s in (-1, 1):
                p.box((x + 0.427 + s * 0.061, y + 1.934, 0.206), (0.019, 0.361, 0.228), "Exterior Gutter", 0.006)
            p.box((x + 0.427, y + 1.767, 0.199), (0.161, 0.024, 0.228), "Gunmetal", 0.006)
            # Tiny lock rosette and latch under the pull.
            p.lathe((x + 0.208, y + 0.949, 0.119), Z, [(-0.011, 0.037), (0.009, 0.036), (0.013, 0.029)], "Tarnish", 18)
            p.box((x + 0.208, y + 0.946, 0.132), (0.007, 0.023, 0.006), "Glaze", 0.002)
            p.box((x + 0.427, y + 2.103, 0.197), (0.18, 0.034, 0.278), "Gunmetal")
    for i in range(6):
        x = (i + 0.5) * bay - 6.4
        p.rod((x, 2.412, 1.067), (x, 4.608, 1.067), 0.04, "Tarnish")
        for k in range(6):
            y = 3.091 + k * 0.213
            p.box((x, y, 1.071), (0.107, 0.027, 0.115), "Gunmetal", 0.01)
    for i in range(11):
        x = -4.36 + i * 0.871
        p.box((x, 5.12, 0.015), (0.046, 0.921, 0.041), "Gunmetal")
        p.beam((x, 4.722, -0.93), (x, 5.48, 0), 0.04, 0.046, "Tarnish")
        if i < 10:
            p.beam((x, 4.85, 0), (x + 0.871, 5.38, 0), 0.029, 0.032, "Exterior Gutter")
    marquee(p, 0.78, 5.96)
    for x in (-2.17, 3.72):
        for y in (5.45, 6.47):
            p.bolt((x, y, 0.089), Z, 0.026, "Exterior Gutter")
    p.finish("Motor lodge • roof marquees and illuminated room numbers")


def fuel_pavilion(group):
    lodge(group)
    # Same centre and yaw as the live double-sided sign in FitForecourtEquipment.
    p = Part(group, (6.60, 0, 1.12), pi / 12)
    for s in (-1, 1):
        x = s * 0.499
        p.box((x, 2.506, 0.027), (0.065, 3.216, 0.268), "Gunmetal", 0.018, bevel=0.016)
        p.box((x, 2.506, 0.163), (0.032, 3.19, 0.026), "Tarnish", 0.005)
        for k in range(10):
            p.bolt((x, 0.994 + 0.328 * k, 0.179), Z, 0.013, "Exterior Gutter")
        for k in range(3):
            p.box((x, 0.27 + 0.182 * k, 0), (0.094, 0.033, 0.159), "Exterior Gutter")
    for y in (0.895, 4.103):
        p.box((0, y, 0.145), (0.957, 0.034, 0.093), "Gunmetal", 0.006)
    p.box((0, 0.604, 0.023), (0.974, 0.418, 0.139), "Indigo", 0.021, bevel=0.013)
    label(p, "24 H  /  365", (0, 0.603, 0.098), 0.821, 0.121, "Rice paper")
    p.finish("Fuel prices • enamel hood and louver blades")
    p = Part(group)
    for z in (-4.35, -2.75):
        for j, x in enumerate((3.05, 4.25)):
            # The crown extends from 1.71 to 1.95 m. The enamel plaque
            # seats on its front edge, clear of the hose elbows.
            p.box((x, 1.784, z + 0.192), (0.558, 0.132, 0.027), "Gunmetal", 0.019, bevel=0.007)
            p.box((x, 1.784, z + 0.207), (0.539, 0.116, 0.009), "Aka" if j == 0 else "Exterior Jade", 0.014)
            label(p, "REGULAR" if j == 0 else "DIESEL", (x, 1.785, z + 0.212), 0.393, 0.062, "Linen")
            for u in (-0.242, 0.242):
                p.bolt((x + u, 1.784, z + 0.211), Z, 0.008, "Exterior Gutter")
            # Use the original luminous meter plane. The keypad and reader
            # directly beneath it come from the hose and nozzle assembly.
            litres = ("37.18", "42.91") if z > -4 else ("21.07", "18.64")
            label(p, litres[j], (x - 0.023, 1.31, z + 0.186), 0.208, 0.103, "Tar")
            label(p, "L", (x + 0.127, 1.292, z + 0.186), 0.029, 0.052, "Indigo")
            for k in range(3):
                u = x + (k - 1) * 0.151
                label(p, ("95", "98", "D")[k], (u, 0.825, z + 0.210), 0.068, 0.043, "Tar" if k == 0 else "Linen")
                for row in range(3):
                    key = (2 - row) * 3 + k + 1
                    label(p, str(key), (x - 0.129 + k * 0.036, 1.015 + row * 0.031, z + 0.2185), 0.01, 0.014, "Tar")
            for u in (-0.242, 0.242):
                p.box((x + u, 1.098, z + 0.177), (0.018, 0.758, 0.014), "Gunmetal", 0.004)
                for y in (0.749, 1.081, 1.457):
                    p.bolt((x + u, y, z + 0.184), Z, 0.006, "Exterior Gutter")
            p.box((x, 0.613, z + 0.18), (0.424, 0.153, 0.011), "Gunmetal", 0.011, bevel=0.003)
            for k in range(6):
                p.box((x, 0.551 + k * 0.024, z + 0.189), (0.396, 0.012, 0.013), "Exterior Gutter", 0.004)
    for x in (2.05, 5.25):
        for h in (0.39, 0.541, 2.044, 3.43, 3.612):
            p.box((x, h, -2.10), (0.394, 0.042, 0.412), "Gunmetal", 0.008, bevel=0.007)
        p.pipe(
            [(x + 0.178, 0.118, -1.91), (x + 0.178, 3.633, -1.91), (x + 0.178, 3.701, -2.76)],
            0.024,
            "Exterior Gutter",
            12,
            0.109,
        )
    for i in range(5):
        x = 1.51 + i * 1.07
        p.beam((x, 3.836, -1.399), (x, 3.836, -5.56), 0.059, 0.08, "Exterior Gutter")
        for k in range(7):
            p.bolt((x, 3.827, -1.413 - k * 0.669), -Y, 0.024, "Gunmetal")
    p.finish("Fuel pavilion • grade plates, pipework and metering")

    # Plated storage bays under the truck display. The LEDs remain on the
    # existing dynamic quad. Nothing in the bay protrudes above its bezel.
    p = Part(group, (-3.275, 0, -3.58))
    for i in range(7):
        x = (i - 3) * 0.672
        p.box((x, 1.354, 0.002), (0.657, 0.504, 0.033), "Glaze", 0.031, bevel=0.007)
        p.box((x, 1.354, 0.022), (0.602, 0.458, 0.021), "Gunmetal", 0.021, bevel=0.005)
        p.box((x, 1.481, 0.042), (0.168, 0.061, 0.028), "Exterior Gutter", 0.008)
        for j in range(6):
            p.box((x, 1.173 + 0.032 * j, 0.041), (0.437, 0.014, 0.034), "Tar", 0.004)
    for s in (-1, 1):
        p.box((s * 2.515, 2.522, 0.004), (0.054, 2.807, 0.057), "Exterior Gutter", 0.009)
        for i in range(13):
            p.bolt((s * 2.515, 1.226 + 0.218 * i, 0.036), Z, 0.013, "Gunmetal")
    p.box((0, 3.953, 0.012), (5.023, 0.052, 0.121), "Tarnish", 0.015)
    p.finish("Touring truck • flush equipment cases, latches and rails")
