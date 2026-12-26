"""Street-aligned lots, occupied façades and mechanical roofs for the four street views."""

from math import cos, pi, sin
from random import Random

from fabrication import Part, Y


CITY_LOTS = {
    # (centre X, centre Z, yaw, width, depth, occupied floors, building type)
    # Corners face the two intersecting roads. The view above the shop sign
    # falls between the low school wing and the setback office on the right.
    "konbini": (
        (-36.95, -4.8, 1.38, 8.7, 8.0, 5, "flats"),
        (-30, -16.7, 1.22, 9.5, 7.6, 7, "clinic"),
        (-28, -30, .06, 9.9, 9.3, 4, "school"),
        (-15, -28, .02, 9.1, 7.4, 3, "flats"),
        (-4.7, -27, 0, 8.1, 5.9, 2, "workshop"),
        (12.4, -28, -.06, 10.3, 7.5, 3, "school"),
        (-5.2, -39, .21, 9.8, 8.1, 4, "clinic"),
        (-18.7, -44, .29, 10.4, 11.8, 8, "flats"),
        (-33.5, -42.3, -.10, 10.9, 9.1, 4, "clinic"),
        (-42.5, -28.8, .49, 10.8, 11.2, 7, "office"),
        (-52.4, -14, 1.48, 13.4, 8.9, 12, "flats"),
        (-55, -36.4, 1.16, 10.8, 8.6, 6, "school"),
        (-53, -58, .22, 14.8, 13.4, 6, "clinic"),
        (-70, -45, .78, 11.7, 10.7, 14, "office"),
        (-36, -69, .13, 12.1, 13.9, 11, "office"),
        (-20, -68, -.06, 11.4, 8.2, 6, "clinic"),
        (-5.4, -60, -.20, 8.7, 10.4, 8, "flats"),
        (14.7, -51, .03, 14.5, 11.3, 12, "office"),
        (-46, -84, .15, 15.6, 10.3, 8, "flats"),
        (-64, -84, .43, 13.1, 11.9, 7, "school"),
        (-85, -66, .52, 15.6, 15.1, 16, "office"),
        (-25, -91, .46, 9.5, 13.6, 13, "flats"),
        (13, -78, .12, 10.4, 10.1, 9, "clinic"),
    ),
    # Development beyond the elevated highway, with a mostly low industrial
    # strip between the two apartment clusters.
    "station": (
        (-56, -40.13, .18, 11.7, 9.4, 6, "flats"),
        (-42.5, -37.91, .03, 9.4, 8.6, 3, "workshop"),
        (-30.6, -39.2, .22, 10.4, 9.5, 5, "clinic"),
        (-16.1, -36, -.12, 10.9, 8.6, 3, "school"),
        (-3, -38, .16, 10.5, 10.7, 2, "workshop"),
        (11, -41, -.08, 12.6, 9.7, 5, "flats"),
        (26, -40, -.14, 11.3, 9.6, 3, "clinic"),
        (-70, -49, .12, 13.5, 10.3, 9, "office"),
        (-50, -55, .27, 13.4, 11.6, 7, "clinic"),
        (-32, -56, -.09, 11.4, 10.9, 4, "flats"),
        (-7, -62, .37, 12.9, 10.8, 8, "office"),
        (12, -65, -.1, 14, 9.1, 6, "school"),
        (35, -61, .09, 13.1, 11.5, 8, "flats"),
        (-67, -75, .14, 15.5, 11.6, 11, "clinic"),
        (-42, -78, .45, 16.4, 12.1, 8, "office"),
        (-22, -83, .04, 12.8, 11.4, 5, "school"),
        (4, -89, -.29, 14, 10.1, 9, "office"),
    ),
    "kowloon": (
        (-53, -29, .96, 12, 9.2, 9, "flats"),
        (-44, -43, .62, 10.2, 9.4, 13, "office"),
        (-31.2, -54.5, -.04, 10.3, 8.7, 8, "school"),
        (-10, -42, -.07, 10.4, 10.9, 10, "flats"),
        (3, -39.75, .11, 11.2, 10.2, 8, "clinic"),
        (14.28, -46.2, -.04, 7.61, 9.9, 11, "office"),
        (-62, -62, .48, 15.3, 11.9, 16, "office"),
        (-34, -69, .15, 14.1, 12.8, 14, "clinic"),
        (-8, -64, .02, 11.9, 13.1, 15, "flats"),
        (25, -64, -.14, 13.6, 11.2, 12, "school"),
    ),
    "cyberpunk": (
        (-36, -68, .06, 9.4, 8.7, 11, "flats"),
        (-21, -69, .32, 10.2, 10.1, 14, "clinic"),
        (-5, -74, -.09, 12.7, 9.4, 10, "office"),
        (12, -68, -.23, 10.8, 11.1, 12, "flats"),
        (29, -67, -.13, 12.1, 9.2, 14, "office"),
    ),
}

STOREY = {"flats": 2.73, "office": 3.49, "clinic": 3.21, "school": 3.10, "workshop": 3.46}
FINISH = {
    "flats": ("Salt", "Tile", "Fawn"),
    "office": ("Shale", "Exterior Gutter", "Glaze"),
    "clinic": ("Salt", "Linen", "Indigo"),
    "school": ("Soot", "Salt", "Canvas"),
    "workshop": ("Shale", "Salt", "Aka"),
}
# A few independent tall buildings carry aviation lights. Shorter buildings
# share no red point lights with the lyric displays.
OBSTRUCTION_LIGHTS = {"konbini": (7, 13, 20), "station": (8, 13), "kowloon": (1, 8), "cyberpunk": (1,)}


def service_pod(p, x, y, z, w, h, d, skin, detail):
    """Louvred roof plant on a raised equipment plinth."""
    p.box((x, y+.086, z), (w+.12, .18, d+.12), "Soot")
    p.box((x, y+h*.5, z), (w, h, d), skin)
    p.box((x, y+h, z), (w+.14, .11, d+.14), "Exterior Gutter")
    p.lens((x, y+h*.54, z+d*.5+.009), w*.78, h*.54, "Tar", 0)
    if detail:
        for i in range(5):
            p.box((x, y+h*(.31+i*.107), z+d*.5+.045), (w*.81, .062, .115), "Gunmetal")
        p.box((x+w*.5, y+h*.54, z), (.115, h*.52, d*.67), "Glaze")


def roof_tank(p, x, y, z, radius, height, coat):
    """Corrugated water cistern on a kerb with top feed and overflow."""
    p.box((x, y+.11, z), (radius*2.18, .22, radius*2.18), "Soot")
    p.lathe((x, y, z), Y, [
        (.212, radius*.84), (.276, radius), (height-.13, radius),
        (height-.041, radius*.92), (height, radius*.59),
    ], coat, 20)
    for i in range(4):
        v = .37+(height-.58)*i/3
        p.rod((x, y+v, z), (x, y+v+.037, z), radius+.015, "Gunmetal", 20)
    p.pipe([(x, y+height-.08, z), (x, y+height+.14, z),
            (x+1.24*radius, y+height+.14, z), (x+1.24*radius, y, z)],
           .038, "Exterior Gutter", 8, .108, 3)


def roof(p, w, d, h, kind, seed, detailed, beacon):
    """The crowns follow the plan of the lift, ventilation and daylight shafts."""
    side = 1 if seed % 2 else -1
    p.box((0, h+.047, 0), (w+.22, .142, d+.22), "Gunmetal")
    if kind == "workshop":
        # Sawtooth workshop roof. The short vertical return is north light.
        for i in range(3):
            a = (i/3-.5)*w
            b = a+w/3
            p.beam((a, h+.116, 0), (b, h+1.14, 0), d+.28, .096, "Shale")
            p.box((b-.058, h+.562, 0), (.126, 1.02, d-.02), "Glaze")
            for s in (-1, 1):
                side_points = [(a, h+.11, s*d/2), (b, h+.11, s*d/2), (b, h+1.10, s*d/2)]
                p.face(p.points(side_points if s > 0 else reversed(side_points)), "Soot")
        return
    wheelhouse = side*w*.275
    y = h+.115
    if kind == "school":
        for s in (-1, 1):
            for i in range(7):
                u = (i-3)*w/6
                p.box((u, y+.459, s*d*.498), (.065, .928, .065), "Gunmetal")
            p.box((0, y+.923, s*d*.498), (w+.055, .061, .061), "Gunmetal")
        service_pod(p, -wheelhouse, y, 0, w*.24, 2.12, d*.45, "Salt", detailed)
    elif kind == "flats":
        service_pod(p, wheelhouse, y, -d*.196, w*.284, 2.064, d*.366, "Salt", detailed)
        if detailed:
            roof_tank(p, -wheelhouse, y, d*.153, .706, 1.83, "Shale")
        else:
            p.box((-wheelhouse, y+.381, 0), (.665, .773, d*.583), "Soot")
    elif kind == "clinic":
        service_pod(p, -wheelhouse, y, 0, w*.324, 1.43, d*.492, "Shale", detailed)
        for k in range(3):
            u = wheelhouse+.41*(k-1)
            p.lathe((u, y, -d*.245), Y, [(0, .152), (1.24, .152), (1.38, .19)], "Gunmetal", 10)
        if detailed:
            for i in range(6):
                x = (i-2.5)*w*.118
                p.box((x, y+.39, d*.331), (.064, .79, .081), "Exterior Gutter")
            p.box((0, y+.817, d*.331), (w*.65, .088, .673), "Shale")
    else:
        # An offset mechanical penthouse with a glazed clerestory.
        p.box((0, y+.74, 0), (w*.79, 1.49, d*.69), "Glaze")
        p.box((0, y+1.502, 0), (w*.823, .143, d*.74), "Exterior Gutter")
        for i in range(9):
            p.box(((i-4)*w*.096, y+.764, d*.345), (.086, 1.48, .164), "Salt")
        service_pod(p, wheelhouse, y+1.568, 0, w*.208, 1.51, d*.52, "Shale", detailed)
    if beacon:
        x, z = .41*w*side, -.436*d
        p.box((x, y+.408, z), (.313, .831, .309), "Gunmetal")
        tip = y + 3.1 + (seed%5)*.428
        p.rod((x, y+.725, z), (x, tip, z), .046, "Exterior Gutter", 8)
        p.rod((x, tip-.061, z), (x, tip+.075, z), .073, "Exterior Beacon", 8)


def occupancy(rng, kind, n, muted):
    """One switch per home, office suite or workshop, with a shared colour temperature."""
    if muted:
        return [None]*n
    out = []
    if kind == "office":
        active = rng.random() < .27
        while len(out) < n:
            coat = rng.choice(("Room B", "Room D", "Room E", "Room D", "Room C"))
            occupied = rng.random() < (.68 if active else .057)
            out.extend([coat if occupied else None]*rng.randint(2, 5))
    else:
        occupancy_rate = {"flats": .275, "clinic": .201, "school": .098, "workshop": .157}[kind]
        warm = ("Room A", "Room C", "Room C", "Room E", "Room D", "Room C")
        cool = ("Room C", "Room D", "Room B", "Room E", "Room D")
        while len(out) < n:
            occupied = rng.random() < occupancy_rate
            coat = rng.choice(warm if kind == "flats" else cool) if occupied else None
            out.extend([coat]*rng.choice((1, 1, 2)))
    return out[:n]



def stair(p, width, floors, pitch, side):
    """Two steel flights per storey, with half-landings on the outer wall."""
    x = side*(width*.5-1.65)
    for end in (-1, 1):
        u = x+end*1.426
        p.box((u, floors*pitch*.5, 1.641), (.096, floors*pitch, .091), "Gunmetal")
        p.box((u, floors*pitch*.5, .243), (.096, floors*pitch, .102), "Gunmetal")
    for level in range(floors*2):
        sign = 1 if level % 2 else -1
        y = level*pitch*.5
        z = .602 if sign < 0 else 1.294
        p.box((x+sign*1.278, y+.045, .932), (.48, .109, 1.602), "Gunmetal")
        for front in (z-.316, z+.316):
            p.beam((x+sign*1.092, y+.036, front), (x-sign*1.092, y+pitch*.5+.036, front),
                   .057, .106, "Exterior Gutter")
        p.rod((x+sign*1.092, y+.971, z+.316), (x-sign*1.092, y+pitch*.5+.971, z+.316),
              .032, "Gunmetal", 8)
        for i in range(8):
            u = x+sign*(1.092-.312*i)
            v = y+.052+pitch*i/14
            p.box((u, v, z), (.32, .07, .678), "Shale")
            if i in (0, 4, 7):
                p.rod((u, v, z+.316), (u, v+.933, z+.316), .022, "Gunmetal", 6)
        p.beam((x+sign*1.426, y+.092, .214), (x+sign*1.426, y+.092, 0), .11, .123, "Gunmetal")
    p.box((x-1.276, floors*pitch+.046, .932), (.478, .104, 1.602), "Gunmetal")

def balcony(p, width, y, bay, n, floor, detail, material):
    # Continuous deck but individual apartments own the rails and privacy screens.
    p.box((0, y+.079, .403), (width+.057, .158, .874), "Salt")
    p.box((0, y+1.12, .795), (width-.158, .053, .062), "Gunmetal")
    p.box((0, y+.391, .774), (width-.168, .481, .108), material)
    for i in range(n+1):
        u = (i-n*.5)*bay
        p.box((u, y+.633, .791), (.059, .986, .057), "Exterior Gutter")
        if 0 < i < n and i % 2 == 0:
            p.box((u, y+1.203, .419), (.071, 2.19, .684), "Salt")
    if detail:
        for i in range(n):
            u = (i+.5-n*.5)*bay
            p.lens((u, y+.827, .786), bay-.083, .373, "Glaze", 0)
            if (i+floor*3) % 7 == 0:
                p.box((u, y+.962, .489), (.731, .493, .376), "Salt")
                for j in range(3):
                    p.lens((u, y+.854+.114*j, .682), .577, .045, "Soot", 0)


def shopfront(p, width, pitch, kind):
    """Recessed bay doors and a return canopy for the lane beyond the convenience store."""
    if kind == "workshop":
        p.box((0, .155, .224), (width-.2, .302, .49), "Soot")
        for s in (-1, 1):
            u = s*width*.232
            p.box((u, 1.423, .073), (width*.425, 2.718, .184), "Gunmetal")
            for j in range(15):
                p.lens((u, .382+.153*j, .176), width*.405, .127, "Shale", 0)
            p.box((u, 2.63, .183), (width*.423, .24, .414), "Aka")
        p.box((0, 2.872, .44), (width+.284, .109, .937), "Exterior Gutter")
    else:
        p.lens((0, pitch*.482, .017), width-.355, pitch*.826, "Glaze", 0)
        for i in range(6):
            u = (i-2.5)*(width-.396)/5
            p.box((u, pitch*.489, .062), (.107, pitch*.842, .141), "Exterior Gutter")
        p.box((0, pitch*.813, .369), (width+.067, .16, .776), "Gunmetal")
        p.box((0, pitch*.812, .765), (width*.632, .102, .037), FINISH[kind][2])


def glazing(kit, name, light=None, tint="#697e89"):
    # A sealed, coated pane. In the opaque GGX workflow the tint controls
    # specular reflectance, independently of the light behind the glass.
    # MachiTrace.hlsl uses the packed finish (0x1e) to select the reflected cloud field.
    return kit.mat("District glass/" + name, tint, .085, .92, emission=light)


def building_panes(kit):
    """Use coated finishes on window inserts without changing lamps or shop signs."""
    return {
        "Glaze": glazing(kit, "Smoke").name,
        "Indigo": glazing(kit, "Blue grey", tint="#536c80").name,
        "Shale": glazing(kit, "Slate", tint="#636e79").name,
        "Soot": glazing(kit, "Drawn shade", tint="#586369").name,
        "Sugi": glazing(kit, "Bamboo blind", tint="#736f65").name,
        "Canvas": glazing(kit, "Canvas blind", tint="#647c79").name,
        "Room A": glazing(kit, "Tungsten", (.21, .086, .032)).name,
        "Room B": glazing(kit, "Cool white", (.044, .093, .115)).name,
        "Room C": glazing(kit, "Amber", (.067, .039, .016)).name,
        "Room D": glazing(kit, "Television", (.011, .023, .028)).name,
        "Room E": glazing(kit, "Warm white", (.105, .084, .071)).name,
    }


def window_finish(name, panes):
    # Only window inserts use the optional coated finish. The same swatches
    # also paint shop signs, balcony rails and furniture elsewhere.
    return panes[name] if panes is not None else name


def elevation(p, width, floors, kind, pitch, seed, front, detail, quiet, north_flats=False, panes=None):
    rng = Random(seed)
    _, trim, accent = FINISH[kind]
    is_gallery = kind == "flats" and front
    is_curtain_wall = kind == "office"
    glazing = window_finish("Glaze", panes)
    span = {"flats": 2.07, "office": 1.47, "clinic": 1.83, "school": 2.24, "workshop": 2.04}[kind]
    n = max(3, round(width/span))
    bay = (width-.424)/n
    aperture = bay - (.125 if is_curtain_wall else .31)
    clear = pitch * (.738 if is_curtain_wall or is_gallery else .568)
    total = floors*pitch
    first = 1 if front and detail else 0
    if first:
        shopfront(p, width, pitch, kind)
    # Long steel stiles and continuous ribbons use one piece per bay or floor.
    # Individual panes sit at different depths behind the common slab edge.
    for i in range(n+1):
        u = (i-n*.5)*bay
        depth = .196 if i in (0, n) else .126
        if not is_curtain_wall and i % 2 and i != n:
            continue
        p.box((u, (floors+first)*pitch*.5, depth*.44), (.096, total-first*pitch, depth), trim)
    if kind in ("office", "clinic") and front:
        spine = (1 if seed % 2 else -1) * (width*.5-.211)
        p.box((spine, .5*total, .094), (.317, total+.24, .373), accent)
        if detail:
            for side in (-1, 1):
                p.box((spine+.126*side, .5*total, .289), (.037, total+.24, .091), "Exterior Gutter")
    # Side walls have smaller openings for stair landings and utilities.
    blind = None if front else (n-1 if seed % 2 else 0)
    for level in range(first, floors):
        base = level*pitch
        y = base+pitch*(.51 if is_gallery else .558)
        occupied = occupancy(rng, kind, n, quiet and y < 6.5)
        if not front and (level + seed)%3 == 0:
            occupied = [None]*n
        if north_flats and level >= 3:
            # Frame a kitchen/living room pair between a cool television
            # below and a dim upper window, just clear of the lyric board.
            occupied = [None]*n
            if level == 5:
                occupied[2:4] = ("Room C", "Room A")
            elif level == 4:
                occupied[1] = "Room B"
            elif level == 6:
                occupied[-1] = "Room C"
            elif level == 3:
                occupied[3] = "Room D"
        if is_gallery:
            balcony(p, width, base, bay, n, level+seed, detail, accent if level%4 == 0 else "Soot")
        elif is_curtain_wall or kind == "school":
            p.box((0, base+.199, .073), (width+.04, .201, .242), trim)
            p.lens((0, y, .006), width-.407, clear, glazing, 0)
        else:
            p.box((0, y-clear*.5-.058, .095), (width-.04, .115, .261), trim)
        for i, lamp in enumerate(occupied):
            u = (i+.5-n*.5)*bay
            if i == blind:
                p.lens((u, y-.311, .024), aperture*.68, clear*.508, glazing, 0)
                p.lens((u, y-.281, .035), aperture*.691, .043, trim, 0)
                continue
            if not is_curtain_wall and kind != "school":
                p.lens((u, y, .019), aperture+.074, clear+.043, "Tar", 0)
            glass = rng.choice(("Glaze", "Glaze", "Glaze", "Indigo", "Shale"))
            if lamp or detail or not is_curtain_wall:
                p.lens((u, y, .031), aperture, clear, window_finish(glass, panes), 0)
            if lamp:
                drop = rng.choice((.087, .206, .283, .494, .611))*clear
                if is_gallery:
                    # The solid railing already masks the bottom of the pane.
                    drop = min(drop, .194*clear)
                p.lens((u, y-drop*.5, .043), aperture-.062, clear-drop-.048, window_finish(lamp, panes), 0)
                if detail and drop > .3:
                    p.lens((u, y+(clear-drop)*.5, .049), aperture-.03, drop-.05, window_finish("Soot", panes), 0)
                    p.lens((u, y+clear*.5-drop, .058), aperture-.025, .037, "Exterior Gutter", 0)
                if kind == "flats" and rng.random() < .6:
                    edge = rng.choice((-1, 1))
                    p.lens((u+edge*aperture*.399, y, .053), aperture*.184, clear, window_finish("Soot", panes), 0)
            if detail or lamp:
                if not is_curtain_wall:
                    p.lens((u, y, .067), .054, clear+.048, "Gunmetal", 0)
                p.lens((u, y+clear*.259, .071), aperture+.056, .061, "Gunmetal", 0)
        if detail and not is_gallery and (kind == "office" or level % 3 == 2):
            p.box((0, base+pitch-.042, .151), (width+.086, .117, .349), "Exterior Gutter")
    if not front:
        end = (1 if blind else -1)*(width/2-.319)
        p.box((end, total*.5, .168), (.087, total+.083, .132), "Gunmetal")
        for y in (pitch*j+.156 for j in range(floors)):
            p.box((end, y, .101), (.161, .087, .308), "Exterior Gutter")


def city_blocks(site, group, panes=None):
    for i, (x, z, yaw, w, d, floors, kind) in enumerate(CITY_LOTS[site]):
        seed = {"konbini": 336, "station": 118, "kowloon": 362, "cyberpunk": 457}[site]+i*37
        detail = x*x + z*z < 56**2
        pitch = STOREY[kind]
        h = pitch*floors
        title = f"{site} • {kind} {i:02d}"
        p = Part(group, (x, 0, z), yaw)
        p.box((0, h*.5, 0), (w, h, d), FINISH[kind][0])
        roof(p, w, d, h, kind, seed, detail, i in OBSTRUCTION_LIGHTS[site])
        p.finish(title+" • shell and plant")
        for side in (0, -1, 1):
            ux = side*w*.5
            uz = 0 if side else d*.5
            origin = (x+cos(yaw)*ux+sin(yaw)*uz, 0, z-sin(yaw)*ux+cos(yaw)*uz)
            wall = Part(group, origin, yaw+side*pi/2)
            elevation(wall, d if side else w, floors, kind, pitch, seed+side*173,
                      side == 0, detail, site == "cyberpunk",
                      north_flats=(site, i, side) == ("konbini", 7, 0), panes=panes)
            if not side and (site, i) in (("konbini", 2), ("station", 2), ("kowloon", 4)):
                stair(wall, w, floors, pitch, -1 if site == "station" else 1)
            wall.finish(title+(" • street frontage" if side == 0 else f" • return {side}"))
