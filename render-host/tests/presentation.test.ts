import assert from "node:assert/strict";
import test from "node:test";
import {readFile} from "node:fs/promises";
import {resolve} from "node:path";
import type {CaptionAppearance} from "../src/contracts.js";
import {
  captionPresentation,
  captionAppearancePresentation,
  captionTokenPresentation,
  fontFamilyForPreset,
  motionAtFrame,
  paletteTokens,
  presentationZoomScale,
  transitionPresentation,
  transitionPresentationV6,
} from "../src/templates/presentation.js";

test("maps V7 measured caption appearance instead of the default preset", async () => {
  const appearance = JSON.parse(await readFile(resolve("../contracts/fixtures/caption-appearance.v1.valid.json"), "utf8")) as CaptionAppearance;
  const style = captionAppearancePresentation(appearance, 1080, 1920);
  assert.equal(style.left, 108);
  assert.equal(style.top, 1248);
  assert.equal(style.width, 864);
  assert.equal(style.height, 288);
  assert.equal(style.fontSize, 76.8);
  assert.equal(style.fontFamily, "Montserrat");
  assert.equal(style.fontWeight, 700);
  assert.equal(style.textTransform, "uppercase");
  assert.equal(style.backgroundColor, "rgba(0,0,0,0)");
  assert.equal(style.WebkitTextStroke, "1.92px #000000");
  assert.equal(style.WebkitLineClamp, 1);
});

test("maps italic serif captions to the opening and body bands", async () => {
  const appearance = JSON.parse(await readFile(resolve("../contracts/fixtures/caption-appearance.v1.valid.json"), "utf8")) as CaptionAppearance;
  appearance.fontPreset = "PTSerif";
  appearance.italic = true;
  appearance.placements = [
    {startFraction: 0, endFraction: 0.2, leftFraction: 0.1, topFraction: 0.1, widthFraction: 0.8, heightFraction: 0.2},
    {startFraction: 0.2, endFraction: 1, leftFraction: 0.1, topFraction: 0.7, widthFraction: 0.8, heightFraction: 0.2},
  ];
  assert.equal(captionAppearancePresentation(appearance, 1080, 1920, 0.1).top, 192);
  const later = captionAppearancePresentation(appearance, 1080, 1920, 0.8);
  assert.equal(later.top, 1344);
  assert.equal(later.fontFamily, "PT Serif");
  assert.equal(later.fontStyle, "italic");
});

test("maps the closed V6 font preset to the bundled family", () => {
  assert.equal(fontFamilyForPreset("Inter"), "Inter");
});

test("maps measured V6 caption geometry to an exact border box", () => {
  const style = captionTokenPresentation({
    output: { startFrame: 0, endFrame: 30 },
    bbox: { x: 0.1, y: 0.7, width: 0.8, height: 0.15 },
    relativeSize: 0.08,
    band: "lower",
    casing: "upper",
  }, 1080, 1920);

  assert.equal(style.left, 108);
  assert.equal(style.top, 1344);
  assert.equal(style.width, 864);
  assert.equal(style.height, 288);
  assert.equal(style.fontSize, 153.6);
  assert.equal(style.textTransform, "uppercase");
  assert.equal(style.boxSizing, "border-box");
});

test("maps every V5 palette to distinct hardcoded tokens", () => {
  const palettes = ["Neutral", "Warm", "Cool", "Vibrant", "Muted"] as const;
  const tokens = palettes.map(paletteTokens);

  assert.equal(new Set(tokens.map((value) => JSON.stringify(value))).size, palettes.length);
  for (const token of tokens) {
    assert.match(token.background, /^#[0-9a-f]{6}$/i);
    assert.match(token.text, /^#[0-9a-f]{6}$/i);
    assert.match(token.accent, /^#[0-9a-f]{6}$/i);
  }
});

test("maps V5 caption layout and preset without accepting style input", () => {
  const colors = paletteTokens("Vibrant");

  assert.equal(captionPresentation("None", "emphasis", colors), null);
  assert.equal(captionPresentation("LowerThird", "none", colors), null);

  const lowerThird = captionPresentation("LowerThird", "minimal", colors);
  const center = captionPresentation("Center", "minimal", colors);
  const fullFrame = captionPresentation("FullFrame", "emphasis", colors);
  assert.ok(lowerThird && center && fullFrame);
  assert.notDeepEqual(lowerThird, center);
  assert.notDeepEqual(center, fullFrame);
  assert.equal(fullFrame.color, colors.text);
  assert.equal(fullFrame.borderColor, colors.accent);
});

test("maps transitions to distinct bounded frame-driven presentation", () => {
  const colors = paletteTokens("Neutral");

  assert.equal(transitionPresentation("Cut", 0, 6, colors), null);
  const dissolveStart = transitionPresentation("Dissolve", 0, 6, colors);
  const dissolveEnd = transitionPresentation("Dissolve", 5, 6, colors);
  const fade = transitionPresentation("Fade", 2, 6, colors);
  const wipe = transitionPresentation("Wipe", 2, 6, colors);
  assert.ok(dissolveStart && dissolveEnd && fade && wipe);
  assert.notEqual(dissolveStart.opacity, dissolveEnd.opacity);
  assert.equal(fade.backgroundColor, "#000000");
  assert.match(String(wipe.clipPath), /^inset\(/);
  assert.match(String(wipe.transform), /^translateX\(/);
  assert.notDeepEqual(dissolveStart, fade);
  assert.notDeepEqual(fade, wipe);
});

test("blends outgoing clip and frozen incoming preview only before a V6 boundary", () => {
  const transition = { boundaryFrame: 30, kind: "dissolve", durationFrames: 6, direction: "none" } as const;

  assert.equal(transitionPresentationV6(transition, 0), null);
  assert.equal(transitionPresentationV6({...transition, kind: "cut", durationFrames: 0}, 29), null);
  assert.deepEqual(transitionPresentationV6(transition, 27), {
    outgoing: {},
    incoming: { opacity: 0.6 },
  });
  assert.equal(transitionPresentationV6({...transition, kind: "fade"}, 27)?.backgroundColor, "#000000");
});

test("interpolates the V6 motion trajectory at the composition frame", () => {
  const keyframes = [
    { outputFrame: 0, scale: 1, panX: -0.1, panY: 0, easing: "linear" },
    { outputFrame: 10, scale: 1.2, panX: 0.1, panY: 0.2, easing: "linear" },
  ] as const;

  assert.deepEqual(motionAtFrame(keyframes, 5), { scale: 1.1, panX: 0, panY: 0.1 });
});

test("bounds presentation zoom before combining it with crop zoom", () => {
  assert.equal(presentationZoomScale(1.1, -1), 1.1);
  assert.equal(presentationZoomScale(1.1, 0.2), 1.32);
  assert.equal(presentationZoomScale(1.1, 1), 1.375);
});
