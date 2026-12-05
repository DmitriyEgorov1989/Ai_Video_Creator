import assert from "node:assert/strict";
import test from "node:test";
import {
  captionPresentation,
  paletteTokens,
  presentationZoomScale,
  transitionPresentation,
} from "../src/templates/presentation.js";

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

test("bounds presentation zoom before combining it with crop zoom", () => {
  assert.equal(presentationZoomScale(1.1, -1), 1.1);
  assert.equal(presentationZoomScale(1.1, 0.2), 1.32);
  assert.equal(presentationZoomScale(1.1, 1), 1.375);
});
