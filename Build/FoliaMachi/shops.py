"""Street-facing retail fittings in the pinned town sets, Y-up metres."""

from math import pi

from fixtures import _lathe, _wall_light
from fabrication import Part, Y, label
import retail


def _light(kit, name, x, y, z, width, depth, mat):
    """Only the underside of a recessed fixture contributes emitter area."""
    w, d = width * .5, depth * .5
    kit.mesh(name, [(x - w, y, z - d), (x + w, y, z - d),
                    (x + w, y, z + d), (x - w, y, z + d)], [(0, 1, 2, 3)], mat)


def _cooler_header(kit, enamel, zinc, case):
    # Five kick-out grilles align with the existing 720 mm mullion pitch.
    p = Part(kit.collection, origin=(-3.12, 2.10, -4.58))
    for bay in range(5):
        x = (bay-2)*.72
        p.box((x, 0, .006), (.714, .213, .016), enamel.name, .008, bevel=.003)
        p.box((x, .023, .015), (.676, .112, .008), zinc.name, .006, bevel=.002)
        p.box((x-.053, .023, .020), (.547, .096, .003), case.name, .006)
        for offset in (-.138, .132):
            for row in range(5):
                p.box((x+offset-.051, .057-.017*row, .024), (.253, .007, .014),
                      zinc.name, .002, bevel=.0015)
        p.box((x+.272, .019, .023), (.094, .048, .014), case.name, .006, bevel=.002)
        label(p, ("03", "04", "04", "05", "03")[bay], (x+.271, .020, .0306), .053, .028, "Aquamarine")
        p.box((x, -.075, .018), (.685, .038, .009), case.name, .002)
        if bay in (1, 3):
            label(p, "COLD", (x, -.075, .0234), .152, .026, "Linen")
        for dx in (-.340,.340):
            p.bolt((x+dx, .084, .014), (0,0,1), .006, zinc.name)
    p.box((0, -.102, .009), (3.62, .017, .023), zinc.name)
    p.finish("Cooler • intake slats, thermometers and sill")
    p = Part(kit.collection, origin=(-3.12, 2.21, -5.2))
    # A clipped raceway on the return, with a printed aisle marker on each
    # side. Leave the header unobstructed for servicing from the shop floor.
    p.box((.17, .258, .019), (4.4, .041, .038), "Salt", .007, bevel=.004)
    for k in range(9):
        p.box((-1.89+.51*k, .258, .023), (.026, .083, .044), zinc.name, .004)
    for x, color, text in [(-.97,"Dye","お茶"),(.92,"Indigo","冷蔵")]:
        p.box((x, .119, .006), (.438, .193, .009), "Pulp", .003)
        p.box((x, .119, .011), (.413, .165, .004), color)
        p.box((x-.137, .119, .014), (.051, .16, .002), "Linen")
        label(p, text, (x+.042, .119, .014), .196, .084, "Linen")
        for s in (-1,1):
            p.rod((x+s*.154, .214, .012), (x+s*.154, .214, .020), .008, zinc.name, 10)
    p.finish("Cooler • overhead raceway and aisle marks")


def _checkout(kit, case, aluminium):
    # This reader faces the customer across the counter. Keep the scanner
    # path clear between the reader and the back of the coffee machine.
    lcd = kit.mat("Checkout/blue glass", "143341", .28, emission=(.011, .044, .068))
    ink = kit.mat("Checkout/total", "bce3de", .36, emission=(.66, .96, .98))
    confirm = kit.mat("Checkout/status", "e49437", .33, emission=(1.9, .74, .17))
    p = Part(kit.collection, origin=(-.29, 1.09, -1.276))
    p.lathe((0, 0, 0), Y, [(0, .063), (.006, .063), (.012, .059), (.015, .047)], case.name, 36)
    p.lathe((0, .015, 0), Y, [(0, .027), (.015, .023), (.143, .017), (.198, .017)], aluminium.name, 24)
    p.pipe([(.016, .189, 0), (.032, .164, 0), (.027, .071, 0), (.043, .043, -.032),
            (.062, .016, -.068), (.079, .005, -.097)], .0036, case.name, 10)
    p.rod((-.052, .191, .001), (.052, .191, .001), .021, case.name, 24)
    p.box((0, .221, .027), (.151, .155, .034), case.name, .012, bevel=.005)
    p.box((0, .224, .044), (.135, .131, .003), aluminium.name, .006)
    p.box((0, .224, .046), (.129, .125, .003), case.name, .006)
    for i in range(12):
        p.box(((i-5.5)*.0083, .163, .0093), (.003, .014, .0024), aluminium.name)
    def segment(x, y, w, h, depth, shade):
        strip = p.points((x+u*w, y+v*h, depth) for u,v in ((-.5,-.5),(.5,-.5),(.5,.5),(-.5,.5)))
        p.face(strip, shade.name)
    segment(0, .224, .12, .116, .0477, lcd)
    segment(0, .216, .10, .002, .0482, ink)
    segment(-.021, .196, .058, .009, .0482, confirm)
    segment(.033, .196, .029, .004, .0482, ink)
    label(p, "¥480", (0, .246, .0482), .104, .031, ink.name)
    p.finish("Checkout • swivel terminal and sales total")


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
    products = Part(kit.collection, yaw=pi / 2)
    for row, top in enumerate((.352, .718, 1.083)):
        kit.box("Chiller/shelf", (.496, top - .022, -1.751), (.307, .044, 1.304), zinc)
        kit.box("Chiller/ticket rail", (.653, top - .021, -1.751), (.021, .065, 1.312), carbon)
        _light(kit, "Chiller/recessed strip", .623, top + .318, -1.751, .044, 1.26, ice)
        for k in range(10):
            z = -2.312 + k * .124
            if (k, row) in ((4, 0), (8, 1), (2, 2)):
                continue
            if row == 2:
                retail.drink(products, (-z,top,.567), (3,5,6,7)[k//3], .275 if k < 6 else .24, .043)
            else:
                retail.carton(products, (-z,top,.564), row+k//3, .221 if k<5 else .261, .106)
        for k in range(5):
            retail.price(products, (2.216-.237*k,top-.019,.665), 105+40*row+7*k, "Aka")
    products.finish("Chiller • gable cartons, chilled bottles and label channels")
    _cooler_header(kit, teal, zinc, carbon)
    _checkout(kit, carbon, zinc)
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
    kit.box("Bookshop/base panel", (-3.055, .284, .331), (2.756, .227, .017), zinc, .011)
    for k in range(4):
        kit.box("Bookshop/vent", (-3.055, .222+.043*k, .342), (2.673, .019, .009), carbon, .004)
    for x in (-4.397,-3.504,-2.613,-1.72):
        kit.box("Bookshop/upright",(x,.67,.327),(.033,.635,.018),zinc,.005)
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
        for y, radius, mat in ((3.923, .049, zinc), (6.441, .026, carbon), (7.24, .043, zinc)):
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
    kit.box("Canopy/rolled sill", (3.65, 4.277, -1.374), (4.63, .038, .134), silver, .008, 1)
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
        kit.box("Parking/wheel stop", (x, .068, -1.816), (1.476, .136, .195), black, .029, 3)
        for side in (-1, 1):
            kit.box("Parking/reflective block", (x + side * .526, .068, -1.816), (.168, .138, .201),
                    porcelain if i == 0 else safety, .026, 3)
            kit.rod("Parking/anchor socket", (x+side*.305, .132, -1.816),
                    (x+side*.305, .14, -1.816), .031, silver, sides=18)
            kit.rod("Parking/hex anchor", (x+side*.305, .139, -1.816),
                    (x+side*.305, .146, -1.816), .017, marine, sides=6)


def kowloon(kit):
    lacquer = kit.mat("Market/oxblood", "#8d2630", .34, .12, kind=13)
    bamboo = kit.mat("Market/bamboo", "#cb9650", .59)
    brass = kit.mat("Market/brass", "#cd9960", .29, .78)
    teal = kit.mat("Market/bottle green", "#1d5a4e", .37, .17, kind=13)
    indigo = kit.mat("Market/blue enamel", "#223e59", .3, .12, kind=13)
    iron = kit.mat("Market/iron", "#25343a", .58, .53)
    bowl = kit.mat("Market/glazed ceramic", "#faebd4", .27)
    linen = kit.mat("Market/canvas", "#ebcdaf", .72)
    opal = kit.mat("Market/opal", "#ffdeb0", .36, emission=(5.4, 2.73, .761))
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
               [(1.721, .154), (1.763, .158), (1.887, .093), (1.939, .036)], brass, 36, capped=False)
        _lathe(kit, "Bar/opal insert", x, -2.175, [(1.675, .092), (1.731, .147)], opal, 32)
    for x in (1.67, 2.054):
        kit.rod("Bar/font post", (x, 1.05, -2.971), (x, 1.479, -2.971), .036, brass, 8)
    kit.rod("Bar/tap head", (1.578, 1.459, -2.971), (2.146, 1.459, -2.971), .058, brass, 10)
    for x in (1.73, 1.861, 1.99):
        kit.rod("Bar/pull", (x, 1.427, -2.93), (x, 1.615, -2.855), .024, lacquer, 8)
    for i in range(15):
        kit.box("Bar/ribbed oak", (.297 + i * .186, .566, -2.828), (.162, .736, .044), bamboo, .009, 1)
    kit.box("Bar/toe beam", (1.596, .351, -1.586), (3.409, .109, .155), brass, .013, 1)
