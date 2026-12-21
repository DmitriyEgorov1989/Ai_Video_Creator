import { getInfo } from "@remotion/google-fonts/Inter";
import { staticFile } from "remotion";

/** Loads the pinned Inter assets prepared at build time, including Cyrillic. */
export async function loadInterFonts(documentValue: Document, fontFaceType: typeof FontFace): Promise<void> {
  const info = getInfo();
  await Promise.all((["latin", "cyrillic"] as const).flatMap((subset) =>
    ["400", "600", "700", "800"].map(async (weight) => {
      const font = new fontFaceType("Inter", `url("${staticFile(`fonts/Inter-${subset}.woff2`)}")`, {
        weight,
        style: "normal",
        unicodeRange: info.unicodeRanges[subset],
      });
      await font.load();
      documentValue.fonts.add(font);
    }),
  ));
}
