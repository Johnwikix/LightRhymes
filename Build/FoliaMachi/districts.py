"""Background architecture and infrastructure for the four street cameras."""

from math import cos, pi, sin
from random import Random

from city_blocks import city_blocks, roof_tank, service_pod, window_finish
from fabrication import Part, Z, cable, label


def condenser(p, x, y, z, scale=1):
    """Wall unit with mounting shoes, a slotted inlet and the outdoor fan."""

    def point(u, v, d):
        return (x + scale * u, y + scale * v, z + scale * d)

    def box(u, v, d, w, h, b, tint):
        p.box(point(u, v, d), (w * scale, h * scale, b * scale), tint, 0.01 * scale)

    for u in (-0.32, 0.32):
        box(u, -0.3, 0.167, 0.048, 0.059, 0.47, "Tarnish")
        p.rod(point(u, -0.61, 0), point(u, -0.33, 0.36), 0.024 * scale, "Exterior Gutter", 8)
    box(0, 0, 0.18, 0.90, 0.54, 0.34, "Salt")
    for i in range(11):
        box(0.279, 0.17 - 0.034 * i, 0.355, 0.209, 0.012, 0.022, "Gunmetal")
    center = point(-0.123, 0, 0.356)
    p.lathe(center, Z, [(0, 0.238), (0.01, 0.238)], "Tar", 24)
    for i in range(9):
        a = i * pi / 9
        p.rod(
            point(-0.123 - 0.21 * cos(a), -0.21 * sin(a), 0.375),
            point(-0.123 + 0.21 * cos(a), 0.21 * sin(a), 0.375),
            0.005 * scale,
            "Exterior Gutter",
            6,
        )
    for i in range(4):
        r = 0.079 + 0.048 * i
        p.arc(
            point(-0.123, 0, 0.388),
            (r - 0.006) * scale,
            (r + 0.006) * scale,
            0,
            2 * pi - 0.003,
            0.012 * scale,
            "Exterior Gutter",
            28,
        )
    p.pipe(
        [point(0.44, -0.18, 0.17), point(0.61, -0.18, 0.17), point(0.61, -0.42, 0.13), point(0.62, -0.42, -0.023)],
        0.022 * scale,
        "Tar",
        8,
        0.07 * scale,
    )


def walkup_return(p, x, floors, pitch, seed, panes):
    """Paired sliding windows and a drain mouth on the exposed end wall."""
    rng = Random(seed+408)
    s = 1 if x > 0 else -1
    for i in range(floors):
        y = pitch*i
        p.box((x+.029*s, y+.122, -2.5), (.119, .223, 4.94), "Soot")
        for j, z in enumerate((-1.068, -3.337)):
            w = 1.264 if j == 0 else 1.718
            h = 1.306 if j == 0 else 1.48
            p.box((x+.033*s, y+1.335, z), (.104, h+.116, w+.115), "Gunmetal")
            tint = rng.choice(("Glaze", "Glaze", "Indigo", "Room C", "Room D"))
            p.face(p.points((x+s*.096, y+1.336+v*h, z-s*u*w)
                            for u, v in ((-.5, -.5), (.5, -.5), (.5, .5), (-.5, .5))), window_finish(tint, panes))
            split = z + .113*(1 if i%2 else -1)
            p.box((x+.12*s, y+1.335, split), (.073, h+.024, .048), "Gunmetal")
            p.box((x+.118*s, y+1.663, z), (.069, .045, w+.021), "Gunmetal")
            p.box((x+.102*s, y+1.262-h*.5, z), (.286, .078, w+.243), "Salt")
            if rng.random() < .46:
                p.box((x+.099*s, y+1.307+h*.39, z), (.005, h*.21, w), window_finish("Canvas", panes))
            if (seed+i+j)%3 == 0:
                p.box((x+.171*s, y+2.181, z), (.494, .067, w+.264), "Shale")
    top = floors*pitch
    p.pipe([(x+.108*s, .118, -2.018), (x+.108*s, top+.241, -2.018),
            (x-.314*s, top+.241, -2.018), (x-.314*s, top, -2.018)], .046, "Tarnish", 10, .103)
    for i in range(floors):
        p.box((x+.086*s, i*pitch+.397, -2.018), (.186, .077, .142), "Exterior Gutter")


def walkup_equipment(p, width, h, seed):
    # Each roof has a different mix of older water storage, exhausts and
    # a stair-head enclosure. Sit them on the roof slab, never on a cable datum.
    p.box((0, h+.049, -2.50), (width+.036, .115, 5.064), "Soot")
    for z in (-4.919, -.081):
        p.box((0, h+.19, z), (width-.012, .288, .155), "Salt")
        p.box((0, h+.347, z), (width+.018, .049, .204), "Gunmetal")
    y = h+.105
    side = 1 if (seed//2)%2 else -1
    u = side*width*.228
    if seed%4 == 0:
        roof_tank(p, u, y, -2.929, .567, 1.463, "Shale")
        roof_tank(p, -.361*u, y, -2.448, .468, 1.274, "Tile")
        p.pipe([(u, y+.44, -2.511), (u, y+.44, -1.73), (-.361*u, y+.44, -1.73),
                (-.361*u, y+.44, -2.114)], .038, "Tarnish", 9, .129)
    elif seed%4 == 1:
        service_pod(p, -u*.78, y, -2.642, min(2.551, width*.511), 1.916, 2.334, "Salt", True)
        for x in (-.51, .51):
            p.box((-u*.78+x, y+.609, -1.208), (.057, 1.217, .058), "Gunmetal")
        p.box((-u*.78, y+1.247, -1.241), (1.761, .081, .571), "Shale")
    elif seed%4 == 2:
        for k in range(2):
            x = (k-.5)*width*.378
            service_pod(p, x, y, -2.17-.376*k, width*.265, .941+.134*k, 1.522, "Soot", True)
            p.pipe([(x, y+.715, -1.914-.376*k), (x, y+1.221, -1.914-.376*k),
                    (x, y+1.221, -3.141), (x, y, -3.141)], .077, "Exterior Gutter", 10, .172)
    else:
        roof_tank(p, u, y, -3.686, .601, 1.676, "Gunmetal")
        for x in (-.629, .629):
            for z in (-2.694, -1.359):
                p.box((x-.59*u, y+.484, z), (.071, .978, .073), "Gunmetal")
        p.box((-.59*u, y+.991, -2.02), (1.581, .079, 1.659), "Shale")
        p.box((-.59*u, y+.313, -1.944), (1.036, .639, .925), "Tile")


def walkup(group, origin, yaw, floors, seed, width=6.4, panes=None):
    """Old concrete bays with additions in different states of repair."""
    rng = Random(seed)
    p = Part(group, origin, yaw)
    pitch = 2.57
    h = floors * pitch
    skin = rng.choice(("Salt", "Tile", "Soot", "Sugi"))
    p.box((0, h * 0.5, -2.5), (width, h, 5), skin)
    bays = int(width / 1.72)
    bay = width / bays
    for i in range(floors):
        y = i * pitch
        p.box((0, y + 0.12, 0.081), (width + 0.016, 0.23, 0.34), "Soot", 0.018)
        for k in range(bays):
            u = (k + 0.5 - bays / 2) * bay
            w = bay - 0.32
            pane = rng.choice(("Glaze", "Glaze", "Room D", "Room E", "Room A", "Room C"))
            p.box((u, y + 1.32, 0.087), (w + 0.14, 1.56, 0.26), "Gunmetal")
            p.lens((u, y + 1.32, 0.223), w, 1.43, window_finish(pane, panes), 0)
            drop = rng.uniform(0.08, 1.23)
            blind = rng.choice(("Canvas", "Indigo", "Sugi"))
            p.box((u, y + 2.046 - drop * 0.5, 0.238), (w - 0.031, drop, 0.011), window_finish(blind, panes))
            for j in range(1, 4):
                p.box((u + w * (j * 0.25 - 0.5), y + 1.34, 0.25), (0.043, 1.48, 0.058), "Exterior Gutter")
            p.box((u, y + 1.69, 0.26), (w, 0.048, 0.058), "Exterior Gutter")
            p.box((u, y + 0.53, 0.204), (w + 0.19, 0.08, 0.49), "Salt")
            if rng.random() < 0.64:
                # A cage set outside the window, with a corrugated sunshade.
                for j in range(12):
                    a = u + (j - 5.5) * (w + 0.14) / 11
                    p.rod((a, y + 0.54, 0.55), (a, y + 2.15, 0.55), 0.011, "Gunmetal", 7)
                for v in (0.54, 1.13, 1.67, 2.13):
                    p.pipe(
                        [
                            (u - w / 2, y + v, 0.10),
                            (u - w / 2, y + v, 0.56),
                            (u + w / 2, y + v, 0.56),
                            (u + w / 2, y + v, 0.10),
                        ],
                        0.021,
                        "Tarnish",
                        8,
                        0.044,
                    )
                p.box((u, y + 2.18, 0.36), (bay - 0.035, 0.09, 0.83), "Shale", 0.015)
            if rng.random() < 0.48:
                condenser(p, u + 0.26, y + 0.32, 0.56, 0.72)
        if i % 2:
            a = (-width / 2 + 0.08, y + 2.37, 0.72)
            b = (width / 2 - 0.19, y + 2.05, 0.75)
            for u, level, z in (a, b):
                p.rod((u, level, 0), (u, level, z), 0.029, "Gunmetal", 10)
                p.rod((u, level, z - 0.079), (u, level, z + 0.023), 0.049, "Linen", 12)
            cable(p, a, b, rng.uniform(0.23, 0.70), 0.023, "Tar")
    for u in (-width / 2 + 0.08, width / 2 - 0.19):
        p.rod((u, 0, 0.285), (u, h + 0.41, 0.285), 0.064, "Tarnish")
        for i in range(floors * 2):
            y = (i + 0.31) * pitch * 0.5
            p.rod((u, y, 0.285), (u, y + 0.078, 0.285), 0.087, "Exterior Gutter")
    walkup_equipment(p, width, h, seed)
    if seed in (45, 46, 47, 88, 158, 207):
        walkup_return(p, width*.5, floors, pitch, seed, panes)
    if seed in (44, 46, 83, 155, 210):
        walkup_return(p, -width*.5, floors, pitch, seed, panes)
    p.finish(f"Tenement • {seed}")


def viaduct(group):
    """An elevated expressway on battered concrete bents beyond the motel."""
    p = Part(group, (0, 0, -23.4), -0.064)
    for i in range(-6, 7):
        x = 8.62 * i
        for s in (-1, 1):
            u = x + s * 1.4
            p.box((u, 3.2, -2.4), (0.63, 6.45, 0.77), "Soot", 0.069, bevel=0.051)
            p.beam((u, 4.32, -2.4), (u + s * 0.81, 6.06, -2.4), 0.48, 0.58, "Salt")
        p.box((x, 6.05, -2.4), (4.90, 0.41, 4.5), "Soot", 0.082)
        p.box((x, 6.53, -2.4), (8.61, 0.65, 4.88), "Salt", 0.045)
        p.box((x, 7.1, 0), (8.61, 0.58, 0.18), "Soot")
        for k in range(17):
            u = x + (k - 8) * 0.506
            p.box((u, 7.52, 0), (0.044, 0.57, 0.12), "Exterior Gutter")
        p.box((x, 7.81, 0), (8.63, 0.072, 0.12), "Gunmetal")
        if i % 2:
            p.pipe(
                [(x, 6.57, -0.24), (x, 10.60, -0.24), (x, 10.96, -0.53), (x, 10.96, -1.43)],
                0.051,
                "Exterior Gutter",
                12,
                0.22,
            )
            p.box((x, 10.91, -1.52), (0.27, 0.16, 0.82), "Gunmetal", 0.052)
            p.box((x, 10.82, -1.52), (0.204, 0.031, 0.68), "Incandescent")
        for k in range(3):
            p.rod((x - 4.31, 6.92 + k * 0.105, 0.13), (x + 4.31, 6.92 + k * 0.105, 0.13), 0.036, "Gunmetal", 8)
        # Beam bearings, cable trays and separate cowl, soleplate and lens
        # for the amber clearance lights under the expressway.
        for s in (-1, 1):
            p.box((x + 2.07 * s, 6.183, -1.091), (0.53, 0.226, 0.615), "Gunmetal", 0.034)
            p.box((x + s * 4.239, 6.557, 0.057), (0.088, 0.591, 0.078), "Tarnish", 0.013)
        p.box((x, 6.281, -0.094), (8.59, 0.181, 0.288), "Shale", 0.011)
        for k in range(6):
            u = x - 3.55 + k * 1.42
            p.beam((u, 6.212, -0.601), (u, 6.662, 0.016), 0.142, 0.135, "Soot")
        p.box((x, 6.404, 0.093), (0.491, 0.352, 0.126), "Gunmetal", 0.033, bevel=0.012)
        p.box((x, 6.563, 0.16), (0.539, 0.063, 0.313), "Exterior Gutter", 0.017)
        p.box((x, 6.391, 0.162), (0.324, 0.181, 0.076), "Tarnish", 0.021)
        p.lens((x, 6.391, 0.201), 0.269, 0.127, "Apricot", 0.023)
        if i % 3 == 1:
            p.pipe(
                [
                    (x + 2, 6.93, 0.061),
                    (x + 2, 6.027, 0.119),
                    (x + 1.708, 5.739, -0.3),
                    (x + 1.408, 5.739, -1.787),
                    (x + 1.408, 0.084, -1.787),
                ],
                0.073,
                "Exterior Gutter",
                12,
                0.237,
            )
        if i % 3 == 0:
            u = x+3.31 if i == 0 else x
            name, exit_no = (("PORT EAST", "E  08    /    1 km") if i >= 0 else
                             ("BAY ROUTE", "E  07    /    600 m"))
            p.box((u, 8.13, .10), (3.74, 1.48, .11), "Canvas", .069)
            for s in (-1, 1):
                p.box((u+s*1.16, 7.947, -.099), (.076, 1.894, .098), "Exterior Gutter")
                p.box((u+s*1.16, 8.621, -.011), (.12, .12, .201), "Gunmetal")
            label(p, name, (u, 8.32, .16), 2.9, .44, "Linen")
            label(p, exit_no, (u, 7.85, .16), 2.53, .24, "Linen")
    p.finish("Harbour expressway • spans and sodium lamps")


def districts(site, group, panes=None):
    city_blocks(site, group, panes)
    if site == "konbini":
        # The origin is the front wall. Keep the five-metre backs and
        # projecting window cages inside their lots on both sides of the road.
        for seed, x, z, yaw, floors in (
            (207, -7.50, -9.17, pi/2, 3),   # Between the sash shop and laundry.
            (208, -24.45, 15.35, pi/2, 5),
            (209, -24.45, 9.45, pi/2, 4),
            (210, -25.10, -1.75, 1.24, 5),  # Northwest corner of the junction.
        ):
            walkup(group, (x, .12, z), yaw, floors, seed, 5.2, panes)
    elif site == "station":
        viaduct(group)
    elif site == "kowloon":
        # Keep the older apartment blocks across the service roads. Their
        # window cages project almost a metre past the wall.
        for i, (x, z, width) in enumerate((
            (-16.41, -25.94, 6.06), (-9.81, -26.67, 6.29), (-3.34, -26.38, 5.91),
            (3.02, -25.89, 5.98), (9.41, -26.93, 5.67), (15.81, -26.28, 6.06),
        )):
            walkup(group, (x, 0, z), 0, 5 + (5*i)%4, 83+i, width, panes)
        for i, (x, z) in enumerate(((-27.38, -7.4), (-26.98, -1.56), (-26.92, 4.27), (-27.49, 10.04))):
            walkup(group, (x, 0, z), pi/2, 5+i%3, 155+i, 5.24, panes)
