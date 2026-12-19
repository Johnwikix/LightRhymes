"""Mechanical and interior assemblies for the Night Shift underpass."""

from math import cos, pi, sin, tau

from mathutils import Matrix, Vector

from coachwork import Saloon
from streetlife import paper_bands
from fabrication import Part, X, Y, Z, circle, label
import wheels

RUNNING_GEAR = {
    "rubber": "Tyre",
    "liner": "Gasket",
    "alloy": "Nickel",
    "brake": "Burnt copper",
    "steel": "Rim",
    "trim": "Armour",
}


def wheel(p, center, r, style):
    side = 1 if center[0] >= 0 else -1
    width = r * (0.544 if style == "small" else 0.637)
    wheels.wheel(p, center, side, r, width, style, RUNNING_GEAR)


def cab_body(frame):
    origin, yaw = frame
    colors = RUNNING_GEAR | {
        "paint": "Cab lacquer",
        "seat": "Taxi upholstery",
        "glass": "Tinted side window",
        "seal": "Gasket",
        "indicator": "Ochre",
        "chrome": "Nickel",
        "tail": "Lacquer",
    }
    # This vehicle faces away from the viewer. Fit the pressed panels to
    # the original rear optics and roof sign, preserving both light centres.
    car = Saloon("07 - Intersection", colors, "sedan")
    car.p.origin = Vector(origin) + Matrix.Rotation(yaw, 3, "Y") @ Vector((0, 0, -0.055))
    car.p.rotation = Matrix.Rotation(yaw + pi, 3, "Y") @ Matrix.Diagonal(Vector((1.143, 1.057, 1.114)))
    car.body()
    car.greenhouse()
    car.details()
    p = Part("07 - Intersection", *frame)
    for z in (-1.364, 1.254):
        p.rod((-0.779, 0.295, z), (0.779, 0.295, z), 0.048, "Zinc", 20)
        for s in (-1, 1):
            wheel(p, (s * 0.781, 0.295, z), 0.295, "alloy")
    p.box((0, 0.768, 0.872), (1.285, 0.111, 0.338), "Taxi upholstery", 0.028, bevel=0.014)
    p.box((0, 0.792, -0.678), (1.176, 0.122, 0.427), "Armour", 0.056, bevel=0.022)
    for s in (-1, 1):
        p.box((s * 0.348, 0.812, 0.776), (0.574, 0.249, 0.171), "Transit moquette", 0.036, bevel=0.024)
        p.box((s * 0.348, 0.994, 0.772), (0.218, 0.142, 0.112), "Tyre", 0.036, bevel=0.031)
        p.box((s * 0.352, 0.995, -0.051), (0.229, 0.134, 0.118), "Armour", 0.039, bevel=0.029)
        p.box((s * 0.352, 0.797, -0.066), (0.431, 0.314, 0.154), "Taxi upholstery", 0.052, bevel=0.024)
        p.box((s * 0.512, 0.538, -2.181), (0.304, 0.142, 0.031), "Gasket", 0.031, bevel=0.005)
        for k in range(3):
            p.lathe(
                (s * (0.431 + 0.078 * k), 0.534, -2.19),
                -Z,
                [(-0.006, 0.034), (0.011, 0.037), (0.016, 0.031), (0.009, 0.026)],
                "Nickel",
                24,
            )
        p.box((s * 0.181, 1.346, 0.087), (0.138, 0.064, 0.178), "Gasket", 0.013, bevel=0.012)
        # Stop-light pods sit on brackets that bolt through the rear deck.
        p.box((s * 0.736, 0.832, 1.817), (0.069, 0.183, 0.056), "Zinc", 0.012, bevel=0.007)
        p.box((s * 0.528, 0.357, 2.018), (0.441, 0.091, 0.124), "Armour", 0.027, bevel=0.014)
    p.box((0, 0.473, -2.186), (0.628, 0.171, 0.022), "Gasket", 0.019, bevel=0.006)
    for k in range(4):
        p.box((0, 0.433 + 0.028 * k, -2.199), (0.58, 0.01, 0.018), "Rim", 0.004)
    p.box((0, 0.575, 2.073), (0.423, 0.166, 0.014), "Gasket", 0.018, bevel=0.004)
    for k in range(5):
        p.box((0, 0.904 + k * 0.02, 1.807), (0.439, 0.008, 0.016), "Rim", 0.003)
    p.finish("Night taxi • passenger compartment and loaded suspension")


def bay_cone(p, x, z, index):
    """Reflective collars, recessed upper bore and chamfered rubber ballast."""
    turn = Matrix.Rotation((0.19, -0.112, 0.038, -0.231)[index], 3, "Y")
    base = Vector((x, -0.0004, z))
    p.box(base + Y * 0.023, (0.392, 0.048, 0.392), "Tyre", 0.012, turn, 0.01)
    p.box(base + Y * 0.046, (0.343, 0.026, 0.343), "Gasket", 0.008, turn, 0.006)
    for s in (-1, 1):
        for t in (-1, 1):
            foot = base + turn @ Vector((s * 0.158, 0.056, t * 0.158))
            p.lathe(foot, Y, [(-0.009, 0.012), (0.002, 0.014), (0.004, 0.008)], "Armour", 16)
    profile = [
        (0.046, 0.169),
        (0.061, 0.17),
        (0.078, 0.156),
        (0.094, 0.147),
        (0.241, 0.118),
        (0.248, 0.118),
        (0.328, 0.102),
        (0.333, 0.101),
        (0.41, 0.085),
        (0.418, 0.085),
        (0.514, 0.066),
        (0.519, 0.065),
        (0.593, 0.05),
        (0.604, 0.054),
        (0.616, 0.053),
        (0.619, 0.048),
        (0.619, 0.037),
        (0.598, 0.035),
        (0.374, 0.077),
    ]
    orange = "Cone orange"
    p.lathe(
        base,
        Y,
        profile,
        [
            "Gasket",
            orange,
            orange,
            orange,
            "Nickel",
            "Retroreflector",
            "Putty",
            orange,
            "Nickel",
            "Retroreflector",
            "Putty",
            orange,
            orange,
            orange,
            orange,
            orange,
            "Armour",
            "Gasket",
        ],
        40,
    )
    for dx, dz in circle(12):
        a = base + Vector((0.14 * dx, 0.077, 0.14 * dz))
        b = base + Vector((0.165 * dx, 0.059, 0.165 * dz))
        p.beam(a, b, 0.009, 0.015, orange, 0.003)
    p.box(base + Vector((0, 0.173, 0.133)), (0.078, 0.044, 0.009), "Putty", 0.004, rotate=Matrix.Rotation(-0.2, 3, "X"))
    label(p, f"{index+1:02}", base + Vector((0, 0.173, 0.139)), 0.054, 0.024, "Gasket")


def cold_chain(p):
    """Refrigerated body clamps, cam locks, drain lines and a perforated tread."""
    for s in (-1, 1):
        # Compression mouldings and joint cover around each door.
        for x in (0.016, 0.799):
            p.box((s * x, 1.361, 2.117), (0.014, 1.172, 0.019), "Gasket", 0.005)
        for y in (0.768, 1.958):
            p.box((s * 0.405, y, 2.119), (0.763, 0.016, 0.023), "Rim", 0.006)
        for y in (0.882, 1.736):
            x = s * 0.734
            p.box((x, y, 2.164), (0.169, 0.075, 0.046), "Zinc", 0.014, bevel=0.011)
            for k in range(3):
                p.lathe(
                    (s * 0.801, y - 0.061 + 0.042 * k, 2.181),
                    Y,
                    [(0, 0.025), (0.031, 0.025), (0.039, 0.019)],
                    "Nickel",
                    18,
                )
            for t in (-1, 1):
                p.bolt((x - 0.037 * s, y + 0.018 * t, 2.188), Z, 0.009, "Nickel")
        x = s * 0.112
        p.pipe(
            [(x, 0.853, 2.197), (x, 0.922, 2.234), (s * 0.361, 0.963, 2.232), (s * 0.361, 0.963, 2.181)],
            0.012,
            "Nickel",
            16,
            0.022,
        )
        p.box((s * 0.304, 0.957, 2.225), (0.128, 0.038, 0.046), "Armour", 0.009, bevel=0.007)
        p.box((s * 0.362, 0.963, 2.158), (0.079, 0.072, 0.104), "Rim", 0.011, bevel=0.01)
        p.bolt((s * 0.391, 0.972, 2.213), Z, 0.011, "Nickel")
        p.box((s * 0.602, 0.875, 2.121), (0.138, 0.113, 0.016), "Gasket", 0.012)
        for k in range(5):
            p.box((s * 0.602, 0.838 + 0.017 * k, 2.131), (0.118, 0.007, 0.011), "Zinc", 0.002)
        p.bolt((s * 0.164, 0.591, 2.144), Z, 0.007, "Nickel")
        # Offset step brackets have through-bolts and drain gaps, and sit
        # below the registration characters and the bumper light guides.
        p.box((s * 0.479, 0.337, 2.152), (0.082, 0.126, 0.233), "Cast", 0.018, bevel=0.01)
        p.bolt((s * 0.479, 0.338, 2.27), Z, 0.023, "Nickel")
        p.box((s * 0.724, 0.317, 2.237), (0.116, 0.014, 0.131), "Ochre", 0.005)
        # Mud flap clamps and marker tape.
        for z in (-1.027, 1.68):
            p.box((s * 0.801, 0.362, z + 0.028), (0.263, 0.048, 0.021), "Zinc", 0.006)
            for j in (-1, 0, 1):
                p.bolt((s * 0.801 + j * 0.098, 0.362, z + 0.039), Z, 0.009, "Nickel")
    p.box((0, 0.284, 2.213), (1.594, 0.054, 0.189), "Zinc", 0.023, bevel=0.014)
    for k in range(18):
        for j in range(2):
            u = -0.617 + 0.072 * k + 0.031 * j
            p.box(
                (u, 0.314, 2.175 + 0.076 * j),
                (0.053, 0.009, 0.018),
                "Nickel",
                0.003,
                rotate=Matrix.Rotation((2 * j - 1) * 0.58, 3, "Y"),
            )
    p.lathe(
        (0.568, 0.226, 2.046),
        Z,
        [(-0.341, 0.046), (0.042, 0.047), (0.046, 0.043), (0.046, 0.039), (-0.057, 0.038)],
        "Rim",
        32,
        loop=True,
    )
    p.rod((0.568, 0.226, 2.013), (0.568, 0.226, 2.044), 0.038, "Gasket")
    p.pipe(
        [(-0.629, 2.116, 0.01), (-0.817, 2.007, 0.079), (-0.817, 2.007, 1.897), (-0.79, 1.972, 2.047)],
        0.014,
        "Nickel",
        14,
        0.063,
    )
    for s in (-1, 1):
        for j in range(4):
            p.box((s * 0.749, 2.024, 0.291 + j * 0.493), (0.028, 0.014, 0.456), "Zinc", 0.005)
    p.finish("Tail lift • insulated door seals, cam handles, hinged steps and heat shield")


def access_box(p, x, z):
    # Folded return lips, stainless pole clamps and a hinged weatherproof cover.
    for y in (1.755, 1.945):
        p.lathe((x, y, z), Y, [(-0.022, 0.084), (-0.017, 0.105), (0.017, 0.105), (0.022, 0.084)], "Zinc", 20)
        p.box((x, y, z + 0.088), (0.209, 0.025, 0.083), "Rim", 0.009, bevel=0.005)
        for s in (-1, 1):
            p.bolt((x + s * 0.084, y, z + 0.126), Z, 0.009, "Nickel")
    p.box((x, 1.85, z + 0.159), (0.218, 0.319, 0.081), "Ochre", 0.024, bevel=0.009)
    p.box((x, 1.85, z + 0.201), (0.194, 0.293, 0.009), "Gasket", 0.013, bevel=0.003)
    p.box((x, 1.85, z + 0.21), (0.183, 0.281, 0.015), "Ochre", 0.011, bevel=0.004)
    for y in (1.756, 1.944):
        p.rod((x - 0.092, y - 0.026, z + 0.214), (x - 0.092, y + 0.026, z + 0.214), 0.008, "Rim", 12)
    p.lathe((x + 0.062, 1.841, z + 0.217), Z, [(0, 0.017), (0.007, 0.014)], "Nickel", 16)
    p.lens((x + 0.062, 1.841, z + 0.225), 0.004, 0.015, "Tyre", 0)
    p.lens((x - 0.013, 1.922, z + 0.218), 0.115, 0.054, "Putty", 0.005)
    for i in range(5):
        p.lens((x - 0.034, 1.909 + i * 0.006, z + 0.219), 0.052 + (i % 2) * 0.013, 0.003, "Cast", 0)
    p.lens((x + 0.017, 1.921, z + 0.219), 0.027, 0.032, "Rust", 0.002)
    for i in range(3):
        p.box((x - 0.013, 1.749 + 0.017 * i, z + 0.218), (0.093, 0.009, 0.009), "Ochre", 0.002)
        p.lens((x - 0.013, 1.746 + 0.017 * i, z + 0.223), 0.086, 0.003, "Gasket", 0)
    p.pipe(
        [(x - 0.035, 1.719, z + 0.163), (x - 0.035, 1.624, z + 0.163), (x - 0.035, 1.57, z + 0.063)],
        0.013,
        "Gasket",
        9,
        0.033,
    )


# Chin to crown stations about the ear line. The sagittal offsets keep
# the mandibular angle below the ears and the chin forward of the throat.
_SKULL = (
    (-0.108, 0.012, 0.016, 0.053),
    (-0.103, 0.025, 0.029, 0.046),
    (-0.095, 0.040, 0.044, 0.036),
    (-0.078, 0.055, 0.062, 0.021),
    (-0.057, 0.064, 0.077, 0.009),
    (-0.034, 0.070, 0.087, 0.002),
    (-0.012, 0.074, 0.092, -0.001),
    (0.008, 0.075, 0.095, -0.004),
    (0.025, 0.076, 0.097, -0.005),
    (0.043, 0.078, 0.098, -0.006),
    (0.058, 0.077, 0.095, -0.007),
    (0.073, 0.073, 0.089, -0.008),
    (0.088, 0.064, 0.079, -0.011),
    (0.101, 0.052, 0.066, -0.012),
    (0.110, 0.041, 0.048, -0.013),
    (0.116, 0.025, 0.031, -0.012),
    (0.119, 0.009, 0.011, -0.011),
)


def bogie(p, x, side):
    """Flanged rail wheels ride at 5.896 m with bearing covers outside the rail."""
    for axle in (-0.354, 0.354):
        hub = (x + axle, -0.854, side * 0.681)
        p.lathe(
            hub,
            Z * side,
            [
                (-0.092, 0.234),
                (-0.071, 0.251),
                (-0.054, 0.249),
                (-0.044, 0.231),
                (0.063, 0.23),
                (0.079, 0.213),
                (0.089, 0.159),
                (0.065, 0.098),
                (0.072, 0.046),
            ],
            "Rim",
            48,
        )
        p.lathe(hub, Z * side, [(0.055, 0.101), (0.084, 0.101), (0.123, 0.071), (0.134, 0.069)], "Gasket", 32)
        p.lathe(hub, Z * side, [(0.117, 0.053), (0.143, 0.055), (0.145, 0.049)], "Zinc", 24)
        p.box((x + axle, -0.821, side * 0.851), (0.171, 0.214, 0.071), "Cast", 0.023, bevel=0.011)
        p.bolt((x + axle, -0.847, side * 0.889), Z * side, 0.036, "Nickel")
    p.box((x, -0.788, side * 0.885), (0.899, 0.084, 0.074), "Gasket", 0.019, bevel=0.011)
    for t in (-1, 1):
        base = Vector((x + t * 0.158, -0.883, side * 0.867))
        p.lathe(base, Y, [(0.015, 0.059), (0.16, 0.059)], "Gasket", 18)
        p.pipe(
            [base + Vector((0.058 * cos(k * tau / 14), k * 0.0025, 0.058 * sin(k * tau / 14))) for k in range(72)],
            0.011,
            "Rim",
            8,
        )


def trackside(p):
    # Plinth, low-profile rail fastenings and a grated inspection walk on
    # the far side. The display and the moving train retain their clearances.
    for k in range(-35, 36):
        x = k * 0.59
        p.box((x, 5.821, 0), (0.234, 0.039, 2.186), "Cast", 0.009)
        for side in (-1, 1):
            z = side * 0.681
            p.box((x, 5.85, z), (0.189, 0.033, 0.343), "Armour", 0.008)
            for d in (-0.132, 0.132):
                p.bolt((x, 5.868, z + d), Y, 0.033, "Zinc")
            # Draught-screen joints and galvanized kickplates.
            if k % 2 == 0:
                p.box((x, 5.908, side * 1.488), (0.049, 0.201, 0.067), "Zinc", 0.008)
                p.bolt((x, 5.89, side * 1.524), Z * side, 0.019, "Nickel")
    for k in range(-19, 20):
        x = k * 1.07
        p.box((x, 5.784, -1.629), (1.042, 0.072, 0.704), "Rim", 0.011)
        p.rod((x, 5.806, -1.892), (x, 6.835, -1.892), 0.025, "Armour", 14)
        p.box((x, 5.942, -1.89), (0.175, 0.211, 0.061), "Zinc", 0.012)
        if k % 4 == 0:
            p.box((x, 5.946, -1.61), (0.521, 0.327, 0.374), "Armour", 0.018, bevel=0.014)
            p.box((x, 5.947, -1.415), (0.492, 0.296, 0.028), "Zinc", 0.016)
            p.pipe([(x, 5.84, -1.546), (x, 5.745, -1.354), (x + 0.408, 5.743, -1.342)], 0.024, "Gasket", 10, 0.062)
        for j in range(5):
            u = x + (j - 2) * 0.172
            p.box((u, 5.825, -1.644), (0.043, 0.017, 0.519), "Armour", 0.004)
    for level in (6.328, 6.829):
        p.rod((-20.86, level, -1.892), (20.86, level, -1.892), 0.029, "Rim", 12)
    for side in (-1, 1):
        x = side * 5.943
        p.box((x, 5.569, 1.879), (0.053, 0.801, 0.044), "Nickel", 0.008)
        for k in range(4):
            p.bolt((x, 5.239 + 0.209 * k, 1.908), Z, 0.014, "Armour")
    p.finish("Guideway • bearing shoes, maintenance walk and signal gear")


def chilled_sample(p, x, y, kind):
    """Physical sample goods lit from the shelf above."""
    coat, ink, word, h = (
        ("Enamel", "Putty", "水", 0.193),
        ("Vinyl", "Ochre", "茶", 0.201),
        ("Ochre", "Gasket", "柑", 0.164),
        ("Coach", "Vinyl", "SODA", 0.157),
        ("Jade", "Putty", "緑", 0.212),
        ("Lacquer", "Putty", "M", 0.149),
    )[kind]
    base = Vector((x, y, 0.432))
    profile = [(0, 0.027), (0.006, 0.033), (0.019, 0.038), (0.113, 0.038)]
    if h > 0.18:
        profile.extend(
            ((h * 0.693, 0.037), (h * 0.753, 0.032), (h * 0.817, 0.018), (h - 0.026, 0.016), (h - 0.021, 0.018))
        )
        p.lathe(base, Y, [(h - 0.023, 0.018), (h - 0.018, 0.019), (h - 0.001, 0.019), (h, 0.017)], "Putty", 18)
    else:
        profile.extend(((h - 0.014, 0.036), (h - 0.006, 0.031), (h - 0.003, 0.032)))
        p.lathe(base, Y, [(h - 0.006, 0.031), (h - 0.002, 0.032), (h, 0.03), (h - 0.001, 0.029)], "Nickel", 24)
    p.lathe(base, Y, profile, coat, 24)
    for v in (0.038, 0.104):
        p.lathe(base, Y, [(v, 0.0388), (v + 0.004, 0.0388)], ink, 24)
    label(p, word, (x, y + 0.071, 0.471), 0.047, 0.034, ink)


def paper_shade(p, x):
    p.rod((x, 2.51, 1.28), (x, 2.87, 1.28), 0.011, "Gasket")
    profile = [(0.624 * t / 52, 0.113 + 0.103 * max(0, sin(pi * t / 52)) ** 0.721 + 0.004 * (t % 2)) for t in range(53)]
    coats = paper_bands(profile, "Honey paper", "Lacquer", range(1, 52, 7))
    p.lathe((x, 1.91, 1.28), Y, profile, coats, 42)
    for y in (1.915, 2.54):
        p.lathe((x, y, 1.28), Y, [(-0.029, 0.115), (-0.021, 0.128), (0.021, 0.128), (0.027, 0.116)], "Gasket", 32)
    for side in (-1, 1):
        p.pipe([(x + side * r, 1.91 + h, 1.28) for h, r in profile], 0.0035, "Zinc", 8)
    label(p, "食" if x < 0 else "堂", (x, 2.221, 1.502), 0.213, 0.233, "Lacquer")
