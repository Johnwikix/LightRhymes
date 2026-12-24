// LightRhymes Folia (辞曲新境) Community Lyric Mode Plugin API v1
// Engine: QuickJS-ng v0.19.0 (ES2023 subset, strict mode, sandboxed — no eval/Function/WASM/timers/IO/Promise)

interface FoliaMath {
  clamp(x: number, lo: number, hi: number): number;
  ease(x: number): number;
  bezier(x1: number, y1: number, x2: number, y2: number, value: number): number;
  random(seed: number, offset?: number): number;
  fround(value: number): number;
}

interface FoliaMetric {
  readonly advance: number;
  readonly planAdvance: number;
  readonly width: number;
  readonly height: number;
  readonly bearingX: number;
  readonly bearingY: number;
  readonly canvasCenterY: number;
  readonly lineHeight: number;
  readonly alphabeticBaseline: number;
}

interface FoliaGlyph {
  readonly index: number;
  readonly text: string;
  readonly wordIndex: number;
  readonly indexInLine: number;
  readonly start: number;
  readonly end: number;
  readonly offset: number;
  readonly normal: FoliaMetric;
  readonly italic: FoliaMetric;
  readonly hasItalic: boolean;
  readonly hasActiveColor: boolean;
  readonly activeR: number;
  readonly activeG: number;
  readonly activeB: number;
}

interface FoliaWord {
  readonly index: number;
  readonly start: number;
  readonly end: number;
  readonly text: string;
  readonly firstGlyph: number;
  readonly glyphCount: number;
}

interface FoliaGrapheme {
  readonly utf16Start: number;
  readonly utf16Length: number;
  readonly planAdvance: number;
}

interface FoliaLine {
  readonly index: number;
  readonly start: number;
  readonly end: number;
  readonly renderEnd: number;
  readonly text: string;
  readonly translation: string;
  readonly firstWord: number;
  readonly wordCount: number;
  readonly firstGlyph: number;
  readonly glyphCount: number;
  readonly firstTranslationGlyph: number;
  readonly translationGlyphCount: number;
  readonly firstGrapheme: number;
  readonly graphemeCount: number;
  readonly enter: number;
  readonly exit: number;
  readonly hold: number;
  readonly width: number;
  readonly translationWidth: number;
  readonly timingMode: number;
  readonly wordSynced: boolean;
  readonly isChorus: boolean;
}

interface FoliaSong {
  readonly duration: number;
  readonly title: string;
  readonly artist: string;
  readonly width: number;
  readonly height: number;
  readonly scale: number;
  readonly bottomInset: number;
  readonly planWidth: number;
  readonly planFontScale: number;
  readonly lines: readonly FoliaLine[];
  readonly words: readonly FoliaWord[];
  readonly glyphs: readonly FoliaGlyph[];
  readonly graphemes: readonly FoliaGrapheme[];
  param(slot: number, component?: number): number;
  palette(index: number, component: number): number;
}

interface FoliaPrepareApi {
  readonly math: FoliaMath;
  requestItalic(glyphIndex: number): void;
  graphemeOffsets(text: string): number[];
  planFloat(value: number): number;
  planToSingle(value: number): number;
  classifyCodeUnit(codeUnit: number): number;
  isWhitespace(codeUnit: number): boolean;
  isWordStart(codeUnit: number): boolean;
  unicodeCategory(codeUnit: number): number;
}

interface FoliaFrame {
  readonly position: number;
  readonly stagePosition: number;
  readonly animationTime: number;
  readonly ambientTime: number;
  readonly handoffTime: number;
  readonly deltaTime: number;
  readonly anchorLine: number;
  readonly activeLine: number;
  readonly playing: boolean;
  readonly lyricsVisible: boolean;
  readonly lyricsPending: boolean;
  readonly seek: boolean;
  readonly layoutReset: boolean;
  readonly width: number;
  readonly height: number;
  readonly scale: number;
  readonly bottomInset: number;
  readonly pixelsPerDip: number;
  readonly energy: number;
  readonly bass: number;
  readonly hdr: boolean;
  readonly renderWidth: number;
  readonly renderHeight: number;
  readonly hasCover: boolean;
  readonly lightTheme: boolean;
  readonly math: FoliaMath;
  band(index: number): number;
  feature(index: number): number;
  param(slot: number, component?: number): number;
  palette(index: number, component: number): number;
  colorSrgb(slot: number, component: number): number;
}

type FoliaLayerName = "background" | "bloom" | "main" | "hud";

interface FoliaPainter {
  readonly width: number;
  readonly height: number;
  readonly bottomInset: number;
  readonly usableHeight: number;
  readonly count: number;
  readonly remaining: number;
  layer(name: FoliaLayerName): void;
  glyph(
    glyphIndex: number,
    x: number, y: number, font: number,
    r: number, g: number, b: number, alpha: number,
    italic?: boolean, rotation?: number, blur?: number, glow?: number,
    shear?: number, reveal?: number, paperWhite?: number
  ): boolean;
  glyphCentered(
    glyphIndex: number,
    cx: number, cy: number, font: number,
    r: number, g: number, b: number, alpha: number,
    italic?: boolean, rotation?: number, glow?: number, letterSpacing?: number, paperWhite?: number
  ): boolean;
  glyphQuad(
    glyphIndex: number,
    ax: number, ay: number, bx: number, by: number,
    dx: number, dy: number, ex: number, ey: number,
    wa: number, wb: number, wd: number, we: number,
    r: number, g: number, b: number, alpha: number,
    italic?: boolean, glow?: number, additive?: boolean, paperWhite?: number
  ): boolean;
  text(
    firstGlyph: number, count: number,
    x: number, y: number, font: number,
    r: number, g: number, b: number, alpha: number,
    spacing?: number, italic?: boolean
  ): number;
  rect(
    x: number, y: number, w: number, h: number,
    r: number, g: number, b: number, alpha: number,
    radius?: number, rotation?: number
  ): boolean;
  circle(cx: number, cy: number, radius: number, r: number, g: number, b: number, alpha: number): boolean;
  ring(cx: number, cy: number, radius: number, stroke: number, r: number, g: number, b: number, alpha: number): boolean;
  line(x1: number, y1: number, x2: number, y2: number, thickness: number, r: number, g: number, b: number, alpha: number): boolean;
  triangle(ax: number, ay: number, bx: number, by: number, cx: number, cy: number, r: number, g: number, b: number, alpha: number): boolean;
  cover(x: number, y: number, w: number, h: number, alpha: number, radius?: number, contain?: boolean): boolean;
  transformFrom(first: number, pivotX: number, pivotY: number, posX: number, posY: number, scale: number, rotation: number): void;
  affineFrom(first: number, m11: number, m12: number, m21: number, m22: number, m31: number, m32: number): void;
  fadeFrom(first: number, alpha: number, blur?: number): void;
  railMaskFrom(first: number, top: number, bottom: number): void;
  setBloom(strength: number): void;
}

declare function onPrepare(song: FoliaSong, api: FoliaPrepareApi): void;
declare function onFrame(frame: FoliaFrame, painter: FoliaPainter): void;
