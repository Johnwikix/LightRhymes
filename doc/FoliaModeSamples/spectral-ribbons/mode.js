"use strict";

// Official LightRhymes sample plugin demonstrating custom HLSL shaders, Bloom, audio bands, and all 4 parameter types.

let _song = null;

function onPrepare(song, api) {
  _song = song;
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
  const energy = frame.energy;

  // Bloom halo ring on the dedicated bloom layer.
  painter.setBloom(haloEnabled ? 0.65 + intensity * 0.35 + energy * 0.45 : 0.0);
  if (haloEnabled) {
    painter.layer("bloom");
    const rad = Math.min(w, h) * (0.26 + energy * 0.08);
    const pulse = styleIdx === 1 ? 0.5 + 0.5 * Math.sin(t * 6.0) : 1.0;
    painter.ring(w * 0.5, h * 0.5, rad, 4.0 + energy * 8.0, ar, ag, ab, (0.35 + energy * 0.45) * pulse);
  }

  // Spectrum bars in background layer.
  painter.layer("background");
  const bars = 24;
  const spanW = w * 0.72;
  const startX = (w - spanW) * 0.5;
  const stepX = spanW / bars;
  const baseY = h * 0.78;
  for (let i = 0; i < bars; i++) {
    const band = frame.band(Math.min(511, i * 10));
    const bh = Math.max(4, band * h * 0.24 * intensity);
    painter.rect(startX + i * stepX + 2, baseY - bh, Math.max(3, stepX - 6), bh, ar, ag, ab, 0.22 + band * 0.55, 3);
  }

  // Main lyric line.
  painter.layer("main");
  if (!frame.lyricsVisible) return;
  const lineIdx = frame.activeLine;
  if (lineIdx < 0 || lineIdx >= _song.lines.length) return;
  const line = _song.lines[lineIdx];
  if (line.glyphCount === 0) return;

  const font = frame.math.clamp(w * 0.055, 36, 76) * frame.scale;
  let totalWidth = 0;
  for (let i = 0; i < line.glyphCount; i++) {
    totalWidth += (_song.glyphs[line.firstGlyph + i].normal.advance + 0.04) * font;
  }

  const pr = frame.palette(1, 0), pg = frame.palette(1, 1), pb = frame.palette(1, 2);
  let x = (w - totalWidth) * 0.5;
  const y = h * 0.46;

  for (let i = 0; i < line.glyphCount; i++) {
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
    x += (g.normal.advance + 0.04) * font;
  }
}
