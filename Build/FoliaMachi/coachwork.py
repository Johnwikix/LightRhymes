"""Monocoque, glass and trim for the town passenger cars. +Y up, +Z forward."""

from functools import lru_cache
from math import cos, hypot, pi, sin, sqrt

from mathutils import Matrix, Vector

from fabrication import Part, X, Y, Z, circle, label, lettering


def lerp(a, b, t):
    return a + (b - a) * t


def spline(rows, position):
    """Cubic Hermite sections without overshoot at the wheel arches."""
    if position <= rows[0][0]:
        return rows[0][1:]
    if position >= rows[-1][0]:
        return rows[-1][1:]
    for index, (start, *left) in enumerate(rows[:-1]):
        end, *right = rows[index + 1]
        if position > end:
            continue
        previous, *before = rows[max(index - 1, 0)]
        following, *after = rows[min(index + 2, len(rows) - 1)]
        span = end - start
        t = (position - start) / span
        values = []
        for a, b, c, d in zip(before, left, right, after):
            slope = (c - b) / span
            left_slope = (c - a) / (end - previous)
            right_slope = (d - b) / (following - start)
            if slope == 0:
                values.append(b)
                continue
            m = span * slope * max(0, min(2, left_slope / slope))
            n = span * slope * max(0, min(2, right_slope / slope))
            values.append(lerp(b, c, t * t * (3 - 2 * t)) + t * (1 - t) * (m * (1 - t) - n * t))
        return tuple(values)
    raise ValueError(position)


def panel(p, coat, rows, *, reverse=False, return_depth=None):
    """Welded rings on the edges of a laminated pane, with hard return normals."""

    def skin(rows, flip):
        bands = [p.points(row) for row in rows]
        for a, b in zip(bands, bands[1:]):
            for i in range(len(a) - 1):
                face = (a[i], a[i + 1], b[i + 1], b[i])
                p.face(reversed(face) if flip else face, coat, True)
        return (
            list(bands[0]) + [b[-1] for b in bands[1:-1]] + list(reversed(bands[-1])) + [b[0] for b in bands[-2:0:-1]]
        )

    front = skin(rows, reverse)
    if return_depth is not None:
        back = skin([[Vector(q) + return_depth for q in row] for row in rows], not reverse)
        for i in range(len(front)):
            face = (front[i], front[i - 1], back[i - 1], back[i])
            p.face(reversed(face) if reverse else face, coat)


def patch(p, coat, sample, columns=12, rows=6, **options):
    panel(p, coat, [[sample(i / columns, j / rows) for i in range(columns + 1)] for j in range(rows + 1)], **options)


def plate(group, m, z, y, registration, commercial=False):
    """Stamped green-on-white plates, with an inverse commercial variant."""
    p = Part(group, (0, y, z), 0 if z > 0 else pi)
    p.box((0, 0, -0.008), (0.329, 0.171, 0.022), m["trim"], 0.012, bevel=0.004)
    p.box((0, 0, 0.005), (0.31, 0.153, 0.009), m["alloy"], 0.008, bevel=0.002)
    ground, ink = (m["permit"], m["plate"]) if commercial else (m["plate"], m["permit"])
    p.lens((0, 0, 0.010), 0.304, 0.147, ground, 0.006)
    for x in (-0.101, 0.101):
        p.bolt((x, 0.048, 0.011), Z, 0.007, m["steel"])
    label(p, "品川 500", (0, 0.041, 0.011), 0.138, 0.037, ink)
    if commercial:
        # Separate stamped dies allow a unique 4-digit plate on every cab.
        for x, digit in zip((-0.104, -0.046, 0.046, 0.104), registration.replace("-", "")):
            label(p, digit, (x, -0.022, 0.011), 0.041, 0.071, m["digit"])
        p.box((0, -0.022, 0.011), (0.023, 0.006, 0.002), ink, 0.001)
    else:
        label(p, registration, (0, -0.022, 0.011), 0.256, 0.073, ink)
    p.finish("Number plate • stamped registration and screws")


class Saloon:
    """Continuous body stations, separate brightwork and flush-mounted glazing."""

    def __init__(self, group, materials, kind):
        self.group = group
        self.m = materials
        self.p = Part(group)
        self.fleet = kind == "taxi-fleet"
        self.taxi = kind in ("taxi", "taxi-fleet")
        self.traffic = kind == "traffic"
        # The silver saloon fits the raised bay between the pump and oil rack.
        self.half, self.width, self.radius, axle = {
            "sedan": (1.905, 0.773, 0.279, 1.175),
            "taxi": (1.735, 0.746, 0.272, 1.052),
            "traffic": (1.705, 0.697, 0.266, 1.041),
        }["taxi" if self.taxi else kind]
        self.axles = (-axle, axle)
        self.reach = self.radius + 0.042
        self.floor = 0.156
        self.roof = 1.288 if self.taxi else 1.219 if self.traffic else 1.224
        self.foot_rear = -self.half * (0.616 if self.taxi else 0.648)
        self.foot_front = self.half * (0.453 if self.taxi else 0.479)
        self.roof_rear = -self.half * (0.456 if self.taxi else 0.385)
        self.roof_front = self.half * (0.222 if self.taxi else 0.173)
        if self.fleet:
            self.roof_rear += 0.078
            self.roof_front -= 0.061
        self.posts = (0.0, 0.102, 0.469, 0.512, 0.953, 1.0)
        # Longitudinal sections measured at the shoulder. The compact taxi has
        # a higher belt line, a longer roof and a steeper backlight.
        self.stations = tuple(
            (u * self.half, self.width + offset, h + (0.024 if self.taxi else 0))
            for u, offset, h in [
                (-1, -0.155, 0.644),
                (-0.992, -0.095, 0.675),
                (-0.947, -0.039, 0.731),
                (-0.866, -0.018, 0.758),
                (-0.66, -0.006, 0.777),
                (-0.421, -0.016, 0.764),
                (0.04, -0.023, 0.741),
                (0.41, -0.014, 0.729),
                (0.63, -0.001, 0.725),
                (0.744, -0.008, 0.709),
                (0.902, -0.029, 0.652),
                (0.97, -0.078, 0.592),
                (1, -0.178, 0.568),
            ]
        )
        self.width_height = lru_cache(maxsize=2048)(lambda z: spline(self.stations, z))

    def arch(self, z):
        d = min(abs(z - a) for a in self.axles)
        if d < self.reach:
            return self.radius + sqrt(self.reach**2 - d**2)
        t = min(1, (d - self.reach) / 0.051)
        return lerp(self.radius, self.floor, t * (2 - t))

    def flank(self, side, z, y):
        # Uniform-height contours keep pressed door creases level as the
        # bottom cut rises over the tyre. Only the fender return follows it.
        w, h = self.width_height(z)
        t = (y - self.floor) / (h - self.floor)
        rollover = spline(
            (
                (0, -0.063),
                (0.074, -0.027),
                (0.161, -0.011),
                (0.249, -0.019),
                (0.481, 0.002),
                (0.759, 0.005),
                (0.839, 0.007),
                (0.884, 0.013),
                (0.916, 0.014),
                (0.978, 0.006),
                (1, 0.0),
            ),
            t,
        )[0]
        dz = min(abs(z - a) for a in self.axles)
        dist = hypot(dz, max(0, y - self.radius))
        flare = 0.021 * max(0, 1 - abs(dist - self.reach - 0.025) / 0.105) ** 2
        return Vector((side * (w + rollover + flare), y, z))

    def deck(self, x, z):
        w, h = self.width_height(z)
        u = abs(x) / w
        return Vector((x, h + 0.068 * (1 - u * u) + 0.004 * sin(pi * u) ** 2, z))

    def edge_width(self, z):
        return self.width_height(z)[0] - 0.092

    def body(self):
        p, m = self.p, self.m
        half = self.half
        edge = {half * (2 * i / 104 - 1) for i in range(105)}
        edge.update(z for z, _, _ in self.stations)
        self.foot_rear = round(self.foot_rear, 7)
        self.foot_front = round(self.foot_front, 7)
        edge.update((self.foot_front, self.foot_rear))
        for axle in self.axles:
            edge.update(axle + self.reach * cos(pi * i / 42) for i in range(43))
            for s in (-1, 1):
                edge.update(axle + s * (self.reach + t) for t in (0.014, 0.031, 0.051))
        edge = sorted(set(round(z, 7) for z in edge))
        for side in (-1, 1):
            # Trim a regular pressed side panel at the bottom rather than
            # stretching all strata over the wheel. Zipper mismatched ends
            # of adjacent contours, keeping the common crease rows welded.
            bands = (
                0.031,
                0.056,
                0.074,
                0.102,
                0.141,
                0.161,
                0.196,
                0.223,
                0.249,
                0.294,
                0.36,
                0.411,
                0.481,
                0.544,
                0.594,
                0.674,
                0.725,
                0.759,
                0.796,
                0.82,
                0.839,
                0.866,
                0.884,
                0.899,
                0.916,
                0.935,
                0.956,
                0.978,
                0.99,
                1.0,
            )
            strips = []
            for z in edge:
                h = self.width_height(z)[1]
                low = self.arch(z)
                levels = [low] + [lerp(self.floor, h, t) for t in bands if lerp(self.floor, h, t) > low + 0.0019]
                strips.append(p.points(self.flank(side, z, y) for y in levels))
            for a, b in zip(strips, strips[1:]):
                i = j = 0
                while i < len(a) - 1 or j < len(b) - 1:
                    contour = len(a) - i - (len(b) - j)
                    face = [a[i]]
                    if contour >= 0:
                        i += 1
                        face.append(a[i])
                    if contour <= 0:
                        face.append(b[j + 1])
                    face.append(b[j])
                    j += int(contour <= 0)
                    p.face(face if side > 0 else reversed(face), m["paint"], True)
            for axle in self.axles:
                lip = [self.flank(side, z, self.arch(z)) for z in edge if abs(z - axle) <= self.reach + 0.052]
                panel(
                    p,
                    m["paint"],
                    [
                        lip,
                        [q - X * side * 0.008 - Y * 0.005 for q in lip],
                        [q - X * side * 0.019 - Y * 0.007 for q in lip],
                    ],
                    reverse=side < 0,
                )
                panel(
                    p,
                    m["liner"],
                    [
                        [q - X * side * 0.017 - Y * 0.007 for q in lip],
                        [q - X * side * 0.07 - Y * 0.011 for q in lip],
                        [q - X * side * 0.238 - Y * 0.009 for q in lip],
                    ],
                    reverse=side < 0,
                )
                p.pipe([q - X * side * 0.018 - Y * 0.006 for q in lip], 0.004, m["seal"], 8)
                x = side * (self.width - 0.219)
                p.rod((x, 0.29, axle), (x, 0.598, axle), 0.035, m["steel"], 16)
                p.rod((x, 0.51, axle), (x, 0.666, axle), 0.052, m["liner"], 16)
            p.box(
                (side * (self.width - 0.08), 0.156, 0),
                (0.087, 0.061, 2 * (self.axles[1] - self.reach - 0.049)),
                m["trim"],
                0.018,
                bevel=0.012,
            )
            low = [self.flank(side, z, self.floor) for z in edge if self.arch(z) <= self.floor + 1e-6]
            for a, b in zip(low, low[1:]):
                if b.z - a.z > 0.18:
                    continue
                p.face(
                    p.points(
                        (a, b, b - X * side * 0.24, a - X * side * 0.24)
                        if side > 0
                        else (b, a, a - X * side * 0.24, b - X * side * 0.24)
                    ),
                    m["liner"],
                )
        for front in (-1, 1):
            z = front * half
            w, h = self.width_height(z)

            def endcap(u, v):
                k = 2 * u - 1
                x = k * self.flank(1, z, lerp(self.floor, h, v)).x
                return (x, lerp(self.floor, self.deck(w * k, z).y, v), z)

            patch(p, m["paint"], endcap, 26, 8, reverse=front < 0)
        for edge_segment in ([z for z in edge if z <= self.foot_rear], [z for z in edge if z >= self.foot_front]):
            panel(
                p,
                m["paint"],
                [[self.deck(self.width_height(z)[0] * (i / 15 - 1), z) for i in range(31)] for z in edge_segment],
                reverse=True,
            )
        for s in (-1, 1):
            belt = [z for z in edge if self.foot_rear <= z <= self.foot_front]
            panel(
                p,
                m["paint"],
                [
                    [self.deck(s * lerp(self.edge_width(z), self.width_height(z)[0], k / 6), z) for k in range(7)]
                    for z in belt
                ],
                reverse=s > 0,
            )
        p.finish("Coachwork • swept wing contours and wheel returns")

    def raw_side(self, u, v):
        lower = lerp(self.foot_rear, self.foot_front, u)
        upper = lerp(self.roof_rear, self.roof_front, u)
        bottom = self.deck(self.edge_width(lower), lower)
        # Roll the upper edge of the cant rail into the skin of the roof.
        roll = max(0, (v - 0.887) / 0.113) ** 2
        x = lerp(bottom.x, self.width - 0.195, v) + 0.023 * sin(pi * v) - 0.047 * roll
        y = lerp(bottom.y, self.roof - 0.038 * (2 * u - 1) ** 2, v) - 0.012 * roll
        return Vector((x, y, lerp(lower, upper, v)))

    @staticmethod
    def pillar(side, end, rise, across, along):
        """Quadratic roundover in plan, continuous at the three-sheet junction."""
        radius = 0.064 if end < 0 else 0.048
        run = min(1, rise * 11)
        fillet = max(0, 1 - across / radius) * max(0, 1 - along / radius)
        return (X * side + Z * end) * (0.25 * radius * fillet**2 * run)

    def light_side(self, side, u, v):
        pt = self.raw_side(u, v)
        pt.x *= side
        end = 1 if u > 0.5 else -1
        along = min(u, 1 - u) * lerp(self.foot_front - self.foot_rear, self.roof_front - self.roof_rear, v)
        return pt - self.pillar(side, end, v, 0, along)

    def screen(self, end, u, v):
        out = self.raw_side(1 if end > 0 else 0, v)
        k = 2 * u - 1
        curve = 1 - k * k
        lift = self.deck(out.x * k, out.z).y - self.deck(out.x, out.z).y
        pt = Vector(
            (out.x * k, out.y + lerp(lift, 0.054 * curve, v), out.z + end * (0.052 * v + 0.029 * sin(pi * v)) * curve)
        )
        return pt - self.pillar(1 if u > 0.5 else -1, end, v, out.x * (1 - abs(k)), 0)

    def side_pane(self, side, start, end):
        """Roll the weatherstrip around the corners of each recessed pane."""
        p, m = self.p, self.m
        a, b = start + 0.009, end - 0.009
        lo, hi = 0.073, 0.884
        # More stations at the tight top and bottom radii.
        stations = [lerp(lo, hi, 0.5 - 0.5 * cos(pi * i / 34)) for i in range(35)]
        borders = [[], [], []]
        for v in stations:
            t = (v - lo) / (hi - lo)
            rise = (self.roof - 0.765) * min(v - lo, hi - v)
            radius = 0.033 if t < 0.5 else 0.055
            corner = radius - sqrt(radius**2 - max(0, radius - rise) ** 2)
            c = corner / lerp(self.foot_front - self.foot_rear, self.roof_front - self.roof_rear, v)
            for strip, (x0, x1) in enumerate(((start, a + c), (a + c, b - c), (b - c, end))):
                cols = 24 if strip == 1 else 5

                def point(u):
                    inset = 0.007 if strip == 1 else 0.006 * (u if strip == 0 else 1 - u) ** 4
                    return self.light_side(side, lerp(x0, x1, u), v) - X * side * inset

                borders[strip].append([point(k / cols) for k in range(cols + 1)])
        for strip, mesh in enumerate(borders):
            glass = strip == 1
            panel(
                p,
                m["glass" if glass else "seal"],
                mesh,
                reverse=side > 0,
                return_depth=-side * X * (0.005 if glass else 0.017),
            )

    def greenhouse(self):
        p, m = self.p, self.m

        def roof(u, v):
            pt = self.raw_side(v, 1)
            w = 2 * u - 1
            surface = Vector((w * pt.x, pt.y + 0.054 * (1 - w * w), pt.z + 0.052 * (2 * v - 1) * (1 - w * w)))
            return surface - self.pillar(
                1 if u > 0.5 else -1,
                1 if v > 0.5 else -1,
                1,
                pt.x * (1 - abs(w)),
                min(v, 1 - v) * (self.roof_front - self.roof_rear),
            )

        # Cosine spacing follows the tight radii near the four pillars.
        panel(
            p,
            m["paint"],
            [[roof(0.5 - 0.5 * cos(pi * i / 44), 0.5 - 0.5 * cos(pi * j / 32)) for i in range(45)] for j in range(33)],
            reverse=True,
            return_depth=-Y * 0.018,
        )
        for side in (-1, 1):

            def point(u, v):
                return self.light_side(side, u, v)

            def section(a, b, c, d, coat, inset=0, depth=0.024, cols=10, rows=4):
                patch(
                    p,
                    m[coat],
                    lambda u, v: point(lerp(a, b, u), lerp(c, d, v)) - side * inset * X,
                    cols,
                    rows,
                    reverse=side > 0,
                    return_depth=-side * depth * X,
                )

            section(0, 1, 0, 0.048, "paint", cols=96)
            section(0, 1, 0.048, 0.073, "trim", cols=96)
            section(0, 1, 0.907, 1, "paint", cols=96, rows=12)
            section(0, 0.102, 0.884, 0.907, "paint", cols=16)
            section(0.102, 0.953, 0.884, 0.907, "seal", cols=76)
            section(0.953, 1, 0.884, 0.907, "paint", cols=10)
            for index, (start, end) in enumerate(zip(self.posts, self.posts[1:])):
                if index % 2 == 0:
                    section(start, end, 0.073, 0.884, "trim" if index == 2 else "paint", cols=12, rows=28)
                    continue
                self.side_pane(side, start, end)
                a = start + 0.009
                if index == 1:
                    rail = [point(lerp(a + 0.082, a + 0.035, k / 14), lerp(0.066, 0.89, k / 14)) for k in range(15)]
                    p.pipe(rail, 0.009, m["trim"], 10)
            p.pipe([point(t / 40, 0.056) for t in range(41)], 0.0042, m["chrome"], 8)
            channel = [roof(0.043 if side < 0 else 0.957, 0.015 + t * 0.97 / 32) for t in range(33)]
            p.pipe(channel, 0.006, m["trim"], 10)
            p.pipe([q - X * side * 0.007 for q in channel], 0.004, m["paint"], 10)
            p.pipe([point(lerp(0.102, 0.953, t / 48), 0.891) for t in range(49)], 0.004, m["seal"], 10)
            card_x = side * (self.width - 0.123)
            p.box((card_x, 0.587, -0.124), (0.086, 0.317, 1.60), m["trim"], 0.029, bevel=0.016)
            for z in (-0.57, 0.294):
                p.box((card_x - side * 0.044, 0.592, z), (0.094, 0.055, 0.38), m["seat"], 0.023, bevel=0.024)
            pivot = point(0.49, 0.762) - side * X * 0.024
            buckle = Vector((side * 0.169, 0.526, 0.061))
            p.beam(pivot, buckle, 0.035, 0.006, m["liner"], 0.0018)
            p.box(pivot, (0.033, 0.051, 0.053), m["trim"], 0.009, bevel=0.006)
        for end in (-1, 1):

            def glazed(a, b, c, d, coat, depth, cols, rows):
                patch(
                    p,
                    m[coat],
                    lambda u, v: self.screen(end, lerp(a, b, u), lerp(c, d, v)),
                    cols,
                    rows,
                    reverse=end < 0,
                    return_depth=-Z * end * depth,
                )

            # A- and C-pillar returns, ceramic perimeter and optically thin glass.
            for lo, hi in ((0, 0.032), (0.968, 1)):
                glazed(lo, hi, 0, 1, "paint", 0.031, 9, 36)
            for lo, hi in ((0.032, 0.044), (0.956, 0.968)):
                glazed(lo, hi, 0, 1, "seal", 0.022, 2, 36)
            glazed(0.044, 0.956, 0, 0.053, "trim", 0.022, 30, 3)
            glazed(0.044, 0.956, 0.956, 1, "seal", 0.018, 30, 3)
            glazed(0.044, 0.956, 0.053, 0.956, "glass", 0.005, 30, 21)
        for k in range(9):
            # Copper tracks bonded to the inside of the rear light.
            path = [self.screen(-1, lerp(0.092, 0.908, i / 24), 0.129 + 0.077 * k) + Z * 0.0053 for i in range(25)]
            p.pipe(path, 0.00062, m["brake"], 6)
        for u in (0.422, 0.862):
            pivot = self.screen(1, u - 0.012, 0.023)
            blade = [self.screen(1, u - 0.335 + 0.311 * i / 12, 0.102 + 0.028 * cos(pi * i / 12)) for i in range(13)]
            p.rod(pivot, pivot + Z * 0.009 + Y * 0.009, 0.013, m["trim"])
            p.pipe([q + Z * 0.005 + Y * 0.003 for q in blade], 0.006, m["seal"], 8)
            p.pipe([pivot + Z * 0.008 + Y * 0.005, blade[6] + Z * 0.013 + Y * 0.008], 0.005, m["steel"], 8)
        # Third stop light and the rear-view mirror seen through the windscreen.
        p.box((0, self.roof - 0.057, self.roof_front - 0.029), (0.193, 0.058, 0.033), m["trim"], 0.016, bevel=0.012)
        p.rod(
            (0, self.roof - 0.057, self.roof_front - 0.029), (0, self.roof, self.roof_front + 0.034), 0.012, m["trim"]
        )
        p.box((0, 0.72, self.foot_rear + 0.196), (1.04, 0.108, 0.406), m["seat"], 0.028, bevel=0.012)
        p.box((0, 0.794, self.foot_rear + 0.104), (0.286, 0.045, 0.1), m["trim"], 0.01, bevel=0.006)
        p.box((0, 0.797, self.foot_rear + 0.052), (0.231, 0.015, 0.006), m["tail"], 0.005)
        p.finish("Greenhouse • bonded panes, rain rails, restraints and wipers")

    def mirror(self, side):
        p, m = self.p, self.m
        foot = self.light_side(side, 0.926, 0.092)
        shell = Vector((side * (self.width + 0.058), foot.y + 0.061, foot.z - 0.055))
        p.pipe(
            [foot - X * 0.017 * side, foot + X * 0.027 * side, shell - X * side * 0.035 - Y * 0.015],
            0.017,
            m["trim"],
            16,
            bend=0.018,
        )
        p.bolt(foot, X * side, 0.027, m["trim"])
        turn = Matrix.Rotation(0.206 * side, 3, "Y")

        def shape(z, scale):
            return [
                shell + turn @ Vector((x * 0.087 * scale, (y * 0.047 - 0.008 * x * side) * scale, z))
                for x, y in circle(36)
            ]

        p.loft(
            [
                shape(z, r)
                for z, r in (
                    (-0.033, 0.80),
                    (-0.032, 0.94),
                    (-0.027, 0.986),
                    (-0.012, 1),
                    (0.003, 1),
                    (0.022, 0.891),
                    (0.041, 0.596),
                    (0.049, 0.178),
                )
            ],
            [m["trim"]] * 3 + [m["paint"]] * 4,
            True,
        )
        p.loft([shape(-0.035, 0.849), shape(-0.032, 0.88)], m["chrome"], True)
        strip = [
            shell + turn @ Vector((side * 0.083 * cos(t), -0.003, 0.046 * sin(t)))
            for t in (k * pi / 28 for k in range(12))
        ]
        p.pipe(strip, 0.0035, m["indicator"], 8)

    def fleet_markings(self, side):
        """Screen-printed foil follows the crown of the door skin and clears both shut lines."""
        p, m = self.p, self.m
        axis = side * X

        def sign(z, y, text, width, height):
            coords, triangles = lettering(text, not text.isascii())
            ids = p.points(
                self.flank(side, z - side * u * width, y + v * height) + axis * 0.002
                for u, v in coords
            )
            for face in triangles:
                p.face([ids[i] for i in face], m["livery"])

        def foil(u, v):
            return self.flank(side, 0.247 - side * u, 0.477 + v) + axis * 0.002

        # Double-rule compass emblem, laid over the front door. The writing
        # is re-projected on each side so both sides read left to right.
        for inner, outer in ((0.076, 0.081), (0.087, 0.098)):
            def roundel(u, v):
                a = 2 * pi * u
                r = lerp(inner, outer, v)
                return foil(r * cos(a), r * sin(a))

            patch(p, m["livery"], roundel, 52, 2, reverse=True)
        outline = []
        for k in range(8):
            r = 0.069 if k % 2 == 0 else 0.021
            outline.append(foil(r * cos(k * pi / 4), r * sin(k * pi / 4)))
        star = p.points(outline + [foil(0, 0)])
        for k in range(8):
            p.face((star[8], star[k], star[(k + 1) % 8]), m["livery"])
        sign(-0.406, 0.474, "みなと交通", 0.339, 0.076)
        sign(-0.406, 0.406, "MINATO", 0.227, 0.033)
        sign(0.247, 0.344, "S  42", 0.129, 0.032)
        for z0, z1 in ((-0.637, -0.191), (-0.173, 0.629)):
            patch(
                p, m["livery"],
                lambda u, v: self.flank(side, lerp(z0, z1, u), 0.266 + v * 0.016) + axis * 0.003,
                24, 2, reverse=side > 0,
            )

    def undertray(self):
        """Pressed side members, cross rails and the rolled returns of the sill."""
        p, m = self.p, self.m
        for side in (-1, 1):
            rail = side * 0.455
            p.box((rail, 0.148, -0.012), (0.113, 0.073, 2.796), m["liner"], 0.018, bevel=0.012)
            p.box((side * 0.588, 0.151, 0), (0.15, 0.028, 1.542), m["trim"], 0.009, bevel=0.006)
            p.box((side * 0.649, 0.137, 0), (0.012, 0.034, 1.54), m["liner"], 0.004)
            for z in (-0.632, 0.604):
                p.box((side * 0.633, 0.124, z), (0.062, 0.036, 0.104), m["liner"], 0.009, bevel=0.006)
                p.bolt((rail, 0.112, z), -Y, 0.011, m["steel"])
            p.box((0, 0.148, side * 1.114), (1.034, 0.076, 0.13), m["liner"], 0.017, bevel=0.012)
        for z in (-0.596, 0.222):
            p.box((0, 0.151, z), (0.927, 0.049, 0.082), m["liner"], 0.012, bevel=0.009)
        p.box((0, 0.148, 1.546), (1.019, 0.049, 0.701), m["trim"], 0.012, bevel=0.007)
        for x in (-0.337, -0.182, 0.182, 0.337):
            p.box((x, 0.123, 1.494), (0.032, 0.015, 0.409), m["liner"], 0.006, bevel=0.004)

    def details(self):
        p, m = self.p, self.m
        p.box((0, 0.276, 0), ((self.width - 0.228) * 2, 0.223, 2 * self.half - 0.136), m["liner"], 0.026, bevel=0.024)
        p.box((0, 0.46, 0.12), (0.23, 0.156, 1.144), m["trim"], 0.03, bevel=0.024)
        for side in (-1, 1):

            def skin(z, y):
                return self.flank(side, z, y) + X * side * 0.001

            def hem(z, t):
                return skin(z, lerp(0.219, self.width_height(z)[1], t))

            start = self.axles[0] + self.reach + 0.096
            stop = self.axles[1] - self.reach - 0.103
            for i, u in enumerate((0.129, 0.493, 0.941)):
                a = self.light_side(side, u, 0).z
                b = (start, -0.182, stop)[i]
                path = [self.light_side(side, u, t / 40) for t in (1, 0)]
                path.extend([self.deck(side * (self.edge_width(a) + t * 0.092 / 6), a) for t in range(1, 7)])
                for t in range(1, 22):
                    v = t / 21
                    f = v * v * (3 - 2 * v)
                    if i == 0:
                        f = min(1, f * 1.621)
                    path.append(hem(lerp(a, b, f), 1 - v))
                p.pipe(path, 0.0034, m["seal"], 8)
            p.pipe([hem(lerp(start, stop, k / 32), 0) for k in range(33)], 0.0035, m["trim"], 8)
            p.pipe([skin(lerp(start - 0.026, stop + 0.026, k / 32), 0.195) for k in range(33)], 0.005, m["steel"], 8)
            for z in (start + 0.103, -0.042):
                y = self.width_height(z)[1] - 0.102
                center = skin(z, y)
                p.lathe(center, side * X, [(-0.001, 0.021), (0.003, 0.02)], m["trim"], 28)
                p.box(center, (0.014, 0.033, 0.134), m["seal"], 0.006, bevel=0.006)
                path = [
                    skin(z - 0.06 + 0.12 * k / 16, y + 0.006) + X * side * (0.006 + 0.014 * sin(pi * k / 16))
                    for k in range(17)
                ]
                p.pipe(path, 0.0085, m["chrome"], 12)
                p.box(path[0], (0.018, 0.021, 0.025), m["alloy"], 0.004, bevel=0.003)
                p.bolt(path[0] + X * side * 0.008, X * side, 0.004, m["trim"])
            self.mirror(side)
            for end, root in ((1, self.foot_front), (-1, self.foot_rear)):
                path = []
                for k in range(30):
                    t = k / 29
                    z = lerp(root, self.half * end, t)
                    w = self.width_height(z)[0]
                    x = side * (w - lerp(0.092, 0.148, t * t))
                    path.append(self.deck(x, z))
                p.pipe(path, 0.0034, m["seal"], 8)
            if self.taxi:
                if self.fleet:
                    self.fleet_markings(side)
                stripes = ((0.61, 0.621), (0.632, 0.699)) if self.fleet else ((0.622, 0.668), (0.683, 0.691))
                for a, b in stripes:
                    patch(
                        p,
                        m["livery"],
                        lambda u, v: skin(lerp(-self.half * 0.82, self.half * 0.78, u), lerp(a, b, v))
                        + X * side * 0.003,
                        102,
                        3,
                        reverse=side > 0,
                    )
        fuel = [self.flank(-1, -self.half * 0.788 + 0.065 * x, 0.622 + 0.065 * y) for x, y in circle(48)]
        p.pipe(fuel + [fuel[0]], 0.003, m["seal"], 8)
        for end in (-1, 1):
            z = self.half * end
            lip = []
            for k in range(33):
                x = (self.width_height(z)[0] - 0.148) * (k / 16 - 1)
                lip.append(self.deck(x, z))
            p.pipe(lip, 0.0035, m["trim"], 8)
        p.finish("Panel closures • painted door tops, pulls, mirrors and lower sills")

    def lamps(self):
        m = self.m
        ink = "24-76" if self.taxi else "10-38" if self.traffic else "73-15"
        if self.fleet:
            ink = "62-47"
        for end in (-1, 1):
            front = end > 0
            p = Part(self.group, (0, 0, self.half * end), 0 if front else pi)
            heave = self.width_height(end * self.half)[1]
            y = heave - 0.082
            # Common bumper stations. Positive local z faces the exterior at either end.
            w = self.width - 0.163
            for a, b, f, g, h, mat in (
                (0.152, 0.169, 0.009, 0.014, 0.023, "trim"),
                (0.169, 0.228, 0.023, 0.021, 0.027, "liner"),
                (0.228, 0.302, 0.027, 0.034, 0.036, "paint"),
                (0.302, 0.388, 0.036, 0.046, 0.024, "paint"),
                (0.388, 0.408, 0.024, 0.02, 0.007, "trim"),
            ):
                patch(
                    p,
                    m[mat],
                    lambda u, v: (
                        (2 * u - 1) * w,
                        lerp(a, b, v),
                        (1 - v) ** 2 * f + 2 * v * (1 - v) * g + v * v * h - 0.077 * abs(2 * u - 1) ** 12,
                    ),
                    56,
                    3,
                    return_depth=-Z * 0.025,
                )
            if front:
                p.box((0, y + 0.018, 0.005), (0.628, 0.146, 0.035), m["chrome"], 0.041, bevel=0.007)
                p.box((0, y + 0.019, 0.021), (0.611, 0.134, 0.019), m["seal"], 0.034, bevel=0.006)
                if self.fleet:
                    for k in range(-12, 13):
                        p.box(
                            (k * 0.023, y + 0.019, 0.032),
                            (0.009, 0.111 - 0.016 * (k / 12) ** 8, 0.009),
                            m["alloy"], 0.003, bevel=0.002,
                        )
                else:
                    for k in range(5):
                        p.box(
                            (0, y - 0.024 + 0.021 * k, 0.032),
                            (0.561 + 0.006 * k, 0.007, 0.011),
                            m["steel"],
                            0.003,
                            bevel=0.002,
                        )
                p.lathe((0, y + 0.018, 0.036), Z, [(-0.011, 0.045), (0.003, 0.047), (0.011, 0.041)], m["chrome"], 40)
                p.lens((0, y + 0.018, 0.0472), 0.065, 0.055, m["trim"], 0.022)
                p.box((0, y + 0.016, 0.049), (0.046, 0.007, 0.005), m["chrome"], 0.003, bevel=0.001)
                p.box((0, 0.269, 0.036), (0.786, 0.112, 0.017), m["liner"], 0.041, bevel=0.004)
                for k in range(4):
                    p.box((0, 0.234 + k * 0.022, 0.044), (0.716 + k * 0.009, 0.008, 0.007), m["trim"], 0.003)
            else:
                p.box((0, 0.516, 0.003), (0.527, 0.196, 0.023), m["steel"], 0.031, bevel=0.011)
                p.box((0, 0.516, 0.012), (0.498, 0.177, 0.012), m["trim"], 0.028, bevel=0.009)
                p.box((0, 0.608, 0.023), (0.542, 0.036, 0.037), m["chrome"], 0.013, bevel=0.008)
                p.box((0.314, 0.197, -0.251), (0.195, 0.105, 0.271), m["steel"], 0.033, bevel=0.015)
                p.lathe(
                    (0.314, 0.182, 0),
                    Z,
                    [(-0.184, 0.034), (0.048, 0.036), (0.057, 0.034), (0.057, 0.03), (-0.184, 0.029)],
                    m["steel"],
                    36,
                    loop=True,
                )
                p.rod((0.314, 0.182, 0), (0.314, 0.182, 0.032), 0.03, m["liner"], 24)
            for s in (-1, 1):
                inner = 0.317 if front else 0.274
                outer = self.width_height(self.half * end)[0]

                # The lamp bucket wraps onto each quarter. Projectors face
                # precisely forward for the robust DXR light-cluster fit.
                def housing(u, v):
                    t = min(u / 0.62, 1)
                    r = max(0, (u - 0.62) / 0.38)
                    z = self.half - r * r * 0.229
                    lift = 0.031 * r + 0.002 * sin(pi * t)
                    height = 0.107 if front else 0.141
                    x = lerp(inner, outer + 0.016, t)
                    yy = y + lift + height * (v - 0.5) * (1 - 0.622 * r**4)
                    if r > 0:
                        x = self.flank(1, end * z, yy).x + 0.016
                    return Vector((x * s, yy, z - self.half + 0.022 + 0.003 * sin(t * pi)))

                patch(p, m["trim"], housing, 50, 7, reverse=s < 0, return_depth=-Z * 0.031 - X * s * 0.018)
                rim = [housing(k / 28, 1) for k in range(29)]
                p.pipe(rim, 0.0035, m["alloy"], 8)

                def inlay(u, v):
                    return housing(u, v) + Z * 0.003 + X * s * 0.005

                patch(
                    p,
                    m["amber"],
                    lambda u, v: inlay(lerp(0.665, 0.978, u), lerp(0.097, 0.861, v)),
                    28,
                    4,
                    reverse=s < 0,
                )
                # Fresnel grooves run across the curved marker. Narrow lit
                # ribs leave the larger amber lens free to catch reflections.
                for k in range(16):
                    center = 0.68 + 0.292 * (k / 16) ** 0.72
                    patch(
                        p,
                        m["indicator"],
                        lambda u, v: inlay(center + u * 0.008, lerp(0.14, 0.816, v)) + X * s * 0.0017 + Z * 0.0007,
                        2,
                        3,
                        reverse=s < 0,
                    )
                if front:
                    # A continuous lens bridges the three projector dishes.
                    def cover(u, v):
                        pt = housing(lerp(0.009, 0.616, u), lerp(0.012, 0.985, v))
                        pt.z += 0.013 + 0.008 * sin(pi * u) * sin(pi * v)
                        return pt

                    patch(p, m["glass"], cover, 24, 8, reverse=s < 0, return_depth=-Z * 0.0017)
                    for v in (0, 1):
                        p.pipe([cover(k / 24, v) for k in range(25)], 0.003, m["trim"], 10)
                    for t, r in ((0.193, 0.039), (0.514, 0.034), (0.805, 0.026)):
                        x = lerp(inner, outer, t) * s
                        lens = (x, y + 0.008, 0.022)
                        p.lathe(
                            lens,
                            Z,
                            [
                                (-0.009, r * 1.12),
                                (0.005, r * 1.14),
                                (0.01, r * 1.08),
                                (0.009, r * 0.922),
                                (0.003, r * 0.85),
                            ],
                            m["alloy"],
                            28,
                            loop=True,
                        )
                        p.lathe(
                            lens,
                            Z,
                            [
                                (0.002, r * 0.931),
                                (0.009, r * 0.887),
                                (0.012, r * 0.839),
                                (0.013, r * 0.803),
                                (0.004, r * 0.713),
                            ],
                            m["trim"],
                            36,
                            loop=True,
                        )
                        p.lathe(
                            lens,
                            Z,
                            [
                                (0.006, r * 0.959),
                                (0.009, r * 1.018),
                                (0.011, r * 0.987),
                                (0.011, r * 0.934),
                                (0.007, r * 0.873),
                            ],
                            m["chrome"],
                            36,
                            loop=True,
                        )
                        p.face(
                            p.points((x + dx * r * 0.791, y + 0.008 + dy * r * 0.791, 0.0358) for dx, dy in circle(28)),
                            m["low"],
                        )
                    patch(
                        p,
                        m["low"],
                        lambda u, v: inlay(lerp(0.021, 0.583, u), lerp(0.071, 0.123, v)),
                        16,
                        1,
                        reverse=s < 0,
                    )
                    p.box((s * 0.49, 0.268, 0.029), (0.142, 0.084, 0.014), m["trim"], 0.024, bevel=0.004)
                    p.lathe(
                        (s * 0.49, 0.268, 0.037), Z, [(-0.005, 0.034), (0.008, 0.035), (0.009, 0.028)], m["steel"], 24
                    )
                    p.lathe(
                        (s * 0.49, 0.268, 0.046),
                        Z,
                        [(-0.003, 0.024), (0.002, 0.023), (0.005, 0.018), (0.007, 0.011), (0.008, 0.003)],
                        m["head"],
                        36,
                    )
                    p.lathe(
                        (s * 0.49, 0.268, 0.046),
                        Z,
                        [(-0.001, 0.028), (0.003, 0.028), (0.005, 0.025), (0.003, 0.023), (-0.001, 0.024)],
                        m["chrome"],
                        36,
                        loop=True,
                    )
                else:
                    for a, b, coat in ((0.04, 0.23, "tail"), (0.27, 0.44, "head"), (0.48, 0.94, "tail")):
                        patch(
                            p, m[coat], lambda u, v: inlay(lerp(0.018, 0.663, u), lerp(a, b, v)), 18, 4, reverse=s < 0
                        )
                    for k in range(3):
                        patch(
                            p,
                            m["stop"],
                            lambda u, v: inlay(lerp(0.051, 0.62, u), 0.519 + k * 0.13 + 0.087 * v) + 0.002 * Z,
                            20,
                            1,
                            reverse=s < 0,
                        )
                    p.box((s * 0.496, 0.247, 0.025), (0.132, 0.031, 0.016), m["tail"], 0.013, bevel=0.005)
            p.finish(
                "Optics • projector buckets, light guides and grille"
                if front
                else "Tail panel • exhaust, reflectors and stop lamps"
            )
            plate(
                self.group,
                m,
                end * (self.half + (0.066 if front else 0.034)),
                0.343 if front else 0.508,
                ink,
                self.taxi,
            )
