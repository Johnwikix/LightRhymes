"""Near-field furnishings for the three Machi streets, in Y-up metres."""

from math import cos, sin, tau

from wide_streets import surface


def _delivery_van(kit, x, ground, z, paint, trim):
    """Cab-over van. The rear tyres stop just short of the concrete blocks."""
    rubber = kit.mat("Van/Tyre", "#20262a", .82)
    glass = kit.mat("Van/Laminated glazing", "#80aebd", .083, kind=1)
    alloy = kit.mat("Van/Wheel trim", "#b2b9b9", .29, .79)
    lens = kit.mat("Van/Unlit headlight", "#c1c8bc", .23, .24)
    tail = kit.mat("Van/Tail reflector", "#ad251c", .23, .15, kind=13)
    honey = kit.mat("Van/Indicator", "#f4962e", .26, kind=13)
    cloth = kit.mat("Van/Jersey", "#334553", .76)

    def point(u, y, d):
        return x - u, ground + y, z - d

    def part(name, u, y, d, width, height, depth, material, radius=0):
        kit.box("Van/" + name, point(u, y, d), (width, height, depth), material, radius, 1)

    def shell(name, rows, material):
        verts = []
        faces = []
        for y, w, rear, front, cut in rows:
            start = len(verts)
            for u, d in [(-w+cut, rear), (w-cut, rear), (w, rear+cut), (w, front-cut),
                         (w-cut, front), (-w+cut, front), (-w, front-cut), (-w, rear+cut)]:
                verts.append(point(u, y, d))
            if start:
                for i in range(8):
                    a, b = start + i, start + (i+1) % 8
                    faces.append((a-8, a, b, b-8))
        faces.extend([tuple(range(8)), tuple(range(start+7, start-1, -1))])
        kit.mesh("Van/" + name, verts, faces, material)

    shell("Stamping", [(.186,.489,-1.108,1.122,.117), (.267,.531,-1.141,1.151,.09),
                       (.684,.551,-1.157,1.141,.108), (.794,.539,-1.148,1.098,.105)], paint)
    shell("Crowned roof", [(1.279,.521,-1.134,.889,.138), (1.323,.521,-1.134,.889,.138),
                           (1.373,.473,-1.113,.854,.145), (1.396,.398,-1.073,.816,.121)], paint)
    for u in (-.31, -.155, 0, .155, .31):
        part("Pressed rib", u, 1.397, -.22, .027, .016, 1.48, paint)
    # The cabin, windscreen and rear loading doors share the same roof rake.
    for side in (-1, 1):
        bottom, top = (1.083, .879) if side == 1 else (-1.136, -1.112)
        pane = [(u*side, h, d) for u,h,d in ((-.452,.782,bottom),(.452,.782,bottom),
                                             (.417,1.293,top),(-.417,1.293,top))]
        verts = [point(u, h, d + depth * side) for depth in (-.011, .009) for u,h,d in pane]
        faces = [(3,2,1,0), (4,5,6,7), (0,1,5,4), (1,2,6,5), (2,3,7,6), (3,0,4,7)]
        kit.mesh("Van/Screen", verts, faces, glass)
        for direction in (-1,1):
            kit.rod("Van/Pillar", point(.472*direction,.785,bottom-side*.044),
                    point(.443*direction,1.32,top-side*.042), .071, paint, 8)
        part("Bumper", 0, .304, side*1.143, 1.015, .141, .117, rubber, .029)
        part("Plate", 0, .431, side*1.169, .261, .114, .034, honey, .007)
        part("Headlamp", side*.345, .591, 1.145, .197, .121, .03, lens, .012)
        part("Tail housing", side*.396, .586, -1.149, .146, .314, .042, rubber, .018)
        for i, mat in enumerate((tail, lens, honey)):
            part("Tail lens", side*.396, .491+i*.098, -1.173, .108, .079, .017, mat, .006)
        # The windscreen leans back at the A pillar. Match its outline.
        window = [point(side*u, h, d) for u in (.497, .514)
                  for h,d in ((.79,.164), (1.284,.164), (1.284,.834), (.79,1.037))]
        kit.mesh("Van/Side window", window, faces if side > 0 else [f[::-1] for f in faces], glass)
        part("Door pillar", side*.51, 1.034, .138, .088, .498, .075, rubber)
        part("Cargo moulding", side*.495, 1.034, -.467, .1, .498, 1.162, paint, .028)
        part("Door stamp", side*.547, 1.054, -.437, .013, .317, .956, trim, .005)
        part("Recessed panel", side*.552, 1.054, -.437, .012, .29, .921, paint)
        part("Door pull", side*.552, .739, .234, .024, .047, .129, rubber)
        part("Waist stripe", side*.549, .628, 0, .016, .097, 2.071, trim)
        for d in (-.993, .126, .867):
            part("Door seam", side*.558, .552, d, .012, .461, .014, rubber)
        part("Rain lip", side*.538, 1.292, -.122, .037, .032, 1.861, alloy)
        part("Mirror stem", side*.588, .887, .826, .16, .03, .038, rubber)
        part("Mirror", side*.656, .934, .826, .096, .14, .066, rubber, .017)
        part("Seat", side*.243, .932, .23, .384, .291, .118, cloth, .032)
        part("Headrest", side*.243, 1.112, .236, .206, .132, .088, cloth, .027)
        part("Rack rail", side*.392, 1.449, -.257, .039, .059, 1.287, alloy)
        for d in (-.787, .336):
            part("Roof foot", side*.392, 1.394, d, .068, .119, .094, rubber)
            if side > 0:
                part("Roof bar", 0, 1.473, d, .884, .057, .058, rubber)
        for d in (-.77, .72):
            def axle(u):
                return point(side*u, .214, d)
            kit.rod("Van/Tyre", axle(.414), axle(.568), .214, rubber, 14)
            kit.rod("Van/Alloy", axle(.567), axle(.581), .137, alloy, 12)
            kit.rod("Van/Hub", axle(.58), axle(.589), .082, rubber, 10)
            for k in range(8):
                a = k * tau / 8
                kit.rod("Van/Arch", point(side*.54, .222 + .24*sin(a/2), d + .24*cos(a/2)),
                        point(side*.54, .222 + .24*sin(a/2+tau/16), d + .24*cos(a/2+tau/16)), .023, rubber, 5)
    part("Tailgate divider", 0, .845, -1.142, .032, .89, .057, paint)
    part("Rear sash", 0, .792, -1.154, .894, .046, .043, alloy)
    part("Tailgate latch", 0, .639, -1.162, .176, .064, .039, rubber)
    part("Air intake", 0, .568, 1.145, .44, .13, .025, rubber)
    part("Grille bar", 0, .576, 1.162, .42, .024, .014, alloy)


def _rail(kit, start, end, y, z, steel, stripe):
    for x in (start, (start+end)/2, end):
        kit.box("Pavement railing post", (x, y+.33, z), (.075, .66, .075), steel)
        kit.box("Reflective post collar", (x, y+.543, z), (.079, .075, .079), stripe)
    for h in (.27, .65):
        kit.box("Pedestrian rail", ((start+end)/2, y+h, z), (end-start+.09, .059, .063), steel)


def _drain(kit, x, y, z, length, frame, iron):
    surface(kit, "Drain channel", x-length/2, x+length/2, z-.096, z+.096, y+.002, frame)
    count = int(length/.126)
    for i in range(count):
        u = x + length*((i+.5)/count-.5)
        surface(kit, "Grate opening", u-.036, u+.036, z-.066, z+.066, y+.0035, iron)


def _vent(kit, x, y, z, casing, steel):
    for u in (-.34, .34):
        kit.box("Plant sleeper", (x+u, y+.05, z), (.13, .10, .79), steel)
    kit.box("Air handler", (x, y+.365, z), (.96, .53, .65), casing)
    kit.box("Louvre recess", (x, y+.38, z+.329), (.79, .36, .024), steel)
    for i in range(5):
        kit.box("Louvre", (x, y+.24+i*.068, z+.35), (.77, .021, .047), casing)
    kit.box("Exhaust opening", (x, y+.636, z), (.60, .018, .44), steel)
    for i in range(6):
        kit.box("Exhaust guard", (x-.25+i*.10, y+.653, z), (.026, .018, .44), casing)


def _konbini(kit, steel, casing, amber, iron):
    mint = kit.mat("Corner store/Jade enamel", "#318479", .36, .19)
    porcelain = kit.mat("Corner store/Porcelain van", "#d6d3be", .31, kind=13)
    _delivery_van(kit, -2.25, .1215, 7.95, porcelain, mint)
    _drain(kit, -2.24, .1215, 6.13, 4.85, steel, iron)
    _rail(kit, 7.34, 9.74, .1215, 5.88, steel, amber)
    # Keep tactile paving clear of the traffic lane, signposts and parking bays.
    for i in range(7):
        z = -.36+i*.27
        surface(kit, "Tactile paver", 6.04, 6.31, z, z+.25, .125, amber)
        for j in range(3):
            u = 6.082+.09*j
            surface(kit, "Raised guide", u, u+.022, z+.024, z+.226, .127, casing)

    # Keep the locker and terminal to the left of the shop entrance.
    center = 10.68
    kit.box("Parcel locker plinth", (center, .206, -1.09), (1.61, .17, .60), steel)
    kit.box("Locker body", (center, .91, -1.09), (1.53, 1.24, .54), mint)
    kit.box("Locker weather cap", (center, 1.566, -1.06), (1.62, .075, .66), steel)
    for row in range(4):
        for bay in range(3):
            x, y = center-.532+.374*bay, .467+.295*row
            kit.box("Locker door", (x, y, -.812), (.352, .274, .027), casing)
            kit.box("Latch", (x+.105, y+.062, -.79), (.076, .026, .02), iron)
    screen = kit.mat("Corner store/Payment display", "#6ca99f", .38, emission=(.19, .69, .57))
    terminal = center+.538
    kit.box("Payment terminal", (terminal, 1.12, -.80), (.304, .52, .062), iron)
    kit.box("Payment display", (terminal, 1.209, -.766), (.23, .173, .012), screen)
    kit.box("Receipt slot", (terminal, 1.043, -.763), (.15, .023, .025), steel)
    # A drain and a line of maintenance pads on the flat store roof.
    for i in range(6):
        x = -.12 - .29*i
        kit.box("Roof service pad", (x, 3.432, -.20), (.257, .024, .39), steel)
    _drain(kit, -1.01, 3.42, .18, 1.98, steel, iron)


def _station(kit, steel, casing, amber, iron):
    petrol = kit.mat("Motel/Service van", "#36676a", .36, kind=13)
    _delivery_van(kit, -12.49, .043, 8.768, petrol, amber)
    _rail(kit, -3.37, .16, .12, 7.12, steel, amber)
    _rail(kit, 1.72, 4.85, .12, 7.12, steel, amber)
    _drain(kit, -12.82, .020, 1.94, 5.42, steel, iron)
    _drain(kit, 13.60, .020, 2.075, 2.60, steel, iron)
    # Condensers between the two existing risers of the motel's flat roofs.
    for x, z in ((-4.45, -8.75), (-.75, -16.23)):
        _vent(kit, x, 4.826, z, casing, steel)
    for x in (-14.91, -13.38, -11.85, -10.32):
        surface(kit, "Reception parking divider", x-.027, x+.027, -1.38, 1.38, .024, casing)
    for x in (-14.145, -12.615, -11.085):
        kit.box("Parking stop", (x, .097, -1.31), (.77, .154, .17), steel)
    for x in (-12.64, -10.99):
        kit.box("Low perimeter bollard", (x, .31, -1.74), (.102, .58, .102), iron)
        kit.box("Amber sleeve", (x, .54, -1.74), (.11, .105, .11), amber)


def _stall(kit, x, z, canopy, trim, wood, iron, glow):
    # Open-front produce stand, including the back return visible on the orbit.
    for side in (-1, 1):
        for end in (-1, 1):
            kit.box("Market post", (x+side*.87, 1.061, z+end*.41), (.066, 2.08, .066), iron)
        kit.box("Canopy bearer", (x+side*.87, 2.096, z), (.076, .078, 1.27), iron)
    kit.box("Timber counter", (x, .412, z), (1.68, .78, .772), wood)
    kit.box("Counter top", (x, .826, z), (1.76, .062, .79), trim)
    for i in range(7):
        u = x+(i-3)*.30
        cloth = trim if i%2 else canopy
        kit.box("Striped canvas", (u, 2.153, z), (.30, .041, 1.31), cloth)
        kit.box("Scalloped hem", (u, 2.046, z+.632), (.298, .18 if i%2 else .205, .041), cloth)
    kit.box("Pendant housing", (x, 2.07, z+.29), (1.21, .14, .12), iron)
    kit.mesh("Counter light", [(x+u, 1.997, z+.29+d) for u, d in
                              ((-.56, -.04), (.56, -.04), (.56, .04), (-.56, .04))], [(0, 1, 2, 3)], glow)
    for i, color in enumerate(("#9e432c", "#ad8630", "#597047")):
        fruit = kit.mat("Market fruit", color, .65)
        u = x+(i-1)*.53
        kit.box("Produce tray", (u, .919, z), (.51, .13, .68), wood)
        for j in range(3):
            for k in range(4):
                # Four sloping highlights per fruit. The bottom rests inside the tray.
                ox, oz = u+(j-1)*.152, z+(k-1.5)*.15
                verts = [(ox+dx, .975, oz+dz) for dx, dz in
                         ((-.07, -.07), (-.07, .07), (.07, .07), (.07, -.07))]
                verts.append((ox, 1.086-.012*((j+k)%2), oz))
                kit.mesh("Fruit", verts, [(t, (t+1)%4, 4) for t in range(4)], fruit)


def _loading_shelter(kit, roof, wall, steel, iron, amber, glow):
    # The raised east footway starts at z=.71. Leave a clear strip for porters.
    kit.box("Depot back wall", (15.26, 1.28, -3.86), (4.38, 2.52, .17), wall)
    kit.box("Depot return", (17.36, 1.28, -2.49), (.17, 2.52, 2.60), wall)
    for x in (13.16, 15.26, 17.36):
        kit.box("Loading bay post", (x, 1.28, -.58), (.104, 2.52, .104), iron)
        for y in (.43, .63, .83):
            kit.box("Post marking", (x, y, -.58), (.11, .091, .11), amber)
    kit.box("Depot lintel", (15.26, 2.42, -.58), (4.56, .22, .13), steel)
    kit.box("Loading shed roof", (15.26, 2.59, -2.13), (4.72, .12, 3.92), roof)
    for i in range(12):
        kit.box("Standing seam", (13.06+i*.40, 2.666, -2.13), (.027, .035, 3.92), steel)
    kit.box("Work light", (14.21, 2.49, -1.16), (1.18, .09, .137), iron)
    kit.mesh("Work light diffuser", [(x, 2.442, z) for x, z in
             ((13.68, -1.21), (14.74, -1.21), (14.74, -1.11), (13.68, -1.11))], [(0, 1, 2, 3)], glow)
    # The loading stripes run through the empty bay up to the rear stock.
    for x in (13.36, 15.06):
        surface(kit, "Loading stripe", x-.03, x+.03, -2.43, .45, .025, amber)


def _kowloon(kit, steel, casing, amber, iron):
    jade = kit.mat("Market/Jade canvas", "#38665d", .79)
    ochre = kit.mat("Market/Ochre canvas", "#ac6b32", .78)
    cotton = kit.mat("Market/Faded cotton", "#c5af88", .9)
    wood = kit.mat("Market/Wooden tray", "#714a32", .79)
    glow = kit.mat("Market/Warm stall diffuser", "#d4b779", .46, emission=(6.5, 3.9, 1.6))
    slab = kit.mat("Market/Repaired concrete", "#626064", .86, kind=15)
    roof = kit.mat("Market/Patinated zinc", "#455657", .63, .31, kind=16)
    # Keep the delivery entrance and the continuous trench at x=6.3 clear.
    _stall(kit, -5.12, 7.55, jade, cotton, wood, iron, glow)
    _stall(kit, 12.94, 6.42, ochre, cotton, wood, iron, glow)
    _drain(kit, -.11, .0215, 6.37, 5.94, steel, iron)
    _drain(kit, 2.13, .022, -.65, 3.28, steel, iron)
    # Coursed paving in the bar forecourt. Keep the manhole and handcart clear.
    for row in range(4):
        for i in range(7):
            x = -.30 + i*.61 + .305*(row%2)
            z = -.485 + row*.37
            surface(kit, "Bar approach paver", x, x+.595, z, z+.355, .024, slab)
    # Sink the projector into a stepped steel inspection plate with corner marks.
    kit.box("Projector plinth", (.90, .045, 2.30), (.76, .055, .76), steel)
    kit.box("Projector rim", (.90, .082, 2.30), (.58, .027, .58), iron)
    for side in (-1, 1):
        for end in (-1, 1):
            x, z = .90+.335*side, 2.30+.335*end
            kit.box("Plinth corner marker", (x, .075, z), (.062, .009, .062), amber)
    # Set the upper floor back inside the parapet of the west tool store.
    wall = kit.mat("Market/Washed stucco", "#74665e", .85, kind=15)
    glass = kit.mat("Market/Upper glazing", "#353e44", .30, .12)
    lit = kit.mat("Market/Upstairs room", "#836952", .46, emission=(.58, .31, .13))
    kit.box("Upper floor", (-9.93, 3.55, 8.41), (1.99, 2.04, 2.42), wall)
    kit.box("Roof flashing", (-9.93, 4.615, 8.48), (2.34, .108, 2.59), roof)
    for i in range(2):
        z = 7.84+i*1.14
        kit.box("Steel frame", (-8.916, 3.719, z), (.073, 1.06, .89), iron)
        kit.box("Upper pane", (-8.870, 3.719, z), (.027, .907, .772), lit if i else glass)
        kit.box("Mullion", (-8.849, 3.719, z), (.031, .935, .039), iron)
        kit.box("Sill", (-8.83, 3.17, z), (.248, .078, .958), slab)
    _vent(kit, -10.06, 4.669, 8.40, casing, steel)
    _vent(kit, 9.14, 2.542, -.37, casing, steel)
    _vent(kit, 10.31, 2.542, -.37, casing, steel)
    # Return the low shop's fascia onto the otherwise blank alley wall.
    kit.box("Side shop header", (8.059, 2.087, -.23), (.11, .21, 1.96), jade)
    kit.box("Delivery shutter", (8.068, 1.005, -.23), (.10, 1.95, 1.74), iron)
    for i in range(14):
        kit.box("Shutter slat", (8.012, .137+i*.13, -.23), (.041, .107, 1.63), steel)
    _loading_shelter(kit, roof, wall, steel, iron, amber, glow)
    for x, z in ((11.91, 5.49), (12.71, 5.49), (-6.04, 6.37),
                 (13.86, -3.19), (14.65, -3.19), (15.98, -1.41), (16.75, -1.41), (16.75, -2.12)):
        for offset in (-.22, .22):
            kit.box("Skid", (x+offset, .085, z), (.082, .13, .61), iron)
        kit.box("Delivery case", (x, .407, z), (.65, .52, .57), wood)
        for offset in (-.225, .225):
            kit.box("Case strap", (x+offset, .407, z), (.043, .528, .58), steel)


def build(scene_id, kit):
    steel = kit.mat("Street/Weathered steel", "#62676a", .61, .34)
    casing = kit.mat("Street/Weathered enamel", "#a2a095", .54, .08)
    amber = kit.mat("Street/Amber marker", "#c3943e", .63)
    iron = kit.mat("Street/Blackened iron", "#303237", .69, .29)
    district = {"konbini": _konbini, "station": _station, "kowloon": _kowloon}[scene_id]
    district(kit, steel, casing, amber, iron)
