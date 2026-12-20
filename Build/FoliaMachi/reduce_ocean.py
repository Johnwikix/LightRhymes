"""Generate compact, conforming MCH4 cruise oceans offline. Only numpy is needed."""

import numpy as np

_HALF = 14.08
_REACH = 188.0
_CELLS = (512, 448, 352)


def _radii(level):
    # Keep source radial samples in the foreground, then advance in fractional
    # source-ring coordinates. Avoid a thin sliver where the final ring snaps.
    knots = [0, 48, 104, 175, 246, 320, 366, 400]
    stride = (
        [1, 1, 1.12, 1.38, 1.65, 2, 2.4, 9],
        [1.16, 1.32, 1.65, 2.12, 2.65, 3.25, 3.7, 10],
        [1.7, 2.05, 2.55, 3.35, 4.3, 5, 5.4, 14],
    )[level]
    u = [0.0]
    while u[-1] < 400:
        u.append(u[-1] + np.interp(u[-1], knots, stride))
    if 400 - u[-2] < 0.55 * (u[-1] - u[-2]):
        u.pop()
    u[-1] = 400.0
    t = np.array(u)
    return _HALF + 0.055 * t + (_REACH - _HALF - 22.0) * (t / 400) ** 3


def _side_counts(level, radius, width):
    # Camera stays toward +Z. Keep the -X wake side denser than
    # the +X bow side outside the common high-resolution square.
    start = (17.0, 14.08, 14.08)[level]
    fade = np.clip((radius - start) / 12, 0, 1)
    fade = fade * fade * (3 - 2 * fade)
    # Side order in cruise.py is -Z, +X, +Z, -X.
    scales = 1 + fade * np.array([0.08, 0.35, 1.65, 0.13])
    return np.maximum(12, np.rint(np.minimum(_CELLS[level], 2 * radius / width) / scales)).astype(int)


def _strip(inner, outer, parity):
    # Merge equal-parameter edge midpoints. Each step advances just one side,
    # sharing a triangle edge with the next step. Ties reproduce cruise.py's
    # checkerboard diagonals. Winding is +Y in world space.
    m, n = len(inner) - 1, len(outer) - 1
    a, b = np.arange(m), np.arange(n)
    key_a = 2 * (2 * a + 1) * n + ((a + parity + 1) & 1)
    key_b = 2 * (2 * b + 1) * m + ((b + parity) & 1)
    advance = np.argsort(np.concatenate((key_a, key_b)), kind="stable") < m
    i = np.cumsum(advance) - advance
    j = np.arange(m + n) - i
    return np.column_stack(
        (inner[i], np.where(advance, inner[i + advance], outer[j + (~advance)]), outer[j])
    )


def _records(template, x, z, pitch):
    v = np.repeat(template, len(x))
    v["p"][:, 0], v["p"][:, 2] = x, z
    v["uv"][:, 0] = np.clip(np.rint(pitch * (65535 / 64)), 1, 65535).astype(np.uint16)
    return v


def reduce_ocean(vertices, indices, level):
    """Return contiguous MCH4 ocean-only vertices and local uint32 triangles."""
    if level not in (0, 1, 2):
        raise ValueError("ocean level must be 0, 1 or 2")
    if vertices.dtype.itemsize != 32 or indices.shape != (2162688, 3):
        raise ValueError("expected original 512-cell MCH4 cruise sea with 400 rings")
    template = vertices[indices[0, :1]]
    if template["m"][0] != 17 or np.any(vertices["m"][indices] != 17):
        raise ValueError("expected OceanWater material only")
    cells = _CELLS[level]
    radii = _radii(level)
    widths = np.diff(radii)
    axis = np.linspace(-_HALF, _HALF, cells + 1)
    pitch = 2 * _HALF / cells
    core = _records(template, np.tile(axis, cells + 1), np.repeat(axis, cells + 1), pitch)
    ids = np.arange(len(core), dtype=np.uint32).reshape(cells + 1, cells + 1)
    inner = [ids[0], ids[:, -1], ids[-1, ::-1], ids[::-1, 0]]
    for side in inner:
        core["uv"][side, 0] = np.rint(np.maximum(pitch, widths[0] * np.hypot(1, axis / _HALF)) * 65535 / 64)
    a = ids[:-1, :-1].ravel()
    b, c, d = a + cells + 1, a + cells + 2, a + 1
    odd = (a & 1) != 0
    diagonal = np.where(odd, d, c)
    faces = [np.column_stack((a, b, diagonal, np.where(odd, b, a), c, d)).reshape(-1, 3)]
    blocks = [core]
    offset = len(core)
    for ring, radius in enumerate(radii[1:], 1):
        width = max(widths[ring - 1], widths[min(ring, len(widths) - 1)])
        counts = _side_counts(level, radius, width)
        cuts = np.r_[0, np.cumsum(counts)]
        loop = np.arange(offset, offset + cuts[-1] + 1, dtype=np.uint32)
        loop[-1] = offset
        outer = []
        for side, count in enumerate(counts):
            edge = loop[cuts[side] : cuts[side + 1] + 1]
            outer.append(edge)
            faces.append(_strip(inner[side], edge, ring + cuts[side]))
            t = np.arange(count + 1) / count
            # Compress the sparsely sampled +Z edge toward both corners.
            # Match the adjacent sides' pitch there, so BandLimit does not
            # switch the wind spectrum abruptly along the diagonal seams.
            if side == 2:
                regular = 2 * radius / count
                target = max(np.sqrt(2) * width, 2 * radius / min(counts[1], counts[3]))
                t += max(0.0, 1 - target / regular) * t * (1 - t) * (2 * t - 1)
            steps = np.diff(t) * (2 * radius)
            s = 2 * t[:-1] - 1
            q = np.ones(count)
            x, z = ((s, -q), (q, s), (-s, q), (-q, -s))[side]
            spacing = np.maximum(steps, width * np.hypot(1, s))
            spacing[1:] = np.maximum(spacing[1:], steps[:-1])
            if side:
                spacing[0] = max(spacing[0], previous_step)
            else:
                spacing[0] = max(spacing[0], 2 * radius / counts[-1])
            previous_step = steps[-1]
            blocks.append(_records(template, radius * x, radius * z, spacing))
        inner = outer
        offset += cuts[-1]
    return np.concatenate(blocks), np.concatenate(faces)
