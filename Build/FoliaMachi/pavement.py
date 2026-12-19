"""Castings, repaired kerbs and storm channels at the three camera positions."""

from math import cos, pi, sin
from random import Random

from mathutils import Matrix

from fabrication import Part, Y, circle
import set_dressing


def access_cover(kit, pos, yaw):
    """Seat the casting on the road with only the foundry pattern above grade."""
    x, y, z = pos
    diameter, depth, _ = set_dressing.size("water_manhole_cover")
    set_dressing.place(kit, "water_manhole_cover", (x, y + 0.008 - depth, z), yaw)
    p = Part(kit.collection, pos, yaw)
    rim = diameter / 2
    p.lathe(
        (0, 0, 0),
        Y,
        [(-0.004, 0.397), (0.002, 0.397), (0.006, 0.39), (0.006, rim + 0.003), (0.002, rim), (-0.004, rim)],
        "Tarnish",
        72,
        loop=True,
    )
    for u, v in circle(12):
        p.bolt((u * 0.366, 0.006, v * 0.366), Y, 0.011, "Gunmetal")
    p.finish("Storm sewer • foundry cover")


def drain(group, pos, yaw, count):
    p = Part(group, pos, yaw)
    for j in range(count):
        x = (j - (count - 1) * 0.5) * 0.611
        p.box((x, 0.002, 0), (0.604, 0.009, 0.244), "Tar", 0.003)
        for s in (-1, 1):
            p.box((x, 0.007, s * 0.112), (0.608, 0.012, 0.019), "Gunmetal", 0.003)
            p.box((x + s * 0.293, 0.007, 0), (0.019, 0.012, 0.206), "Gunmetal", 0.003)
        for i in range(18):
            u = x + (i - 8.5) * 0.031
            p.box((u, 0.009, 0), (0.015, 0.012, 0.203), "Exterior Gutter", 0.003, bevel=0.002)
        p.box((x, 0.008, 0), (0.59, 0.011, 0.025), "Gunmetal")
    p.finish("Cast storm grates")


def kerb(group, pos, yaw, count, seed):
    # The curb stones are just proud of the concrete. Keep the raised
    # shoulder and its seams clear of the pedestrian and driveway openings.
    p = Part(group, pos, yaw)
    rng = Random(seed)
    for j in range(count):
        x = (j - (count - 1) * 0.5) * 0.537
        top = rng.uniform(0.003, 0.008)
        advance = rng.uniform(-0.003, 0.004)
        # Individual cast ends and a battered arris. The seam exposes
        # mortar below the top face instead of a gap into the pavement.
        stations = [(-0.264, 0.005), (-0.257, 0)]
        fracture = rng.uniform(-0.19, 0.19)
        stations.extend(
            (
                (fracture - 0.042, 0),
                (fracture - 0.018, 0),
                (fracture, 0),
                (fracture + 0.031, 0),
                (0.254, 0),
                (0.264, 0.006),
            )
        )
        rings = []
        for index, (dx, inset) in enumerate(stations):
            wear = rng.uniform(0.007, 0.013)
            if index in (3, 4) and j % 4 != 0:
                wear += rng.uniform(0.007, 0.023)
            y = top - inset
            z = advance + 0.09 - inset
            rings.append(
                [
                    (x + dx, v, w)
                    for v, w in (
                        (-0.109, -0.09 + inset),
                        (y - 0.008, -0.09 + inset),
                        (y, -0.083 + inset),
                        (y, z - wear),
                        (y - wear * 0.36, z - wear * 0.26),
                        (y - wear, z),
                        (-0.097, z),
                        (-0.109, z - 0.009),
                    )
                ]
            )
        coat = rng.choice(("Soot", "Salt", "Shale"))
        p.loft(rings, [coat, coat, coat, "Salt" if j % 4 == 1 else coat, coat, coat, coat])
        if j > 0:
            p.box((x - 0.2685, -0.061, 0), (0.017, 0.099, 0.155), "Soot", 0.003)
        if j % 5 == 2:
            p.box((x, top - 0.043, 0.092 + advance), (0.136, 0.039, 0.009), "Gunmetal", 0.006, bevel=0.002)
            p.box((x, top - 0.043, 0.097 + advance), (0.091, 0.026, 0.007), "Saffron", 0.004)
            for s in (-1, 1):
                p.bolt((x + s * 0.056, top - 0.043, 0.097 + advance), (0, 0, 1), 0.005, "Exterior Gutter")
    p.finish("Bevelled kerbstones")


def bollard(p, x, z):
    p.lathe(
        (x, 0, z),
        Y,
        [
            (0, 0.164),
            (0.031, 0.164),
            (0.066, 0.116),
            (0.087, 0.081),
            (0.55, 0.08),
            (0.645, 0.08),
            (0.70, 0.08),
            (0.81, 0.08),
            (0.867, 0.071),
            (0.89, 0.044),
        ],
        ["Gunmetal", "Tarnish", "Exterior Gutter", "Gunmetal", "Saffron", "Tar", "Linen", "Gunmetal", "Tarnish"],
        24,
    )
    for c, s in circle(4):
        p.bolt((x + c * 0.132, 0.044, z + s * 0.132), Y, 0.019, "Exterior Gutter")


def _channel_edge(p, x, length, side, rng):
    """Half-buried concrete haunch with an irregular chipped edge at the casting."""
    stations = [(-.5*length,.006),(-.5*length+.011,0)]
    for i in range(9):
        u=(i-4)/10
        stations.append((length*u+rng.uniform(-.016,.016),rng.uniform(.002,.014) if rng.random()<.34 else .001))
    stations.extend([(.5*length-.012,0),(.5*length,.006)])
    rings=[]
    for u, chip in stations:
        outward=.151+rng.uniform(-.009,.013)
        height=rng.uniform(.007,.010)
        contour=[(-.003,.096),(.004,.096),(height-.001,.098+chip),
                 (height,.111+chip),(height*.64,outward-.008),(-.003,outward)]
        row=[(x+u,y,z*side) for y,z in contour]
        rings.append(row if side > 0 else row[::-1])
    coat=rng.choice(("Aggregate", "Aggregate", "Mortar", "Washed stone"))
    p.loft(rings, [coat if chip<.009 else "Mortar" for u,chip in stations[:-1]])
    for _ in range(rng.randrange(2,7)):
        u=x+rng.uniform(-.46,.46)*length
        end=side*rng.uniform(.113,.134)
        r=rng.uniform(.003,.008)
        p.lathe((u,.007,end),Y,[(-.004,r),(.001,r),(.003,r*.53)],rng.choice(("Mortar","Aggregate","Soot")),6)


def _market_drain(group, x, z, yaw, n, pitch, seed):
    """Cast-iron channels. A dark sill can be seen between individual ribs."""
    p=Part(group,(x,.022,z),yaw)
    rng=Random(seed)
    for index in range(n):
        u=(index-(n-1)*.5)*pitch
        length=pitch-.006
        offset=rng.uniform(-.001,.001)
        top=rng.uniform(.011,.014)
        for side in (-1,1):
            _channel_edge(p,u,length,side,rng)
        p.box((u,.0004,offset),(length,.003,.193),"Drain well",.001)
        frame=rng.choice(("Oxide", "Gunmetal", "Oxide", "Old iron"))
        for side in (-1,1):
            p.box((u,.006,offset+side*.087),(length,.012,.018),frame,.003,bevel=.002)
            p.box((u+side*(length*.5-.011),.006,offset),(.019,.012,.16),frame,.002,bevel=.002)
            p.box((u+side*(length*.5-.045),.006,offset),(.057,.012,.061),frame,.003,bevel=.002)
            p.bolt((u+side*(length*.5-.045),.012,offset),Y,.009,"Old iron")
        p.box((u,.006,offset),(length-.034,.009,.013),"Gunmetal",.003,bevel=.002)
        count=round((length-.045)/.036)
        for k in range(count):
            a=(k+.5)/count-.5
            finish="Old iron" if rng.random()<.16 else frame
            depth=.015 if k%4 else .021
            p.box((u+a*(length-.045),top*.55,offset),(depth,top,.164),finish,.002,bevel=.002)
        if rng.random()<.43:
            at=u+rng.uniform(-.38,.38)*length
            p.box((at,top+.0002,offset+.062),(.032,.002,.019),"Copper leaf",.004,
                  rotate=Matrix.Rotation(rng.uniform(-.85,.85),3,"Y"))
    p.finish("Service lane • individual worn gratings and patched concrete haunches")


def _steam_grille(group):
    # A vented sewer cover under the existing steam emitter. The cast tread
    # surrounds a clear passage through the centre of the radial grating.
    p=Part(group,(1.60,.022,4.10),.29)
    p.lathe((0,0,0),Y,[(-.003,.371),(.004,.367),(.007,.339),(.006,.325),(-.003,.325)],"Aggregate",72,loop=True)
    p.lathe((0,0,0),Y,[(-.001,.325),(.005,.325),(.011,.318),(.011,.303),(.005,.298),(-.001,.298)],"Oxide",72,loop=True)
    p.lathe((0,0,0),Y,[(-.001,.301),(.009,.299),(.013,.292),(.013,.217),(.01,.209),(-.001,.209)],"Old iron",72,loop=True)
    p.lathe((0,0,0),Y,[(-.003,.211),(.002,.211)],"Drain well",56)
    for k in range(-6,7):
        x=k*.031
        length=2*(.212**2-x*x)**.5
        p.box((x,.008,0),(.014,.014,length),"Oxide",.003,bevel=.002)
    for s in (-1,1):
        p.box((0,.007,.081*s),(.397,.009,.014),"Gunmetal",.003)
    for i in range(42):
        a=2*pi*i/42
        x,z=.257*cos(a),-.257*sin(a)
        if i%7==0:
            p.lathe((x,.013,z),Y,[(-.002,.016),(.002,.014)],"Oxide",16)
            p.bolt((x,.015,z),Y,.009,"Old iron")
        else:
            p.box((x,.014,z),(.052,.004,.013),"Oxide",.002,rotate=Matrix.Rotation(a+.20,3,"Y"),bevel=.001)
    p.finish("Vent • street steam outlet and radial tread")


def _inspection_plate(p):
    # Two lifting plates, non-slip raised tread and worn corner markings.
    p.box((2.48,.001,6.87),(2.124,.006,.956),"Drain well",.003)
    rng=Random(523)
    for side in (-1,1):
        x=2.48+.527*side
        top=.013+side*.001
        p.box((x,.006,6.87),(1.045,top,.938),"Oxide" if side<0 else "Old iron",.005,bevel=.003)
        for h in (-1,1):
            for k in range(5):
                u=x+(k-2)*.215
                p.lathe((u,top,6.87+h*.411),Y,[(-.002,.018),(.001,.016)],"Gunmetal",16)
                p.bolt((u,top+.001,6.87+h*.411),Y,.011,"Old iron")
            for k in range(4):
                u=x+side*(.186+.073*k)
                p.box((u, top+.001,6.87+h*.333),(.032,.003,rng.uniform(.072,.104)),
                      "Ochre paint", .001, rotate=Matrix.Rotation(-.611,3,"Y"))
        for row in range(-4,5):
            for column in range(-6,7):
                u=x+.071*column+.014*(row%2)
                v=6.87+.072*row
                if abs(column)>1 and abs(row)==4:
                    continue
                a=.81 if (column+row)%2 else -.81
                p.box((u,top+.0005,v),(.042,.004,.011),"Gunmetal",.002,
                      rotate=Matrix.Rotation(a,3,"Y"),bevel=.001)
        for h in (-1,1):
            p.box((x-side*.44,top+.0006,6.87+h*.353),(.061,.003,.022),"Drain well",.001)
    p.finish("Alley • anti-slip inspection hatches and loading posts")


def market_ironwork(kit):
    for name, colour, roughness, metal, kind in (
        ("Aggregate", "#626163", .89, 0, 15),
        ("Mortar", "#565455", .86, 0, 15),
        ("Washed stone", "#716c68", .82, 0, 15),
        ("Drain well", "#171b1f", .89, 0, 0),
        ("Oxide", "#434341", .71, .47, 0),
        ("Old iron", "#575454", .60, .56, 0),
        ("Ochre paint", "#be853d", .66, .08, 0),
    ):
        kit.mat(name,colour,roughness,metal,kind=kind)
    group=kit.collection
    _steam_grille(group)
    _market_drain(group,1.035,4.454,pi/2,5,.611,117)
    _market_drain(group,-1.71,1.17,pi/2,4,.611,270)
    _market_drain(group,6.30,4.045,pi/2,11,.637,465)
    _market_drain(group,-.91,6.28,0,7,.596,42)
    _market_drain(group,2.13,-.65,0,6,.545,332)


def build(site, kit):
    group = kit.collection
    if site == "konbini":
        access_cover(kit, (3.82, 0.002, 3.09), 0.63)
        drain(group, (-1.71, 0.002, 2.37), 0, 2)
        drain(group, (2.37, 0.002, -1.49), pi / 2, 3)
        kerb(group, (-3.12, 0.122, 2.16), 0, 10, 63)
        kerb(group, (2.16, 0.122, -3.12), pi / 2, 10, 47)
        kerb(group, (7.97, 0.122, 5.56), pi, 9, 44)
    elif site == "station":
        access_cover(kit, (-1.88, 0.002, 3.69), 0.16)
        drain(group, (2.77, 0.002, 2.28), 0, 3)
        drain(group, (-4.39, 0.002, 2.30), 0, 2)
        kerb(group, (4.67, 0.102, 0.35), 0, 4, 19)
        p = Part(group)
        # Steel barriers protect the two ends of the pump island.
        for z in (-1.96, -5.14):
            for x in (2.47, 4.83):
                p.pipe(
                    [(x - 0.278, 0.102, z), (x - 0.278, 0.72, z), (x + 0.278, 0.72, z), (x + 0.278, 0.102, z)],
                    0.043,
                    "Saffron",
                    14,
                    0.118,
                )
                for s in (-1, 1):
                    p.lathe(
                        (x + s * 0.278, 0.102, z),
                        Y,
                        [(0, 0.098), (0.03, 0.098), (0.067, 0.067), (0.238, 0.057)],
                        "Gunmetal",
                        20,
                    )
        p.finish("Filling station • impact guards")
    else:
        access_cover(kit, (0.21, 0.022, 5.58), -0.35)
        market_ironwork(kit)
        p = Part(group, (0, 0.022, 0))
        for x, z in ((-2.53, 4.65), (5.43, 4.83)):
            bollard(p, x, z)
        _inspection_plate(p)
