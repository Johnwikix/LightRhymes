"""Street-facing retail fittings in the pinned town sets, Y-up metres."""

from math import pi, sin

from fixtures import _lathe, _wall_light


def _light(kit, name, x, y, z, width, depth, mat):
    """Only the underside of a recessed fixture contributes emitter area."""
    w, d = width * .5, depth * .5
    kit.mesh(name, [(x - w, y, z - d), (x + w, y, z - d),
                    (x + w, y, z + d), (x - w, y, z + d)], [(0, 1, 2, 3)], mat)


def _bottle(kit, x, y, z, h, coat, label, cap):
    r = h * .178
    _lathe(kit, "Drink/shoulder and neck", x, z,
           [(y, r * .94), (y + h * .68, r), (y + h * .79, r * .48), (y + h, r * .48)],
           coat, sides=8)
    _lathe(kit, "Drink/paper band", x, z, [(y + h * .18, r * 1.015), (y + h * .51, r * 1.015)],
           label, sides=8, capped=False)
    kit.rod("Drink/cap", (x, y + h * .927, z), (x, y + h * 1.01, z), r * .576, cap, 8)


def konbini(kit):
    cedar = kit.mat("Store/cedar", "#a2633e", .52)
    carbon = kit.mat("Store/charcoal", "#192633", .51)
    zinc = kit.mat("Store/anodised frame", "#7f9faa", .32, .78)
    teal = kit.mat("Store/mint enamel", "#138786", .29, .21, kind=13)
    vermilion = kit.mat("Store/lacquer red", "#d8393f", .34, .14, kind=13)
    cream = kit.mat("Store/paper", "#fff4ce", .67)
    lemon = kit.mat("Store/citrus", "#ebb137", .48)
    amber = kit.mat("Store/amber diffuser", "#ffb875", .36, emission=(4.8, 2.7, .82))
    ice = kit.mat("Store/service light", "#abe2ff", .4, emission=(1.96, 3.7, 4.3))
    # The checkout at x=.18 and automatic door at z=.35 leave a narrow
    # display bay. Keep the end nearest the door open to the retail floor.
    kit.box("Chiller/kick", (.484, .26, -1.751), (.346, .20, 1.395), carbon)
    kit.box("Chiller/back", (.316, .895, -1.751), (.063, 1.243, 1.39), teal)
    for z in (-2.425, -1.077):
        kit.box("Chiller/end", (.477, .852, z), (.369, 1.188, .042), teal, .009, 1)
    kit.box("Chiller/hood", (.476, 1.524, -1.751), (.386, .163, 1.397), zinc, .026)
    _wall_light(kit, "Chiller/header", (.670, 1.524, -1.306), (.404, .086), carbon, ice, right=True)
    kit.box("Chiller/header insert", (.672, 1.524, -1.98), (.011, .125, .885), teal)
    wraps = (lemon, vermilion, teal, cedar)
    for row, top in enumerate((.352, .718, 1.083)):
        kit.box("Chiller/shelf", (.496, top - .022, -1.751), (.307, .044, 1.304), zinc)
        kit.box("Chiller/ticket rail", (.653, top - .021, -1.751), (.021, .065, 1.312), carbon)
        _light(kit, "Chiller/recessed strip", .623, top + .318, -1.751, .044, 1.26, ice)
        for k in range(10):
            z = -2.312 + k * .124
            if (k, row) in ((4, 0), (8, 1), (2, 2)):
                continue
            body = wraps[(k // 3 + row) % 4]
            if row == 2:
                _bottle(kit, .532, top, z, .275 if k < 6 else .24, body, cream, vermilion)
            else:
                h = .221 if k < 5 else .261
                kit.box("Chiller/carton", (.524, top + h / 2, z), (.157, h, .112), body)
                kit.box("Chiller/carton label", (.604, top + .138, z), (.006, .067, .10), cream)
    # The visible checkout end is a slatted cabinet. Leave the full sweep
    # of both sliding doors clear, including the return behind the right jamb.
    for i in range(6):
        kit.box("Checkout/cedar panel", (-.332 + i * .092, .629, -1.006), (.082, .884, .033), cedar)
    kit.box("Checkout/corner cap", (-.1, 1.104, -1.003), (.572, .079, .072), teal, .013, 1)
    _light(kit, "Checkout/under counter", -.097, 1.057, -.966, .485, .053, amber)
    # Stagger the stacks of baskets inside the corner, beside the entrance.
    for level in range(6):
        y = .162 + level * .071
        kit.box("Entry/basket", (.498, y + .074, -.509), (.316, .147, .43), teal, .018, 1)
        kit.box("Entry/lip", (.498, y + .152, -.509), (.344, .027, .452), cream if level == 5 else carbon)
    kit.box("Entry/top recess", (.498, .684, -.509), (.288, .012, .39), carbon)
    for x in (.367, .629):
        kit.rod("Entry/basket bail", (x, .68, -.694), (x, .744, -.517), .014, carbon, 6)
        kit.rod("Entry/basket bail", (x, .744, -.517), (x, .68, -.326), .014, carbon, 6)
    # A shadow line and a row of low slats on the magazine rack facing the road.
    kit.box("Bookshop/foot", (-3.055, .301, .309), (2.789, .24, .036), carbon)
    for k in range(19):
        x = -4.357 + k * .144
        kit.box("Bookshop/slat", (x, .684, .302), (.125, .574, .026), cedar if k % 3 else teal)
    kit.box("Bookshop/drip", (-3.052, .981, .304), (2.815, .043, .041), zinc)
    for group in range(3):
        x = -4.055 + group * 1.063
        kit.box("Bookshop/light trough", (x, 2.135, .196), (.996, .103, .147), teal)
        _light(kit, "Bookshop/cove", x, 2.081, .198, .912, .111, amber)
        for side in (-1, 1):
            kit.rod("Bookshop/hanger", (x + side * .34, 2.14, .17),
                    (x + side * .34, 3.177, .17), .015, carbon, 6)

    # A rain trough and a boarded entrance apron break up the plain sill.
    for k in range(13):
        kit.box("Entry/mat rib", (-1.25 + k*.142, .137, .871), (.094, .013, .646), carbon)
    for k in range(4):
        kit.box("Entry/tactile block", (-.835 + k*.291, .132, 1.467), (.278, .023, .282), lemon, .005, 1)
        for step in range(3):
            kit.box("Entry/guide", (-.918 + k*.291 + step*.083, .15, 1.467), (.032, .016, .227), cedar)

    # A projecting rim outlines the spectrum housing and the raised logo
    # cap. Stay outside the three runtime display faces, including in profile.
    corners = ((-3.04517, .50422), (.95422, -3.49517), (-4.50905, -4.95905))
    for a, b in zip(corners, corners[1:] + corners[:1]):
        for y, radius, mat in ((3.923, .049, zinc), (6.449, .038, carbon), (7.24, .043, zinc)):
            kit.rod("Tower/folded edge", (a[0], y, a[1]), (b[0], y, b[1]), radius, mat, 8)
        kit.rod("Tower/end post", (a[0], 3.904, a[1]), (a[0], 7.24, a[1]), .041, zinc, 8)
    # Support the front of the tower above the roof on a recessed steel truss.
    for k in range(7):
        x, z = -2.917 + .598 * k, .073 - .598 * k
        kit.box("Tower/stanchion", (x, 3.67, z), (.107, .495, .107), zinc)
        if k:
            kit.rod("Tower/lattice", (x - .598, 3.442, z + .598), (x, 3.89, z), .039, zinc, 6)
        if k % 2:
            _light(kit, "Tower/fascia wash", x - .087, 3.876, z + .242, .313, .235, ice)


def station(kit):
    marine = kit.mat("Station/marine steel", "#164362", .37, .49)
    silver = kit.mat("Station/satin trim", "#b3c7ce", .32, .75)
    porcelain = kit.mat("Station/porcelain enamel", "#e2e2da", .34, .21, kind=13)
    black = kit.mat("Station/recesses", "#202635", .52, .15)
    scarlet = kit.mat("Station/red enamel", "#d63b28", .28, .24, kind=13)
    safety = kit.mat("Station/safety paint", "#e1a338", .62)
    cool = kit.mat("Station/ice header", "#bdedff", .37, emission=(.49, 1.28, 1.82))
    amber = kit.mat("Station/warm header", "#ffd596", .41, emission=(2.11, 1.03, .24))
    # A deep fascia, notched in behind the live meter, returns around the corner.
    kit.box("Canopy/visor", (3.65, 5.254, -1.406), (4.644, .079, .314), marine, .019, 1)
    kit.box("Canopy/rolled sill", (3.65, 4.299, -1.333), (4.63, .069, .217), silver, .013, 1)
    for s in (-1, 1):
        x = 3.65 + s * 2.294
        kit.box("Canopy/end cap", (x, 4.761, -1.41), (.069, .98, .258), marine, .016, 1)
        kit.box("Canopy/edge beam", (x, 4.293, -3.5), (.121, .103, 4.125), silver, .012, 1)
        _wall_light(kit, "Canopy/corner", (x, 4.758, -1.28), (.027, .841), marine, cool)
    for x in (1.68, 3.65, 5.62):
        kit.rod("Canopy/raking stay", (x, 5.162, -1.463), (x, 4.311, -2.252), .058, marine, 8)
    for z in (-2.1, -4.9):
        kit.box("Canopy/truss", (3.65, 3.749, z), (4.373, .196, .15), marine, .015, 1)
        kit.box("Canopy/soffit", (3.65, 3.665, z), (4.372, .045, .24), silver)
        for s in (-1, 1):
            x = 3.65 + 1.6 * s
            # Haunches between the columns and the roof beams.
            kit.rod("Canopy/diagonal stay", (x, 3.037, z), (x - s * .785, 3.673, z), .091, silver, 8)
            kit.box("Canopy/column head", (x, 3.167, z), (.423, .197, .419), marine, .028)
            for y in (.541, 1.396, 1.912):
                kit.box("Canopy/sleeve", (x, y, z), (.389, .062, .39), silver, .016, 1)
            for side in (-1, 1):
                kit.box("Canopy/reveal", (x + side * .145, 2.49, z + .16), (.038, 1.105, .036), marine)
            for k in range(3):
                kit.box("Canopy/guard stripe", (x, .171 + k * .126, z), (.514, .063, .511), black, .014, 1)

    stencils = (
        [(-.016, 0, .068, .326), (-.068, .116, .091, .051), (0, -.135, .21, .051)],
        [(0, y, .217, .05) for y in (-.137, 0, .137)] + [(.083, .07, .051, .135), (-.083, -.07, .051, .135)],
    )
    for i, x in enumerate((3.05, 4.25)):
        # Hanging grade indicators use a physical stencil face and steel yoke.
        kit.box("Pump/grade cassette", (x, 3.181, -2.083), (.807, .559, .161), marine, .038)
        for s in (-1, 1):
            kit.rod("Pump/hanger", (x + s * .295, 3.4, -2.09), (x + s * .295, 3.661, -2.09), .019, silver, 6)
        _wall_light(kit, "Pump/grade panel", (x, 3.181, -2.002), (.705, .434), black, amber if i == 0 else cool)
        for a, b, w, h in stencils[i]:
            kit.box("Pump/stencil", (x + a, 3.181 + b, -1.955), (w, h, .016), black)
        for z in (-2.75, -4.35):
            kit.box("Pump/visor", (x, 1.508, z + .214), (.563, .057, .148), marine, .011, 1)
            for side in (-1, 1):
                kit.box("Pump/meter trim", (x + side * .196, 1.31, z + .192), (.052, .238, .031), black)
            for k in range(3):
                kit.box("Pump/grade selector", (x + (k - 1) * .151, .824, z + .192),
                        (.127, .119, .035), (safety, scarlet, marine)[k], .01, 1)
    for x in (1.36, 5.82):
        kit.box("Forecourt/edge marking", (x, .102, -2.755), (.064, .004, 5.86), safety)
    for i in range(3):
        x = -4.75 + i * 1.9
        kit.box("Parking/wheel stop", (x, .105, -2.048), (1.316, .164, .195), black, .039, 1)
        for side in (-1, 1):
            kit.box("Parking/reflective block", (x + side * .428, .107, -2.048), (.193, .168, .201),
                    porcelain if i == 0 else safety, .024, 1)


def kowloon(kit):
    lacquer = kit.mat("Market/oxblood", "#8d2630", .34, .12, kind=13)
    celery = kit.mat("Market/vegetable skin", "#879830", .58)
    bamboo = kit.mat("Market/bamboo", "#cb9650", .59)
    brass = kit.mat("Market/brass", "#cd9960", .29, .78)
    teal = kit.mat("Market/bottle green", "#1d5a4e", .37, .17, kind=13)
    indigo = kit.mat("Market/blue enamel", "#223e59", .3, .12, kind=13)
    iron = kit.mat("Market/iron", "#25343a", .58, .53)
    bowl = kit.mat("Market/glazed ceramic", "#faebd4", .27)
    linen = kit.mat("Market/canvas", "#ebcdaf", .72)
    ruby = kit.mat("Market/red canvas", "#b32a42", .67)
    opal = kit.mat("Market/opal", "#ffdeb0", .36, emission=(5.4, 2.73, .761))
    silk = kit.mat("Market/red silk", "#ff6833", .55, emission=(2.3, .322, .059))
    # The left walk-ups have shallow openings above the gutter, not deep
    # rooms. Set out the dispensary merchandise on thin, glazed ledges.
    pane = kit.mat("Market/display glass", "#c3dfdb", .08, kind=1)
    for row in range(4):
        y = .501 + .429 * row
        kit.box("Dispensary/ledge", (-3.456, y, .571), (.215, .042, 1.123), iron)
        for slot in range(7):
            z = .102 + slot * .157
            h = .251 - .038 * ((row + slot // 2) % 3)
            kit.box("Dispensary/pack", (-3.454, y + .021 + h/2, z), (.129, h, .133),
                    (linen, teal, lacquer, indigo)[(slot // 2 + row) % 4])
            kit.box("Dispensary/label", (-3.387, y + .116, z), (.007, .055, .096), bowl)
    for z in (.021, .566, 1.122):
        kit.box("Dispensary/frame", (-3.344, 1.376, z), (.046, 1.85, .037), brass)
    kit.box("Dispensary/glass", (-3.32, 1.376, .57), (.014, 1.832, 1.103), pane)
    for k in range(3):
        z = 1.687 + .421 * k
        kit.box("Shop under shutter/box", (-3.022, .253, z), (.286, .393, .373), bamboo, .017, 1)
        kit.box("Shop under shutter/tape", (-3.022, .253, z), (.295, .398, .062), linen)
    for z in (1.457, 2.739):
        kit.box("Shop under shutter/guide rail", (-3.12, 1.279, z), (.093, 2.502, .059), iron)
    kit.box("Shop under shutter/bottom rail", (-3.124, .946, 2.096), (.103, .086, 1.315), brass)
    for k in range(5):
        kit.box("Cafe/venetian blind", (-.96, 2.311 - k*.093, -1.936), (1.085, .043, .104), bamboo)
    # Place a run of fittings between the glass at z=-1.62 and the
    # counter at -2.85. The far shelves are occluded from the high angle.
    kit.box("Bar/baffle", (1.603, 2.174, -2.176), (3.201, .104, .295), iron, .022, 1)
    for x in (.331, 2.871):
        kit.rod("Bar/beam hanger", (x, 2.178, -2.17), (x, 2.91, -2.17), .021, brass, 6)
    for x in (.521, 1.601, 2.681):
        kit.rod("Bar/pendant", (x, 1.928, -2.175), (x, 2.141, -2.175), .024, brass, 8)
        _lathe(kit, "Bar/brass pendant", x, -2.175,
               [(1.721, .154), (1.763, .158), (1.887, .093), (1.939, .036)], brass, 12, capped=False)
        _lathe(kit, "Bar/opal insert", x, -2.175, [(1.675, .092), (1.731, .147)], opal, 12)
    # The bottles and tap bridge break the silhouette against the lit bar.
    for k, x in enumerate((.337, .482, .632, 1.182, 1.333, 2.341, 2.494, 2.67, 2.816)):
        _bottle(kit, x, 1.05, -3.004, (.257, .28, .322)[k % 3], (teal, indigo, lacquer)[k % 3], linen, brass)
    for x in (1.67, 2.054):
        kit.rod("Bar/font post", (x, 1.05, -2.971), (x, 1.479, -2.971), .036, brass, 8)
    kit.rod("Bar/tap head", (1.578, 1.459, -2.971), (2.146, 1.459, -2.971), .058, brass, 10)
    for x in (1.73, 1.861, 1.99):
        kit.rod("Bar/pull", (x, 1.427, -2.93), (x, 1.615, -2.855), .024, lacquer, 8)
    for i in range(15):
        kit.box("Bar/ribbed oak", (.297 + i * .186, .566, -2.828), (.162, .736, .044), bamboo, .009, 1)
    kit.box("Bar/toe beam", (1.596, .351, -1.586), (3.409, .109, .155), brass, .013, 1)
    # Suspended paper lanterns, each hung from a rigid cantilever.
    for x, z, top in ((.054, -1.087, 2.481), (3.286, -1.087, 2.481),
                      (4.027, 3.038, 1.903), (5.942, 3.038, 1.903)):
        kit.rod("Lantern/bracket", (x, top + .065, z - .412), (x, top + .065, z), .027, iron, 8)
        kit.rod("Lantern/finial", (x, top - .015, z), (x, top + .077, z), .063, iron, 8)
        _lathe(kit, "Lantern/silk shade", x, z,
               [(top + y, r) for y, r in ((-.424, .095), (-.38, .157), (-.31, .185),
                                          (-.114, .185), (-.044, .157), (0, .095))], silk, 12, capped=False)
        for y, r in ((-.404, .133), (-.324, .183), (-.223, .189), (-.122, .189), (-.02, .132)):
            _lathe(kit, "Lantern/hoop", x, z, [(top + y - .009, r), (top + y + .009, r)],
                   lacquer, 12, capped=False)
        kit.rod("Lantern/ring", (x, top - .46, z), (x, top - .417, z), .098, iron, 10)
        kit.rod("Lantern/tassel", (x, top - .584, z), (x, top - .457, z), .024, ruby, 6)

    # Scalloped valance sewn to the end of the original eight fabric panels.
    for i in range(8):
        points = []
        for k in range(7):
            x = 3.95 + (i + k / 6) * 2.05 / 8
            low = 1.868 - .082 * sin(k * pi / 6)
            points.extend([(x, 1.986, 3.012), (x, low, 3.031 + .018 * sin(k * pi / 3))])
        kit.mesh("Food stall/scallop", points, [(j, j + 1, j + 3, j + 2) for j in range(0, 12, 2)],
                 linen if i % 2 else ruby)
    for i in range(7):
        _bottle(kit, 4.337 + .195 * i, 1.58, 1.475, .25 if i % 2 else .281, teal, linen, lacquer)
    for x, z in ((4.624, 3.263), (5.078, 3.146), (4.902, 3.515)):
        _lathe(kit, "Food stall/noodle bowl", x, z,
               [(.74, .049), (.762, .071), (.842, .118), (.851, .109), (.771, .064)], bowl, 12, capped=False)
        kit.rod("Food stall/broth", (x, .807, z), (x, .818, z), .091, bamboo, 12)
        for dx in (-.015, .015):
            kit.rod("Food stall/chopstick", (x + dx - .066, .861, z - .137),
                    (x + dx + .066, .861, z + .137), .007, lacquer, 5)
    # A pair of vented crates rests on the original handcart bed.
    for a, x in enumerate((3.012, 3.483)):
        wood = bamboo if a else teal
        kit.box("Cart/crate bottom", (x, .634, 3.549), (.444, .048, .46), wood)
        for side in (-1, 1):
            kit.box("Cart/end", (x + side * .204, .795, 3.55), (.036, .346, .45), wood)
            for level in range(3):
                kit.box("Cart/slat", (x, .697 + level * .116, 3.55 + side * .221), (.422, .079, .021), wood)
        for k in range(6):
            u = x - .116 + .116 * (k % 3)
            _lathe(kit, "Cart/produce", u, 3.455 + .177 * (k // 3),
                   [(.651, .05), (.911, .057), (1.011 - (k % 2) * .053, .075), (1.051, .037)],
                   celery if (k + a) % 3 else bamboo, 7)
