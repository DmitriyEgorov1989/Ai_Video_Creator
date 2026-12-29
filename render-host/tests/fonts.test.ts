import assert from "node:assert/strict";
import test from "node:test";
import { loadInterFonts, loadCaptionFonts } from "../src/fonts.js";

test("V7 caption fonts include all closed presets and medium weight offline", async () => {
  const faces: Array<{family: string; source: string; weight?: string; style?: string}> = [];
  class LocalFontFace {
    constructor(family: string, source: string, descriptors?: FontFaceDescriptors) { faces.push({family, source, weight: descriptors?.weight, style: descriptors?.style}); }
    async load() { return this; }
  }
  await loadCaptionFonts({fonts: {add() {}}} as unknown as Document, LocalFontFace as unknown as typeof FontFace);
  assert.equal(faces.length, 38);
  assert.deepEqual([...new Set(faces.map(face => face.family))].sort(), ["Inter", "Montserrat", "PT Serif", "Roboto Condensed"]);
  for (const face of faces) {
    assert.ok(!face.source.includes("https:"));
    assert.match(face.source, /fonts\/((Inter|Montserrat|RobotoCondensed)-(latin|cyrillic)|PTSerif-(normal|italic)-(400|700)-(latin|cyrillic))\.woff2/);
  }
  assert.equal(faces.filter(face => face.weight === "500").length, 6);
  assert.equal(faces.filter(face => face.family === "PT Serif" && face.style === "italic").length, 4);
});

test("caption fonts load latin and Cyrillic weights from local assets without Google requests", async () => {
  const loaded: Array<{ family: string; source: string; weight: string | undefined }> = [];
  const added: FontFace[] = [];
  class LocalFontFace {
    constructor(family: string, source: unknown, descriptors?: FontFaceDescriptors) {
      assert.equal(typeof source, "string");
      loaded.push({ family, source: source as string, weight: descriptors?.weight });
    }
    async load() { return this; }
  }
  const documentValue = { fonts: { add: (font: FontFace) => added.push(font) } } as unknown as Document;

  await loadInterFonts(documentValue, LocalFontFace as unknown as typeof FontFace);

  assert.equal(added.length, 8);
  assert.deepEqual(loaded.map((font) => font.weight).sort(), ["400", "400", "600", "600", "700", "700", "800", "800"]);
  for (const font of loaded) {
    assert.equal(font.family, "Inter");
    assert.match(font.source, /^url\("\/.*fonts\/Inter-(latin|cyrillic)\.woff2"\)$/);
    assert.ok(!font.source.includes("https:"));
  }
});
