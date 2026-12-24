"use strict";

// Official LightRhymes sample plugin demonstrating custom HLSL shaders, Bloom, audio bands, and all 4 parameter types.

const LETTER_SPACING = 0.04;
const LINE_HEIGHT_RATIO = 1.32;
const CLOSING_PUNCT = "，。、；：！？…·.,;:!?)]}）」』】》〉";
const ASCII_WORD_RE = /^[A-Za-z0-9'\u2019-]+$/;

const BAR_COUNT = 32;
const MAX_SPECTRUM_BAND = 240;

function buildBarEdges(count, maxBand) {
  const edges = new Array(count + 1);
  edges[0] = 0;
  for (let i = 1; i < count; i++) {
    const t = i / count;
    const logPos = Math.round(maxBand * (Math.pow(maxBand + 1, t) - 1) / maxBand);
    const minEdge = edges[i - 1] + 1;
    const maxEdge = maxBand - (count - i);
    edges[i] = Math.max(minEdge, Math.min(maxEdge, logPos));
  }
  edges[count] = maxBand;
  return edges;
}

const _barEdges = buildBarEdges(BAR_COUNT, MAX_SPECTRUM_BAND);
const _barRaw = new Array(BAR_COUNT).fill(0);
const _barEnv = new Array(BAR_COUNT).fill(0);
const _barDisp = new Array(BAR_COUNT).fill(0);
let _energyEnv = 0;
let _energyDisp = 0;

let _song = null;
let _cachedLineIdx = -1;
let _cachedW = 0;
let _cachedH = 0;
let _cachedUsableH = 0;
let _cachedScale = 0;
let _cachedLayout = null;

function isSpaceGlyph(g) {
  return g.text.trim().length === 0;
}

function isWordGlyph(g) {
  return g.text.length > 0 && !isSpaceGlyph(g) && ASCII_WORD_RE.test(g.text);
}

function isClosingPunct(g) {
  return g.text.length > 0 && CLOSING_PUNCT.indexOf(g.text) >= 0;
}

function tokenizeLine(song, line) {
  const tokens = [];
  let i = 0;
  while (i < line.glyphCount) {
    const g = song.glyphs[line.firstGlyph + i];
    const adv = g.normal.advance + LETTER_SPACING;
    if (isSpaceGlyph(g)) {
      tokens.push({ start: i, end: i + 1, isSpace: true, widthUnit: adv });
      i++;
      continue;
    }
    if (isWordGlyph(g)) {
      const start = i;
      let widthUnit = adv;
      i++;
      while (i < line.glyphCount) {
        const next = song.glyphs[line.firstGlyph + i];
        if (!isWordGlyph(next)) break;
        widthUnit += next.normal.advance + LETTER_SPACING;
        i++;
      }
      tokens.push({ start, end: i, isSpace: false, widthUnit });
      continue;
    }
    if (isClosingPunct(g) && tokens.length > 0 && !tokens[tokens.length - 1].isSpace) {
      const prev = tokens[tokens.length - 1];
      prev.end = i + 1;
      prev.widthUnit += adv;
      i++;
      continue;
    }
    tokens.push({ start: i, end: i + 1, isSpace: false, widthUnit: adv });
    i++;
  }
  return tokens;
}

function wrapTokens(song, line, tokens, font, maxWidth) {
  const rows = [];
  let inRow = false;
  let rowStart = 0;
  let rowEnd = 0;
  let rowWidth = 0;
  let pendingSpaceWidth = 0;

  for (let ti = 0; ti < tokens.length; ti++) {
    const tok = tokens[ti];
    const tokWidth = tok.widthUnit * font;
    if (tok.isSpace) {
      if (inRow) pendingSpaceWidth += tokWidth;
      continue;
    }
    if (tokWidth > maxWidth) {
      if (inRow) {
        rows.push({ start: rowStart, end: rowEnd, width: rowWidth });
        inRow = false;
        pendingSpaceWidth = 0;
      }
      for (let gi = tok.start; gi < tok.end; gi++) {
        const adv = (song.glyphs[line.firstGlyph + gi].normal.advance + LETTER_SPACING) * font;
        if (inRow && rowWidth + adv > maxWidth) {
          rows.push({ start: rowStart, end: rowEnd, width: rowWidth });
          rowStart = gi;
          rowEnd = gi + 1;
          rowWidth = adv;
        } else if (!inRow) {
          rowStart = gi;
          rowEnd = gi + 1;
          rowWidth = adv;
          inRow = true;
        } else {
          rowEnd = gi + 1;
          rowWidth += adv;
        }
      }
      continue;
    }
    if (inRow) {
      if (rowWidth + pendingSpaceWidth + tokWidth <= maxWidth) {
        rowWidth += pendingSpaceWidth + tokWidth;
        rowEnd = tok.end;
      } else {
        rows.push({ start: rowStart, end: rowEnd, width: rowWidth });
        rowStart = tok.start;
        rowEnd = tok.end;
        rowWidth = tokWidth;
      }
      pendingSpaceWidth = 0;
    } else {
      rowStart = tok.start;
      rowEnd = tok.end;
      rowWidth = tokWidth;
      inRow = true;
      pendingSpaceWidth = 0;
    }
  }
  if (inRow) {
    rows.push({ start: rowStart, end: rowEnd, width: rowWidth });
  }
  return rows;
}

function getLineLayout(song, lineIdx, line, w, usableH, scale, clamp) {
  if (
    _cachedLayout !== null &&
    _cachedLineIdx === lineIdx &&
    _cachedW === w &&
    _cachedUsableH === usableH &&
    _cachedScale === scale
  ) {
    return _cachedLayout;
  }

  const maxWidth = Math.max(80, w * 0.86);
  const maxBlockHeight = Math.max(60, usableH * 0.56);
  const tokens = tokenizeLine(song, line);

  let font = clamp(w * 0.055, 28, 76) * scale;
  let rows = wrapTokens(song, line, tokens, font, maxWidth);

  if (rows.length > 0) {
    let maxRowWidth = 0;
    for (let i = 0; i < rows.length; i++) {
      if (rows[i].width > maxRowWidth) maxRowWidth = rows[i].width;
    }
    const blockHeight = (rows.length - 1) * font * LINE_HEIGHT_RATIO + font;
    if (blockHeight > maxBlockHeight || maxRowWidth > maxWidth) {
      const hScale = blockHeight > maxBlockHeight ? maxBlockHeight / blockHeight : 1;
      const wScale = maxRowWidth > maxWidth ? maxWidth / maxRowWidth : 1;
      const shrink = Math.max(0.5, Math.min(hScale, wScale));
      if (shrink < 0.999) {
        font *= shrink;
        rows = wrapTokens(song, line, tokens, font, maxWidth);
      }
    }
  }

  _cachedLineIdx = lineIdx;
  _cachedW = w;
  _cachedUsableH = usableH;
  _cachedScale = scale;
  _cachedLayout = { font, rows };
  return _cachedLayout;
}

function onPrepare(song, api) {
  _song = song;
  _cachedLineIdx = -1;
  _cachedW = 0;
  _cachedH = 0;
  _cachedUsableH = 0;
  _cachedScale = 0;
  _cachedLayout = null;
}

function onFrame(frame, painter) {
  if (!_song) return;

  const intensity = frame.param(0, 0);
  const haloEnabled = frame.param(1, 0) > 0.5;
  const styleIdx = Math.round(frame.param(2, 0));
  const ar = frame.colorSrgb(3, 0);
  const ag = frame.colorSrgb(3, 1);
  const ab = frame.colorSrgb(3, 2);

  const w = painter.width;
  const h = painter.height;
  const t = frame.animationTime;
  const dt = frame.math.clamp(frame.deltaTime, 0.001, 0.05);

  // Two-stage exponential smoothing for halo energy across render frames.
  const eAtt = 1.0 - Math.exp(-dt / 0.04);
  const eRel = 1.0 - Math.exp(-dt / 0.24);
  const eFollow = 1.0 - Math.exp(-dt / 0.05);
  const eDiff = frame.energy - _energyEnv;
  _energyEnv += eDiff * (eDiff > 0.0 ? eAtt : eRel);
  if (_energyEnv < 0.0004) _energyEnv = 0.0;
  _energyDisp += (_energyEnv - _energyDisp) * eFollow;
  if (_energyDisp < 0.0004) _energyDisp = 0.0;
  const energy = _energyDisp;

  // Bloom halo ring on the dedicated bloom layer.
  painter.setBloom(haloEnabled ? 0.65 + intensity * 0.35 + energy * 0.45 : 0.0);
  if (haloEnabled) {
    painter.layer("bloom");
    const rad = Math.min(w, h) * (0.26 + energy * 0.08);
    const pulse = styleIdx === 1 ? 0.5 + 0.5 * Math.sin(t * 6.0) : 1.0;
    painter.ring(w * 0.5, h * 0.5, rad, 4.0 + energy * 8.0, ar, ag, ab, (0.35 + energy * 0.45) * pulse);
  }

  // Spectrum bars in background layer: logarithmic pooling + spatial smoothing + 2-stage attack/release.
  const maxBarIdx = BAR_COUNT - 1;
  for (let i = 0; i < BAR_COUNT; i++) {
    const start = _barEdges[i];
    const end = _barEdges[i + 1];
    let sum = 0.0;
    let peak = 0.0;
    for (let b = start; b < end; b++) {
      const v = frame.band(b);
      sum += v;
      if (v > peak) peak = v;
    }
    const avg = sum / (end - start);
    const tilt = 1.0 + 0.35 * (i / maxBarIdx);
    const combined = frame.math.clamp((avg * 0.65 + peak * 0.35) * tilt, 0.0, 1.0);
    _barRaw[i] = Math.pow(combined, 0.78);
  }

  const bAtt = 1.0 - Math.exp(-dt / 0.032);
  const bRel = 1.0 - Math.exp(-dt / 0.20);
  const bFollow = 1.0 - Math.exp(-dt / 0.042);

  painter.layer("background");
  const spanW = w * 0.76;
  const startX = (w - spanW) * 0.5;
  const stepX = spanW / BAR_COUNT;
  const barW = Math.max(2.5, stepX * 0.56);
  const barOffset = (stepX - barW) * 0.5;
  const barRadius = Math.min(3.0, barW * 0.5);
  const baseY = h * 0.78;
  for (let i = 0; i < BAR_COUNT; i++) {
    const prev = _barRaw[i > 0 ? i - 1 : i];
    const curr = _barRaw[i];
    const next = _barRaw[i < maxBarIdx ? i + 1 : i];
    const target = prev * 0.18 + curr * 0.64 + next * 0.18;
    const diff = target - _barEnv[i];
    let env = _barEnv[i] + diff * (diff > 0.0 ? bAtt : bRel);
    if (env < 0.0004) env = 0.0;
    _barEnv[i] = env;
    let disp = _barDisp[i] + (env - _barDisp[i]) * bFollow;
    if (disp < 0.0004) disp = 0.0;
    _barDisp[i] = disp;

    const bh = Math.max(4, disp * h * 0.24 * intensity);
    painter.rect(startX + i * stepX + barOffset, baseY - bh, barW, bh, ar, ag, ab, 0.22 + disp * 0.55, barRadius);
  }

  // Main lyric line.
  painter.layer("main");
  if (!frame.lyricsVisible) return;
  const lineIdx = frame.activeLine;
  if (lineIdx < 0 || lineIdx >= _song.lines.length) return;
  const line = _song.lines[lineIdx];
  if (line.glyphCount === 0) return;

  const usableH = painter.usableHeight > 0 ? painter.usableHeight : h;
  if (_cachedH !== h) {
    _cachedH = h;
    _cachedLayout = null;
  }
  const layout = getLineLayout(_song, lineIdx, line, w, usableH, frame.scale, frame.math.clamp);
  const rows = layout.rows;
  if (rows.length === 0) return;

  const font = layout.font;
  const lineStep = font * LINE_HEIGHT_RATIO;
  const blockHeight = (rows.length - 1) * lineStep + font;
  const startY = usableH * 0.46 - blockHeight * 0.5;
  const pr = frame.palette(1, 0), pg = frame.palette(1, 1), pb = frame.palette(1, 2);

  for (let ri = 0; ri < rows.length; ri++) {
    const row = rows[ri];
    let x = (w - row.width) * 0.5;
    const y = startY + ri * lineStep;

    for (let i = row.start; i < row.end; i++) {
      const gi = line.firstGlyph + i;
      const g = _song.glyphs[gi];
      const active = frame.stagePosition >= g.start && frame.stagePosition <= g.end;
      const lit = frame.stagePosition >= g.start;
      const lift = styleIdx === 2 ? Math.sin(t * 3.0 + i * 0.4) * 4.0 : 0.0;
      const r = active ? ar : lit ? pr : pr * 0.65;
      const gr = active ? ag : lit ? pg : pg * 0.65;
      const b = active ? ab : lit ? pb : pb * 0.65;
      const alpha = active ? 1.0 : lit ? 0.92 : 0.42;
      painter.glyph(gi, x, y + lift - (active ? 6.0 : 0.0), font, r, gr, b, alpha, false, 0, 0, active ? 2.5 : 0.0, 0, 1, 1);
      x += (g.normal.advance + LETTER_SPACING) * font;
    }
  }
}
