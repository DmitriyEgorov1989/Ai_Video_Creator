import { getInfo } from "@remotion/google-fonts/Inter";
import { getInfo as getMontserrat } from "@remotion/google-fonts/Montserrat";
import { getInfo as getRobotoCondensed } from "@remotion/google-fonts/RobotoCondensed";
import { getInfo as getPTSerif } from "@remotion/google-fonts/PTSerif";
import { staticFile } from "remotion";

/** Loads every closed caption preset from pinned local assets, including Cyrillic. */
export async function loadCaptionFonts(documentValue: Document, fontFaceType: typeof FontFace): Promise<void> {
  for (const [preset, info] of [["Inter", getInfo()], ["Montserrat", getMontserrat()], ["RobotoCondensed", getRobotoCondensed()]] as const) {
    await Promise.all((["latin", "cyrillic"] as const).flatMap(subset =>
      ["400", "500", "600", "700", "800"].map(async weight => {
        const font = new fontFaceType(info.fontFamily, `url("${staticFile(`fonts/${preset}-${subset}.woff2`)}")`,
          {weight, style: "normal", unicodeRange: info.unicodeRanges[subset]});
        await font.load();
        documentValue.fonts.add(font);
      })));
  }
  const serif = getPTSerif();
  await Promise.all((["normal", "italic"] as const).flatMap(style => (["400", "700"] as const).flatMap(weight =>
    (["latin", "cyrillic"] as const).map(async subset => {
      const font = new fontFaceType(serif.fontFamily, `url("${staticFile(`fonts/PTSerif-${style}-${weight}-${subset}.woff2`)}")`,
        {weight, style, unicodeRange: serif.unicodeRanges[subset]});
      await font.load(); documentValue.fonts.add(font);
    }))));
}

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
