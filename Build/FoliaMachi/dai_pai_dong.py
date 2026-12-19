"""Working street kitchen, delivery cart and shopfronts in the Kowloon alley."""

from math import cos, pi, sin, tau
from random import Random

from mathutils import Vector

from districts import condenser
import market_kitchen
from fabrication import Part, Y, Z, cable, label
from streetlife import crate


def delivery(group):
    # Model the contact patch at the finished paving height. The axle,
    # folding prop and two side rails all terminate on the same bed.
    p = Part(group, (3.25, 0.02, 3.55))
    axle = Vector((0.116, 0.239, 0))
    p.rod(axle - Z * 0.40, axle + Z * 0.40, 0.023, "Gunmetal", 16)
    for side in (-1, 1):
        centre = axle + Z * (side * 0.351)
        p.lathe(
            centre,
            Z,
            [
                (-0.032, 0.209),
                (-0.031, 0.224),
                (-0.019, 0.236),
                (-0.007, 0.239),
                (0.007, 0.239),
                (0.023, 0.234),
                (0.032, 0.217),
                (0.026, 0.201),
                (-0.022, 0.201),
            ],
            "Tar",
            60,
            loop=True,
        )
        p.lathe(
            centre,
            Z,
            [(-0.021, 0.191), (-0.022, 0.204), (0.022, 0.204), (0.021, 0.191)],
            "Exterior Gutter",
            60,
            loop=True,
        )
        p.lathe(
            centre,
            Z,
            [(-0.045, 0.043), (-0.03, 0.046), (-0.018, 0.03), (0.018, 0.03), (0.032, 0.045), (0.044, 0.042)],
            "Tarnish",
            24,
        )
        for j in range(32):
            angle = j * tau / 32
            point = Vector((cos(angle), sin(angle), 0))
            start = centre + point * 0.033 + Z * (0.018 if j % 2 else -0.018)
            p.rod(start, centre + point * 0.194, 0.0035, "Exterior Gutter", 6)
            p.rod(centre + point * 0.238 - Z * 0.018, centre + point * 0.238 + Z * 0.018, 0.0027, "Tar", 6)
        p.bolt(centre + Z * side * 0.044, Z * side, 0.027, "Exterior Gutter")
        z = side * 0.26
        p.beam((-0.53, 0.478, z), (0.54, 0.478, z), 0.066, 0.064, "Gunmetal", 0.008)
        p.beam((-0.55, 0.475, z), (-1.03, 0.737, z), 0.052, 0.047, "Sugi", 0.007)
        p.rod((-1.02, 0.73, z), (-1.237, 0.79, z), 0.032, "Tar")
        p.box((0.116, 0.356, z), (0.114, 0.3, 0.042), "Gunmetal", 0.017, bevel=0.007)
        p.beam((-0.43, 0.025, z), (-0.396, 0.462, z), 0.032, 0.04, "Tarnish", 0.004)
        p.box((-0.43, 0.016, z), (0.083, 0.032, 0.078), "Tar", 0.01)
        for i in range(5):
            x = -0.485 + i * 0.241
            p.box((x, 0.602, side * 0.287), (0.032, 0.184, 0.024), "Exterior Gutter", 0.005)
            for y in (0.55, 0.657):
                p.bolt((x, y, side * 0.301), Z * side, 0.012, "Gunmetal")
        p.box((0, 0.638, side * 0.263), (1.066, 0.091, 0.031), "Sugi", 0.008, bevel=0.006)
    p.rod((-0.425, 0.082, -0.267), (-0.425, 0.082, 0.267), 0.018, "Exterior Gutter")
    for j in range(7):
        p.box((-0.461 + j * 0.154, 0.541, 0), (0.151, 0.066, 0.54), "Sugi" if j % 3 else "Fawn", 0.006, bevel=0.004)
    for j in range(2):
        crate(p, -0.28 + j * 0.56, 0.575, 0, ("Saffron", "Pear")[j], 871 + j)
    p.finish("Sheung Wan • spoked barrow and citrus delivery")


def stools(group):
    # A folded hoop passes under the tabletop. The stoneware and chopsticks
    # in market_kitchen.py sit at the same .74 m height.
    p = Part(group, (4.85, 0, 3.25))
    p.box((0, 0.719, 0), (0.87, 0.042, 0.87), "Linen", 0.012, bevel=0.009)
    p.box((0, 0.68, 0), (0.819, 0.035, 0.829), "Exterior Gutter", 0.011)
    for side in (-1, 1):
        z = side * 0.322
        for sign in (-1, 1):
            x = 0.328 * sign
            p.rod((x, 0.04, z), (-x, 0.689, z + 0.043 * sign), 0.017, "Exterior Gutter")
            p.rod((x, 0.022, z), (x * 0.91, 0.072, z), 0.02, "Tar")
        p.rod((-0.31, 0.117, z), (0.31, 0.117, z), 0.012, "Tarnish")
        p.bolt((0, 0.368, z + 0.048 * side), side * Z, 0.024, "Exterior Gutter")
    for i, x in enumerate((-0.25, -0.124, 0.014)):
        z = -0.309
        p.lathe(
            (x, 0.74, z),
            Y,
            [(0, 0.047), (0.013, 0.051), (0.108, 0.046), (0.14, 0.025), (0.156, 0.024), (0.169, 0.032), (0.192, 0.029)],
            ["Tar", "Aka" if i else "Glaze", "Linen", "Glaze", "Dye", "Aka"],
            16,
        )
    p.lathe(
        (0.263, 0.74, -0.312),
        Y,
        [(0, 0.046), (0.113, 0.054), (0.122, 0.051), (0.122, 0.043), (0.056, 0.04)],
        "Sugi",
        18,
    )
    for i in range(11):
        a = tau * i / 11
        p.rod(
            (0.263, 0.813, -0.312),
            (0.263 + 0.06 * cos(a), 1.012 + 0.014 * sin(3 * a), -0.312 + 0.06 * sin(a)),
            0.005,
            "Fawn",
            6,
        )
    p.finish("Night supper • folding trestle, condiments and bamboo chopsticks")
    for i, (x, z, yaw) in enumerate(
        ((4.241, 3.33, 0.21), (5.54, 3.17, -0.47), (4.98, 3.94, 0.42), (4.72, 2.621, 0.08))
    ):
        p = Part(group, (x, 0.02, z), yaw)
        enamel = "Exterior Jade" if i == 2 else "Aka"
        p.lathe(
            (0, 0, 0), Y, [(0.348, 0.144), (0.354, 0.151), (0.409, 0.14), (0.427, 0.128), (0.431, 0.105)], enamel, 32
        )
        for j in range(4):
            a = (j + 0.5) * tau / 4
            d = Vector((cos(a), 0, sin(a)))
            p.beam(0.185 * d, 0.119 * d + Y * 0.373, 0.051, 0.057, enamel, 0.011)
            p.rod(0.158 * d + 0.133 * Y, 0.158 * Vector((-sin(a), 0, cos(a))) + 0.133 * Y, 0.013, enamel, 10)
        p.finish("Night supper • stacking stools")


def galley(group):
    market_kitchen.fixtures(group)
    p = Part(group)
    # Stainless drawers, hanging ladles, louvered cabinet and menu leaves.
    for i in range(3):
        x = 4.384 + 0.587 * i
        p.box((x, 0.502, 2.264), (0.539, 0.927, 0.032), "Glaze", 0.019)
        p.box((x, 0.502, 2.288), (0.511, 0.899, 0.024), "Exterior Jade", 0.017, bevel=0.006)
        for j in range(7):
            p.box((x, 0.197 + 0.048 * j, 2.301), (0.39, 0.017, 0.013), "Gunmetal", 0.004)
        p.pipe(
            [
                (x - 0.094, 0.845, 2.303),
                (x - 0.094, 0.845, 2.354),
                (x + 0.094, 0.845, 2.354),
                (x + 0.094, 0.845, 2.303),
            ],
            0.012,
            "Exterior Gutter",
            10,
            0.021,
        )
    for i in range(12):
        x = 4.19 + i * 0.134
        p.box((x, 0.957, 2.339), (0.055, 0.012, 0.023), "Exterior Gutter")
    p.finish("Dai pai dong • drawer hardware and ventilated cabinet")


def tenements(group):
    # Narrow tiled piers with mismatched repairs step around each old frontage.
    rng = Random(186)
    for i, (x, z, angle, w) in enumerate(
        (
            (-3.705, 5.22, pi / 2, 1.48),
            (-3.39, 3.71, pi / 2, 1.45),
            (-3.18, 2.1, pi / 2, 1.52),
            (-3.55, 0.55, pi / 2, 1.45),
            (-2.31, -1.728, 0, 1.34),
            (-0.948, -1.972, 0, 1.11),
            (5.23, -2.268, 0, 1.43),
        )
    ):
        p = Part(group, (x, 0, z), angle)
        for side in (-1, 1):
            u = side * (w / 2 - 0.046)
            for j in range(24):
                colour = rng.choice(("Tile", "Tile", "Tile", "Shale", "Salt", "Soot"))
                p.box((u, 0.075 + j * 0.117, 0.049), (0.113, 0.11, 0.104), colour, 0.005, bevel=0.004)
            p.rod((u, 0.039, 0.132), (u, 6.08 if i > 3 else 4.07, 0.132), 0.03, "Tarnish", 10)
            for j in range(5):
                p.rod((u, 0.56 + j * 0.762, 0.132), (u, 0.6 + j * 0.762, 0.132), 0.045, "Gunmetal")
        for j in range(4):
            cable(
                p,
                (-w / 2, 2.71 + 0.043 * j, 0.116),
                (w / 2, 2.725 + 0.043 * j, 0.132),
                0.099 + rng.random() * 0.18,
                0.011,
                "Tar",
                16,
            )
        if i in (0, 3, 5):
            condenser(p, 0, 2.516, 0.118, 0.707)
        if i in (0, 1, 4):
            for j in range(24):
                p.box((0, 0.15 + j * 0.094, 0.068), (w - 0.214, 0.018, 0.052), "Exterior Gutter", 0.005)
            notices = {0: ("招租", "搬運", "代書"), 1: ("修錶", "換鎖"), 4: ("招工", "頂讓", "收購", "配匙")}[i]
            for j, msg in enumerate(notices):
                u = (j - len(notices) * 0.5) * 0.302 + 0.271 * sin(i * 2)
                y = 1.434 + 0.147 * sin(i * 3 + j * 1.9)
                paper, ink = (("Pulp", "Dye"), ("Dye", "Linen"), ("Linen", "Indigo"), ("Saffron", "Sugi"))[(i + j) % 4]
                p.box((u, y, 0.11), (0.247, 0.485, 0.011), paper, 0.006)
                for k, c in enumerate(msg):
                    label(p, c, (u, y + 0.128 - 0.166 * k, 0.117), 0.132, 0.134, ink)
                label(p, str(3172 + 67 * i + j * 235), (u, y - 0.176, 0.117), 0.184, 0.056, ink)
                p.box((u + 0.031, y + 0.231, 0.117), (0.089, 0.031, 0.005), "Pulp")
        p.finish("Tenements • tiled piers, notices and security grilles")

    p = Part(group)
    # The seven audio-reactive window inserts stay exposed between mullions.
    for j in range(7):
        x = 0.028 + j * 0.69
        for s in (-1, 1):
            p.box((x + 0.226 * s, 5.55, -1.402), (0.042, 0.589, 0.157), "Glaze", 0.009)
        p.box((x, 5.28, -1.361), (0.52, 0.065, 0.229), "Salt", 0.011, bevel=0.007)
        p.box((x, 5.635, -1.424), (0.415, 0.023, 0.049), "Tarnish")
        p.box((x, 5.554, -1.416), (0.016, 0.488, 0.042), "Gunmetal")
        for k in range(4):
            p.rod((x - 0.217 + 0.144 * k, 5.31, -1.289), (x - 0.217 + 0.144 * k, 5.489, -1.289), 0.008, "Gunmetal", 6)
        p.rod((x - 0.237, 5.49, -1.289), (x + 0.237, 5.49, -1.289), 0.012, "Tarnish", 8)
    for y in (3.252, 5.187):
        p.box((2.10, y, -1.344), (4.396, 0.062, 0.123), "Gunmetal", 0.013, bevel=0.008)
        for x in (-0.041, 4.244):
            p.bolt((x, y, -1.276), Z, 0.022, "Exterior Gutter")
    for s in (-1, 1):
        x = 2.1 + 2.182 * s
        for j in range(3):
            p.rod(
                (x + 0.041 * j * s, 2.964, -1.361),
                (x + 0.041 * j * s, 5.942, -1.361),
                0.018,
                "Tarnish" if j else "Tar",
                8,
            )
        for j in range(11):
            p.box((x + 0.041 * s, 3.125 + j * 0.248, -1.342), (0.158, 0.025, 0.046), "Exterior Gutter")
    p.finish("Tenements • barred transoms and cable trunking")
    extract_duct(group)


def extract_duct(group):
    """A rear extraction grille and rain hood fitted clear of the canvas."""
    p = Part(group)
    x, y, z = 5.681, 1.981, 0.964
    # The fixed stall back is solid between z=1.30 and 1.36. Flanges
    # terminate against each face, with the elbow entirely behind the wall.
    p.box((x, y, 1.37), (0.227, 0.217, 0.023), "Gunmetal", 0.012, bevel=0.005)
    p.lathe((x, y, 1.379), Z, [(0, 0.101), (0.016, 0.099), (0.018, 0.091), (0.008, 0.09)], "Spun steel", 48)
    p.rod((x, y, 1.387), (x, y, 1.389), 0.091, "Tar", 36)
    for i in range(-4, 5):
        half_span = (0.091**2 - (i * 0.018)**2) ** 0.5
        p.box((x, y + i * 0.018, 1.397), (2 * half_span, 0.006, 0.017), "Exterior Gutter", 0.002)
    for s in (-1, 1):
        for t in (-1, 1):
            p.bolt((x + s * 0.094, y + t * 0.09, 1.381), Z, 0.0054, "Spun steel")
    p.lathe((x, y, 1.301), -Z, [(0, 0.108), (0.012, 0.108), (0.028, 0.086)], "Exterior Gutter", 42)
    p.pipe([(x, y, 1.29), (x, y, z), (x, 2.844, z)], 0.073, "Exterior Gutter", 42, 0.142, 12)
    for level in (2.163, 2.359, 2.661, 2.828):
        p.lathe((x, level, z), Y, [(-0.012, 0.073), (-0.009, 0.077), (0.009, 0.077), (0.012, 0.073)],
                "Spun steel", 42)
    p.beam((x, 2.359, z + 0.061), (x, 2.397, 1.227), 0.036, 0.027, "Gunmetal", 0.006)
    p.lathe((x, 2.841, z), Y, [(-0.005, 0.075), (0.003, 0.113), (0.011, 0.114), (0.014, 0.096)],
            "Spun steel", 48)
    p.rod((x, 2.85, z), (x, 2.924, z), 0.048, "Tar", 32)
    for i in range(8):
        a = tau * i / 8
        dx, dz = cos(a) * 0.092, sin(a) * 0.092
        p.rod((x + dx, 2.851, z + dz), (x + dx, 2.937, z + dz), 0.006, "Gunmetal", 10)
    p.lathe((x, 2.911, z), Y, [(0, 0.133), (0.006, 0.136), (0.014, 0.134),
                                (0.058, 0.034), (0.061, 0.013)], "Exterior Gutter", 48)
    p.finish("Kitchen • extraction grille and weather cowl")


def build(group):
    delivery(group)
    galley(group)
    stools(group)
    tenements(group)
