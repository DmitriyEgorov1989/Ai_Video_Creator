import assert from "node:assert/strict";
import test from "node:test";
import { loadInterFonts } from "../src/fonts.js";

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
