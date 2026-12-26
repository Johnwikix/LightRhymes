"""Low foreground assemblies on the far side of the street, in Y-up metres."""

from math import cos, sin, tan
from random import Random

from fabrication import Part, Y, chamfer, circle
from wide_streets import surface


def _wheel_stop(p, rubber, amber, metal):
    # Extrude the yellow inserts with the body so they wrap both sloping faces.
    section = [(-.004, -.115), (.039, -.115), (.146, -.058),
               (.146, .058), (.039, .115), (-.004, .115)]
    stations = [-.77, -.70, -.49, -.37, -.22, .22, .37, .49, .70, .77]
    p.loft([[(x, y, z) for y, z in section] for x in stations], [rubber, amber] * 4 + [rubber])
    for x in (-.43, .43):
        p.bolt((x, .146, 0), Y, .029, metal)


def _agave(p, x, z, size, greens, rng):
    # A folded spine catches the sky on one side of each blade.
    for i in range(17):
        angle = i * 2.4 + rng.uniform(-.21, .21)
        reach = size * (.30 - .014 * i)
        height = size * (.084 + .014 * i + rng.uniform(-.02, .02))
        width = size * rng.uniform(.035, .056)
        u, v = cos(angle), sin(angle)
        base = (x, .126, z)
        mid = (x + .38 * reach * u, .14 + .49 * height, z + .38 * reach * v)
        blade = p.points([base, (mid[0] - v * width, mid[1], mid[2] + u * width),
                          (x + reach * u, .14 + height, z + reach * v),
                          (mid[0] + v * width, mid[1], mid[2] - u * width),
                          (mid[0], mid[1] + .027 * size, mid[2])])
        color = rng.choice(greens)
        for j in range(4):
            p.face((blade[j], blade[(j + 1) % 4], blade[4]), color)


def _island(kit, p, rubber):
    concrete = kit.mat("Station/Island kerb", "#918c81", .81, kind=15).name
    gravel = kit.mat("Station/Volcanic gravel", "#443e39", .92).name
    greens = [kit.mat("Station/Agave " + color, color, .55).name
              for color in ("#326457", "#58866f", "#879660")]
    marker = kit.mat("Station/Inset guide light", "#f7b676", .41, emission=(1.18, .49, .08)).name
    rings = [[(x, y, z) for x, z in reversed(chamfer(w, d, c))]
             for y, w, d, c in ((-.004, .68, 4.04, .18), (.126, .68, 4.04, .18),
                                (.153, .63, 3.99, .16), (.153, .50, 3.86, .13),
                                (.134, .50, 3.86, .13))]
    p.loft(rings, [concrete, concrete, concrete, gravel])
    for z in (-1.58, 0, 1.58):
        p.box((.333, .077, z), (.043, .071, .31), rubber, .008, bevel=.006)
        p.face(p.points([(.356, y, z + u) for y, u in
                         ((.058, -.114), (.096, -.114), (.096, .114), (.058, .114))]), marker)
    p.box((0, .077, 2.016), (.282, .075, .04), rubber, .009, bevel=.005)
    p.lens((0, .077, 2.037), .23, .038, marker, .006)
    rng = Random(84)
    for z, size in ((-1.61, .75), (-1.17, 1.1), (-.68, .89), (-.40, .58),
                    (.17, .91), (.65, .62), (1.03, .95), (1.51, 1.12)):
        _agave(p, rng.uniform(-.095, .095), z, size, greens, rng)
    p.finish("Station/Planted pedestrian refuge")


def motor_court(kit, grade):
    rubber = kit.mat("Station/Recycled rubber", "#282831", .78).name
    amber = kit.mat("Station/Reflective yellow rubber", "#eea835", .48).name
    metal = kit.mat("Station/Zinc ground anchors", "#737c80", .36, .66).name
    ivory = kit.mat("Station/Chalk white traffic paint", "#d6d4c3", .63, kind=39)
    gold = kit.mat("Station/Amber traffic paint", "#f2ac45", .61, kind=39)
    # The passage between the banks of stalls leads to the opening in the
    # existing pedestrian rail. Keep both flanking driveways unobstructed.
    yaw, pitch, rear, entry = .35, 2.49, 7.92, 12.46
    run = (entry - rear) * tan(yaw)
    p = Part(kit.collection, (0, grade, 0))
    for start, count in ((-7.49, 3), (2.56, 2)):
        for i in range(count + 1):
            x = start + pitch * i
            paint = gold if -.10 < x < 2.60 else ivory
            p.face(p.points([(x - .053, .003, rear), (x + run - .053, .003, entry),
                             (x + run + .053, .003, entry), (x + .053, .003, rear)]), paint.name)
            if i < count:
                u = x + pitch * .5 + tan(yaw) * .87
                stop = Part(kit.collection, (u, grade, rear + .87), yaw)
                _wheel_stop(stop, rubber, amber, metal)
                stop.finish("Station/Angled bay wheel stop")
    arrow = [(-1.62, 0), (-.39, .73), (-.67, .16), (1.62, .16),
             (1.62, -.16), (-.67, -.16), (-.39, -.73)]
    for x in (-4.42, 3.84, 9.93):
        p.face(p.points((x + u, .003, 14.62 + v) for u, v in arrow), ivory.name)
    p.finish("Station/Parking guides and one-way aisle")
    _island(kit, Part(kit.collection, (1.26, grade, 10.16), yaw), rubber)

    orange = kit.mat("Station/Traffic cone", "#e65525", .52).name
    tape = kit.mat("Station/Silver reflective tape", "#e1e4dc", .36, .13).name
    beacon = kit.mat("Station/Hazard lens", "#ffa33c", .37, emission=(1.21, .39, .035)).name
    for x, z, turn, lit in ((7.13, 9.96, .19, False), (6.93, 11.96, -.24, True)):
        cone = Part(kit.collection, (x, grade, z), turn)
        cone.box((0, .021, 0), (.36, .047, .36), rubber, .012, bevel=.009)
        cone.lathe((0, 0, 0), Y, [(.039, .157), (.068, .151), (.19, .123), (.258, .106),
                                  (.345, .085), (.41, .069), (.514, .044), (.514, .024), (.46, .024)],
                   [orange, orange, tape, orange, tape, orange, orange, rubber], 16, smooth=False)
        if lit:
            cone.lathe((0, .51, 0), Y, [(0, .034), (.028, .049), (.082, .043), (.094, .032)],
                       [rubber, beacon, orange], 10, smooth=False)
        cone.finish("Station/Cones reserving the service bay")


def _market_drain(kit, grade, steel):
    # Continue the inlet at (3.10, 9.30) along the porters' aisle.
    iron = kit.mat("Kowloon/Drain castings", "#5e524b", .56, .46).name
    dark = kit.mat("Kowloon/Drain recess", "#171b20", .83).name
    p = Part(kit.collection, (3.10, grade, 13.01))
    p.box((0, .001, 0), (.234, .006, 6.70), dark)
    for s in (-1, 1):
        p.box((s * .113, .006, 0), (.027, .016, 6.70), steel)
    for i in range(10):
        z = .67 * (i - 4.5)
        p.box((0, .008, z), (.208, .009, .65), iron)
        for j in range(10):
            p.box((0, .012, z + (j - 4.5) * .063), (.16, .004, .031), dark, .001)
    # Bolted chamber cover and inset lifting slots beside the channel.
    center = (1.45, 0, .95)
    p.lathe(center, Y, [(-.004, .51), (.01, .51), (.018, .487), (.018, .45),
                        (.009, .44), (.009, .425), (.017, .415)],
            [iron, steel, iron, dark, dark, steel], 40, smooth=False)
    for dx, dz in circle(8):
        p.bolt((center[0] + dx * .47, .018, center[2] + dz * .47), Y, .016, iron)
    for i in range(-4, 5):
        x = .081 * i
        p.box((center[0] + x, .018, center[2]), (.029, .006, 2 * (.38**2 - x*x)**.5), iron)
    for s in (-1, 1):
        p.box((center[0], .021, center[2] + s * .30), (.138, .005, .049), dark)
    p.finish("Kowloon/Market gutter and access cover")


def _stool(kit, pos, yaw, plastic):
    p = Part(kit.collection, pos, yaw)
    p.lathe((0, 0, 0), Y, [(.262, .172), (.298, .167), (.31, .15),
                           (.31, .03), (.306, .024), (.262, .024)], plastic, 20, smooth=False, loop=True)
    for x, z in circle(4):
        p.beam((x * .18, -.003, z * .18), (x * .128, .275, z * .128), .055, .046, plastic, .006)
        p.rod((x * .155, .116, z * .155), (-z * .155, .116, x * .155), .012, plastic, 6)
    p.finish("Kowloon/Stackable market stool")


def _lantern(p, pos, housing, globe, height):
    # Only the glass barrel emits. Both caps and the wire bail remain opaque.
    p.lathe(pos, Y, [(-.002, .052), (.032, .06), (.046, .048), (height - .022, .048),
                     (height - .016, .057), (height, .044)],
            [housing, housing, globe, housing, housing], 12, smooth=False)
    x, y, z = pos
    y += height
    p.pipe([(x - .051, y - .014, z), (x - .051, y + .042, z),
            (x + .051, y + .042, z), (x + .051, y - .014, z)], .004, housing, 6, .026, 3)


def _supper(kit, grade, steel, red, jade, bamboo):
    ivory = kit.mat("Kowloon/Rice bowls", "#e1ddd1", .24).name
    soy = kit.mat("Kowloon/Dark soy glaze", "#58281e", .33).name
    glow = kit.mat("Kowloon/Tea light", "#ffdba1", .48, emission=(2.17, 1.15, .38)).name
    p = Part(kit.collection, (6.71, grade, 13.23), -.31)
    for x in (-.24, .24):
        for d in (-1, 1):
            u = x + .024 * d
            p.rod((u, .009, d * .25), (u, .383, -d * .24), .019, steel, 8)
        p.rod((x - .056, .2, 0), (x + .056, .2, 0), .024, steel, 8)
    p.lathe((0, 0, 0), Y, [(.371, .41), (.403, .426), (.416, .414), (.416, .395), (.42, .383)],
            [jade, steel, steel, jade], 32, smooth=False)
    for s in (-1, 1):
        x, z = s * .20, s * .081
        p.lathe((x, .418, z), Y, [(0, .048), (.02, .051), (.049, .086),
                                  (.091, .103), (.093, .097), (.05, .078), (.03, .046)],
                [ivory, ivory, ivory, jade, ivory, ivory], 16)
        for dz in (-.008, .008):
            p.rod((x - .125, .514, z + .038 + dz), (x + .125, .514, z - .038 + dz), .0045, bamboo, 6)
    for x, colour in ((-.047, red), (.047, soy)):
        p.lathe((x, .419, -.25), Y, [(0, .036), (.099, .038), (.116, .02), (.149, .018)],
                [colour, colour, ivory], 12)
    _lantern(p, (-.057, .42, .064), steel, glow, .163)
    p.finish("Kowloon/Last bowls at the folding table")
    _stool(kit, (6.07, grade, 13.01), .34, red)
    _stool(kit, (7.12, grade, 13.78), -.27, jade)
    _stool(kit, (6.80, grade, 12.51), .16, red)


def _fruit_delivery(kit, grade, bamboo, jade, red):
    wood = kit.mat("Kowloon/Fruit skid", "#895332", .84).name
    fruit = [kit.mat("Kowloon/Citrus " + color, color, .53).name
             for color in ("#e49121", "#efb242", "#cf6227")]
    glow = kit.mat("Kowloon/Porter's work lamp", "#c2f2ff", .48, emission=(.58, 1.06, 1.22)).name
    p = Part(kit.collection, (.86, grade, 11.57), -.17)
    for x in (-.71, 0, .71):
        p.box((x, .041, 0), (.11, .086, .867), wood, .007)
    for i in range(-2, 3):
        p.box((0, .097, .178 * i), (1.58, .032, .145), bamboo, .005)
    rng = Random(139)
    for x, z, plastic in ((-.38, -.12, jade), (.36, .093, red)):
        p.box((x, .131, z), (.665, .041, .472), plastic, .009)
        for side in (-1, 1):
            for i in range(3):
                y = .16 + .087 * i
                p.box((x, y, z + side * .229), (.68, .046, .036), plastic, .004)
                p.box((x + side * .314, y, z), (.039, .048, .437), plastic, .005)
            for i in range(-3, 4):
                p.box((x + i * .102, .235, z + side * .217), (.025, .225, .041), plastic)
            for i in (-1, 0, 1):
                p.box((x + side * .309, .23, z + i * .112), (.036, .22, .023), plastic)
            p.box((x, .25, z + side * .24), (.199, .095, .022), bamboo, .007)
        if plastic == jade:
            _lantern(p, (x + .13, .151, z + .08), plastic, glow, .30)
            continue
        # Each layer rests in the gaps between the fruit below.
        p.box((x, .179, z), (.569, .064, .386), wood, .007)
        for layer in (0, 1, 2):
            for i in range(6 - layer):
                for j in range(4 - layer):
                    center = (x + (i - 2.5 + .5 * layer) * .096, .257 + .063 * layer,
                              z + (j - 1.5 + .5 * layer) * .099)
                    p.lathe(center, Y, [(-.047, .022), (-.017, .049), (.02, .048), (.045, .026)],
                            rng.choice(fruit), 8)
    p.finish("Kowloon/Return crates and late citrus delivery")
    _stool(kit, (2.26, grade, 12.62), .15, red)


def market(kit, grade):
    steel = kit.mat("Kowloon/Washed steel", "#8b9091", .42, .53).name
    jade = kit.mat("Kowloon/Jade plastic", "#238c80", .43).name
    red = kit.mat("Kowloon/Vermilion plastic", "#cb3e2d", .45).name
    bamboo = kit.mat("Kowloon/Bamboo", "#c79459", .71).name
    paint = kit.mat("Kowloon/Loading pitch paint", "#e4a03c", .68, kind=39)
    # Open corners leave the wet floor continuous down the middle of the lane.
    for x0, x1, z0, z1 in ((-3.28, 2.53, 10.07, 13.36), (5.46, 8.81, 11.46, 14.62)):
        for x in (x0, x1):
            for z in (z0, z1):
                u = x + (.71 if x == x0 else -.71)
                v = z + (.91 if z == z0 else -.91)
                surface(kit, "Kowloon/Pitch corner", min(x, u), max(x, u), z - .045, z + .045, grade + .003, paint)
                start = z + (.045 if z == z0 else -.045)
                surface(kit, "Kowloon/Pitch return", x - .045, x + .045, min(start, v), max(start, v),
                        grade + .003, paint)
    _market_drain(kit, grade, steel)
    _fruit_delivery(kit, grade, bamboo, jade, red)
    _supper(kit, grade, steel, red, jade, bamboo)

