"use strict";

// Official LightRhymes sample plugin: 1:1 port of the former built-in Folia "tilt" mode.

const PUNCTUATION = "，。；！？、…·.,;!?";
const SPECIAL = "：:/／\\|｜~～";
const BOUNDARY_PAIRS = "「」『』《》【】｛｝［］[]（）()\"\"''";
const WESTERN_RE = /[a-zA-Z0-9]+(?:[a-zA-Z0-9'\-]*[a-zA-Z0-9]+)?(?:[\u0009-\u000d\u0020\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff]+[a-zA-Z0-9]+(?:[a-zA-Z0-9'\-]*[a-zA-Z0-9]+)?)+[.,;:!?。，；：！？]?[\u0009-\u000d\u0020\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff]*/g;

const CHAR_WHITESPACE = 1 << 0;
const CHAR_WORD_START = 1 << 1;
const CHAR_HAS_CJK = 1 << 2;
const CHAR_CATEGORY_SHIFT = 8;
const NON_SPACING_MARK = 5; // System.Globalization.UnicodeCategory.NonSpacingMark
const DECIMAL_DIGIT_NUMBER = 8; // System.Globalization.UnicodeCategory.DecimalDigitNumber

let _song = null;
let _layouts = [];

function isWhitespace(api, text, index) {
  return (api.classifyCodeUnit(text.charCodeAt(index)) & CHAR_WHITESPACE) !== 0;
}

function isDigit(api, text, index) {
  return (api.classifyCodeUnit(text.charCodeAt(index)) >>> CHAR_CATEGORY_SHIFT) === DECIMAL_DIGIT_NUMBER;
}

function isNonSpacingMark(api, text, index) {
  return (api.classifyCodeUnit(text.charCodeAt(index)) >>> CHAR_CATEGORY_SHIFT) === NON_SPACING_MARK;
}

function isWordStart(api, text, index) {
  return (api.classifyCodeUnit(text.charCodeAt(index)) & CHAR_WORD_START) !== 0;
}

function isCjkUnit(api, text, index) {
  return (api.classifyCodeUnit(text.charCodeAt(index)) & CHAR_HAS_CJK) !== 0;
}

function hasCjk(api, text) {
  for (let i = 0; i < text.length; i++) {
    if (isCjkUnit(api, text, i)) return true;
  }
  return false;
}

function trimFolia(api, text) {
  let start = 0;
  let end = text.length;
  while (start < end && isWhitespace(api, text, start)) start++;
  while (end > start && isWhitespace(api, text, end - 1)) end--;
  return text.slice(start, end);
}

function isEllipsis(api, text) {
  if (text.length === 0) return false;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (ch !== "." && ch !== "…" && ch !== "·" && ch !== "。" && !isWhitespace(api, text, i)) {
      return false;
    }
  }
  return true;
}

function random(seed, offset) {
  const value = Math.sin(seed * 1000 + offset) * 10000;
  return value - Math.floor(value);
}

function getLineCount(length, seed) {
  const score = (Math.log(length + 4) / Math.log(24)) * (random(seed, 1) * 0.6 + 0.7) * 0.75;
  return score < 0.45 ? 1 : score < 1.05 ? 2 : score < 1.7 ? 3 : 4;
}

function selectTilt(count, seed) {
  const candidates = [];
  for (let i = 0; i < count; i++) {
    if (random(seed, 100 + i) < 0.35) candidates.push(i);
  }
  return candidates.length === 0 ? -1 : candidates[Math.floor(random(seed, 200) * candidates.length)];
}

function splitByPunctuation(api, text, output) {
  let first = 0;
  for (let i = 0; i < text.length; i++) {
    if (PUNCTUATION.indexOf(text[i]) < 0) continue;
    do { i++; } while (i < text.length && PUNCTUATION.indexOf(text[i]) >= 0);
    while (i < text.length && isWhitespace(api, text, i)) i++;
    output.push(text.slice(first, i));
    first = i;
    i--;
  }
  if (first < text.length || text.length === 0) {
    output.push(text.slice(first));
  }
}

function splitByPairs(text, output) {
  const previousCount = output.length;
  const pending = [{ text, paired: false }];
  while (pending.length > 0) {
    const part = pending.pop();
    if (part.text.length === 0) continue;
    if (part.paired) {
      output.push(part.text);
      continue;
    }
    let bestOpen = part.text.length;
    let bestEnd = -1;
    for (let i = 0; i < BOUNDARY_PAIRS.length; i += 2) {
      const open = part.text.indexOf(BOUNDARY_PAIRS[i]);
      if (open < 0 || open > bestOpen) continue;
      const close = part.text.indexOf(BOUNDARY_PAIRS[i + 1], open + 1);
      if (close > open && (open < bestOpen || close + 1 > bestEnd)) {
        bestOpen = open;
        bestEnd = close + 1;
      }
    }
    if (bestEnd < 0) {
      output.push(part.text);
      continue;
    }
    pending.push({ text: part.text.slice(bestEnd), paired: false });
    if (bestEnd > bestOpen) {
      pending.push({ text: part.text.slice(bestOpen, bestEnd), paired: true });
    }
    pending.push({ text: part.text.slice(0, bestOpen), paired: false });
  }
  if (output.length - previousCount <= 1) {
    output.length = previousCount;
    output.push(text);
  }
}

function keepWesternBoundary(text, index) {
  const ch = text[index];
  return ch === "-" || (
    (ch === ":" || ch === "：" || ch === "/" || ch === "／" || ch === "|" || ch === "｜") &&
    (text.indexOf(ch) !== index || text.lastIndexOf(ch) !== index)
  );
}

function splitWesternBlocks(api, text, output) {
  if (!hasCjk(api, text)) {
    output.push(text);
    return;
  }
  let cursor = 0;
  WESTERN_RE.lastIndex = 0;
  let match;
  while ((match = WESTERN_RE.exec(text)) !== null) {
    const end = match.index + match[0].length;
    if (match.index > cursor && !keepWesternBoundary(text, match.index - 1)) {
      output.push(text.slice(cursor, match.index));
      cursor = match.index;
    }
    output.push(text.slice(cursor, end));
    cursor = end;
  }
  if (cursor < text.length) output.push(text.slice(cursor));
}

function splitCjkSpaces(api, text, output) {
  if (!hasCjk(api, text)) {
    output.push(text);
    return;
  }
  let start = 0;
  const previousCount = output.length;
  let inCjkBlock = false;
  for (let i = 0; i < text.length; i++) {
    const code = text.charCodeAt(i);
    if (isCjkUnit(api, text, i)) {
      inCjkBlock = true;
    } else if (
      (code >= 97 && code <= 122) ||
      (code >= 65 && code <= 90) ||
      (code >= 48 && code <= 57)
    ) {
      continue;
    } else if (
      i > start &&
      (text[i] === "\u3000" || (inCjkBlock && isWhitespace(api, text, i) && isCjkUnit(api, text, i - 1)))
    ) {
      output.push(text.slice(start, i + 1));
      start = i + 1;
      inCjkBlock = false;
    } else if (i === start && output.length > previousCount) {
      output[output.length - 1] += text[i];
      start++;
    }
  }
  if (start < text.length) {
    if (output.length > previousCount && trimFolia(api, text.slice(start)).length === 0) {
      output[output.length - 1] += text.slice(start);
    } else {
      output.push(text.slice(start));
    }
  }
}

function splitSpecialCharacters(text, output) {
  let first = 0;
  const previousCount = output.length;
  let parts = 0;
  for (let i = 0; i < text.length; i++) {
    if (SPECIAL.indexOf(text[i]) < 0) continue;
    const hasText = i > first;
    do { i++; } while (i < text.length && SPECIAL.indexOf(text[i]) >= 0);
    if (hasText) parts++;
    output.push(text.slice(first, i));
    first = i;
    i--;
  }
  if (first < text.length) {
    parts++;
    output.push(text.slice(first));
  }
  if (parts <= 1) {
    output.length = previousCount;
    output.push(text);
  }
}

function countWords(api, text) {
  const offsets = api.graphemeOffsets(text);
  const mid = text.length / 2;
  let bestDistance = Infinity;
  let bestOffset = -1;
  let wordCount = 0;
  let gi = 0;
  while (gi < offsets.length) {
    const start = offsets[gi];
    gi++;
    if (!isWordStart(api, text, start)) continue;
    const distance = Math.abs(start - mid);
    if (wordCount++ > 0 && distance < bestDistance) {
      bestDistance = distance;
      bestOffset = start;
    }
    while (gi < offsets.length) {
      const nextIdx = offsets[gi];
      const nextCh = text[nextIdx];
      const nextEnd = gi + 1 < offsets.length ? offsets[gi + 1] : text.length;
      if (isWordStart(api, text, nextIdx) || nextCh === "'" || nextCh === "-" || isNonSpacingMark(api, text, nextIdx)) {
        gi++;
      } else if ((nextCh === "." || nextCh === ",") && nextEnd < text.length && isDigit(api, text, nextEnd)) {
        gi += 2;
      } else {
        break;
      }
    }
  }
  return { wordCount, bestOffset };
}

function splitAtWordOrMiddle(api, sentences, timeSeed) {
  let candidateCount = 0;
  let bestIndex = -1;
  let bestOffset = -1;
  let bestScore = -Infinity;
  for (let i = 0; i < sentences.length; i++) {
    const text = sentences[i];
    if (text.length <= 2) continue;
    candidateCount++;
    const info = countWords(api, text);
    if (info.wordCount < 2) continue;
    const mid = text.length / 2;
    const score = (1 - Math.abs(info.bestOffset - mid) / mid) * 10 + info.wordCount;
    if (score > bestScore) {
      bestScore = score;
      bestIndex = i;
      bestOffset = info.bestOffset;
    }
  }
  if (candidateCount === 0) return false;
  if (bestIndex < 0) {
    let seed = 0;
    for (let i = 0; i < sentences.length; i++) {
      const s = sentences[i];
      for (let j = 0; j < s.length; j++) seed += s.charCodeAt(j);
    }
    const val = Math.sin(seed + sentences.length + timeSeed) * 10000;
    let pick = Math.floor((val - Math.floor(val)) * candidateCount);
    for (let i = 0; i < sentences.length; i++) {
      if (sentences[i].length > 2 && pick-- === 0) {
        bestIndex = i;
        bestOffset = Math.floor(sentences[i].length / 2);
        break;
      }
    }
  }
  const chosen = sentences[bestIndex];
  if (bestOffset > 0 && bestOffset < chosen.length) {
    const cu = chosen.charCodeAt(bestOffset);
    if (cu >= 0xdc00 && cu <= 0xdfff) bestOffset--;
  }
  if (bestOffset <= 0 || bestOffset >= chosen.length) return false;
  sentences.splice(bestIndex, 1, chosen.slice(0, bestOffset), chosen.slice(bestOffset));
  return true;
}

function splitSentences(api, text, target, timeSeed) {
  let sentences = [text];
  for (let level = 1; level <= 5 && sentences.length < target; level++) {
    const split = [];
    for (let i = 0; i < sentences.length; i++) {
      const sentence = sentences[i];
      switch (level) {
        case 1: splitByPunctuation(api, sentence, split); break;
        case 2: splitByPairs(sentence, split); break;
        case 3: splitWesternBlocks(api, sentence, split); break;
        case 4: splitCjkSpaces(api, sentence, split); break;
        case 5: splitSpecialCharacters(sentence, split); break;
      }
    }
    sentences = split;
  }
  while (sentences.length < target && splitAtWordOrMiddle(api, sentences, timeSeed)) {}
  while (sentences.length > target) {
    let best = 0;
    let length = 0x7fffffff;
    for (let i = 0; i + 1 < sentences.length; i++) {
      const combined = sentences[i].length + sentences[i + 1].length;
      if (combined < length) {
        length = combined;
        best = i;
      }
    }
    sentences[best] += sentences[best + 1];
    sentences.splice(best + 1, 1);
  }
  return sentences;
}

function getTextSegments(api, rows, tilt) {
  const segments = new Array(rows.length);
  let offset = 0;
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i];
    let leading = 0;
    while (leading < row.length && isWhitespace(api, row, leading)) leading++;
    segments[i] = {
      text: trimFolia(api, row.slice(leading)),
      offset: offset + leading,
      tilt: i === tilt,
      short: false
    };
    offset += row.length;
  }
  return segments;
}

function binarySearch(arr, value) {
  let lo = 0;
  let hi = arr.length - 1;
  while (lo <= hi) {
    const mid = (lo + hi) >>> 1;
    const v = arr[mid];
    if (v === value) return mid;
    if (v < value) lo = mid + 1;
    else hi = mid - 1;
  }
  return ~lo;
}

function buildAdvanceLookup(song, line) {
  const map = new Map();
  const end = line.firstGrapheme + line.graphemeCount;
  for (let i = line.firstGrapheme; i < end; i++) {
    const gr = song.graphemes[i];
    map.set(gr.utf16Start, gr.planAdvance);
  }
  return map;
}

function measureSegment(api, song, line, text, utf16Base, advMap, size) {
  let advance = 0;
  const nl = text.indexOf("\n");
  const slice = nl >= 0 ? text.slice(0, nl) : text;
  if (slice.length === 0) return 0;
  const offsets = api.graphemeOffsets(slice);
  for (let i = 0; i < offsets.length; i++) {
    const off = offsets[i];
    const absOff = utf16Base + off;
    let gAdv = advMap.get(absOff);
    if (gAdv === undefined) {
      // Fallback for slices created mid-grapheme: match by text element or default 0.6.
      gAdv = 0.6;
    }
    const next = advance + gAdv * size;
    if (off > 0 && next > 99999) break;
    advance = next;
  }
  return advance;
}

function measureWidest(api, song, line, segments, advMap, size) {
  let tilt = 0;
  let normal = 0;
  for (let i = 0; i < segments.length; i++) {
    const seg = segments[i];
    const measured = measureSegment(api, song, line, seg.text, seg.offset, advMap, size);
    if (seg.tilt) tilt = measured;
    else normal = Math.max(normal, measured);
  }
  return { tilt, normal };
}

function isLowSurrogate(ch) {
  return ch >= 0xdc00 && ch <= 0xdfff;
}

function isHighSurrogate(ch) {
  return ch >= 0xd800 && ch <= 0xdbff;
}

function onPrepare(song, api) {
  _song = song;
  _layouts = new Array(song.lines.length);
  const width = song.planWidth;
  const fontScale = song.planFontScale;
  const size = Math.max(width * 0.06875, 5.625 * 16 * fontScale);
  const available = Math.max(320, width) * 0.85;

  for (let li = 0; li < song.lines.length; li++) {
    const line = song.lines[li];
    const text = line.text;
    const seed = line.start;
    const advMap = buildAdvanceLookup(song, line);
    const trimmed = trimFolia(api, text);
    const count = isEllipsis(api, trimmed) ? 1 : getLineCount(trimmed.length, seed);
    let rows = splitSentences(api, text, count, seed);
    let segments = getTextSegments(api, rows, selectTilt(rows.length, seed));
    let w = measureWidest(api, song, line, segments, advMap, size);
    const tiltOverflow = w.tilt / available;
    const normalOverflow = w.normal / available;
    let multiplier = 1;

    if (Math.max(tiltOverflow, normalOverflow) > 1) {
      let extra = segments.length;
      if (Math.max(tiltOverflow, normalOverflow) >= 1.6) {
        const estimate = measureSegment(api, song, line, text, 0, advMap, size);
        extra = Math.min(4, Math.max(segments.length + 1, Math.ceil(estimate / (available * 1.4500000000000002))));
      }
      if (extra > segments.length) {
        rows = splitSentences(api, text, extra, seed);
        const tiltIdx = random(seed, 300) < 0.35 ? Math.floor(random(seed, 301) * rows.length) : -1;
        segments = getTextSegments(api, rows, tiltIdx);
        if (tiltIdx >= 0) {
          const measured = measureSegment(api, song, line, segments[tiltIdx].text, segments[tiltIdx].offset, advMap, size);
          if (measured > available) multiplier = Math.max(0.5, available / measured);
        } else {
          w = measureWidest(api, song, line, segments, advMap, size);
          if (w.normal > available) multiplier = Math.max(0.55, available / w.normal);
        }
      } else {
        multiplier = tiltOverflow >= normalOverflow
          ? Math.max(0.5, available / w.tilt)
          : Math.max(0.55, available / w.normal);
      }
    }

    if (
      segments.length >= 2 &&
      !segments[segments.length - 1].tilt &&
      segments[segments.length - 1].text.length <= 2 &&
      segments[segments.length - 1].text.length * 2 <= segments[segments.length - 2].text.length
    ) {
      segments[segments.length - 1].short = true;
    }

    const lineOffsets = api.graphemeOffsets(text);
    const outSegments = new Array(segments.length);
    for (let si = 0; si < segments.length; si++) {
      const seg = segments[si];
      if (seg.text.length > 0 && (isLowSurrogate(seg.text.charCodeAt(0)) || isHighSurrogate(seg.text.charCodeAt(seg.text.length - 1)))) {
        throw new Error("Tilt layout split a UTF-16 surrogate pair.");
      }
      let first = binarySearch(lineOffsets, seg.offset);
      if (first < 0) first = ~first;
      const segCount = seg.text.length === 0 ? 0 : api.graphemeOffsets(seg.text).length;
      const end = Math.min(first + segCount, line.glyphCount);
      outSegments[si] = { first, end, tilt: seg.tilt, short: seg.short };
      if (seg.tilt) {
        for (let gi = first; gi < end; gi++) {
          api.requestItalic(line.firstGlyph + gi);
        }
      }
    }

    _layouts[li] = {
      scale: api.planToSingle(multiplier),
      segments: outSegments
    };
  }
}

function onFrame(frame, painter) {
  if (!_song || !frame.lyricsVisible) return;
  const index = frame.activeLine;
  if (index < 0 || index >= _layouts.length) return;
  const line = _song.lines[index];
  const layout = _layouts[index];
  const time = frame.stagePosition;
  const fround = frame.math.fround;
  const bezier = frame.math.bezier;
  const clamp = frame.math.clamp;

  const pW = fround(painter.width);
  const pH = fround(painter.height);
  const font = fround(fround(clamp(fround(pW * fround(0.06875)), 50, 90)) * fround(frame.scale) * fround(layout.scale));
  const gap = pW >= 640 ? 16 : 12;

  let total = -gap;
  for (let i = 0; i < layout.segments.length; i++) {
    const seg = layout.segments[i];
    const sz = fround(font * (seg.short && !seg.tilt ? fround(1.18) : 1));
    total = fround(total + fround(sz * (seg.tilt ? fround(1.25) : fround(1.35))) + gap);
  }

  const p1r = frame.palette(1, 0), p1g = frame.palette(1, 1), p1b = frame.palette(1, 2);
  const p2r = frame.palette(3, 0), p2g = frame.palette(3, 1), p2b = frame.palette(3, 2);

  let y = fround(fround(pH - total) * fround(0.5));
  for (let si = 0; si < layout.segments.length; si++) {
    const seg = layout.segments[si];
    const sz = fround(font * (seg.short && !seg.tilt ? fround(1.18) : 1));
    const h = fround(sz * (seg.tilt ? fround(1.25) : fround(1.35)));
    if (seg.first >= seg.end) {
      y = fround(y + h + gap);
      continue;
    }

    const firstGlyph = _song.glyphs[line.firstGlyph + seg.first];
    const wordIdx = clamp(firstGlyph.wordIndex, line.firstWord, line.firstWord + line.wordCount - 1);
    const word = _song.words[wordIdx];
    const start = fround(word.start - 0.25);
    const presence = fround(bezier(0.25, 0.46, 0.45, 0.94, fround(fround(time - start) / (seg.tilt ? fround(0.6) : fround(0.55)))));
    const spacing = seg.tilt ? fround(0.15) : fround(0.08);

    let segWidth = 0;
    for (let i = seg.first; i < seg.end; i++) {
      const g = _song.glyphs[line.firstGlyph + i];
      const m = seg.tilt ? g.italic : g.normal;
      segWidth = fround(segWidth + fround(fround(m.advance + spacing) * sz));
    }

    let left = fround(fround(pW - segWidth) * fround(0.5));
    const cy = fround(y + fround(h * fround(0.5)));
    const groupScale = seg.tilt ? fround(fround(0.92) + fround(fround(0.08) * presence)) : 1;

    for (let i = seg.first; i < seg.end; i++) {
      const gi = line.firstGlyph + i;
      const g = _song.glyphs[gi];
      const m = seg.tilt ? g.italic : g.normal;
      const local = i - seg.first;
      const reveal = fround(bezier(0.25, 0.46, 0.45, 0.94, fround(fround(fround(time - start) - fround(local * (seg.tilt ? fround(0.05) : fround(0.04)))) / fround(0.5))));
      const elapsed = fround(time - g.start);
      const duration = fround(clamp(fround(g.end - g.start), fround(0.2), fround(0.9)));
      const pulse = elapsed < 0 ? 0
        : elapsed <= duration ? fround(Math.sin(fround(fround(elapsed / duration) * Math.PI)))
        : fround(fround(0.25) * fround(clamp(fround(fround(elapsed - duration) / fround(duration * fround(1.2))), 0, 1)));
      const glyphScale = fround(1 + fround(pulse * (seg.tilt ? fround(0.18) : fround(0.15))));
      const advance = fround(fround(m.advance + spacing) * sz);
      const dy = seg.tilt ? fround(fround((local % 2 === 0 ? -1 : 1) * fround(font / 6)) * fround(2 - reveal)) : 0;
      const cx = fround(left + fround(advance * fround(0.5)));
      const x = fround(cx - fround(fround(advance * glyphScale) * fround(0.5)));
      const top = fround(cy - fround(fround(m.lineHeight * sz * glyphScale) * fround(0.5)) + dy + fround(fround(1 - presence) * (seg.tilt ? 24 : 20)));

      const r = g.hasActiveColor ? g.activeR : (seg.tilt ? p2r : p1r);
      const gr = g.hasActiveColor ? g.activeG : (seg.tilt ? p2g : p1g);
      const b = g.hasActiveColor ? g.activeB : (seg.tilt ? p2b : p1b);

      const firstInst = painter.count;
      painter.glyph(gi, x, top, fround(sz * glyphScale), r, gr, b, fround(presence * reveal), seg.tilt, 0, 0, 0, 0, 1, 1);
      if (groupScale < 1) {
        painter.transformFrom(firstInst, fround(pW * fround(0.5)), cy, fround(pW * fround(0.5)), cy, groupScale, 0);
      }
      left = fround(left + advance);
    }
    y = fround(y + h + gap);
  }
}
