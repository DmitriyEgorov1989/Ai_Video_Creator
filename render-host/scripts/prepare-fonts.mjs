import { mkdir, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { getInfo } from "@remotion/google-fonts/Inter";
import { getInfo as getMontserrat } from "@remotion/google-fonts/Montserrat";
import { getInfo as getRobotoCondensed } from "@remotion/google-fonts/RobotoCondensed";
import { getInfo as getPTSerif } from "@remotion/google-fonts/PTSerif";

// URLs come from the already pinned package, not the current Google Fonts CSS API.
const directory = fileURLToPath(new URL("../public/fonts/", import.meta.url));
await mkdir(directory, { recursive: true });
for (const [name, info] of [["Inter", getInfo()], ["Montserrat", getMontserrat()], ["RobotoCondensed", getRobotoCondensed()]]) {
for (const subset of ["latin", "cyrillic"]) {
  const url = info.fonts.normal["400"][subset];
  if (["500", "600", "700", "800"].some((weight) => info.fonts.normal[weight][subset] !== url)) {
    throw new Error("Pinned caption weights no longer share a variable font asset.");
  }
  const response = await fetch(url, { signal: AbortSignal.timeout(60_000) });
  if (!response.ok) throw new Error(`Font download failed: HTTP ${response.status}`);
  const bytes = Buffer.from(await response.arrayBuffer());
  if (bytes.subarray(0, 4).toString("ascii") !== "wOF2") throw new Error("Expected WOFF2 font bytes.");
  await writeFile(new URL(`../public/fonts/${name}-${subset}.woff2`, import.meta.url), bytes);
}
const license = await fetch(`https://raw.githubusercontent.com/google/fonts/main/ofl/${name.toLowerCase()}/OFL.txt`, {
  signal: AbortSignal.timeout(60_000),
});
if (!license.ok) throw new Error(`Font license download failed: HTTP ${license.status}`);
await writeFile(new URL(`../public/fonts/${name}-OFL.txt`, import.meta.url), await license.text());
}
const serif = getPTSerif();
for (const style of ["normal", "italic"]) {
  for (const weight of ["400", "700"]) {
    for (const subset of ["latin", "cyrillic"]) {
      const response = await fetch(serif.fonts[style][weight][subset], {signal: AbortSignal.timeout(60_000)});
      if (!response.ok) throw new Error(`Font download failed: HTTP ${response.status}`);
      const bytes = Buffer.from(await response.arrayBuffer());
      if (bytes.subarray(0, 4).toString("ascii") !== "wOF2") throw new Error("Expected WOFF2 font bytes.");
      await writeFile(new URL(`../public/fonts/PTSerif-${style}-${weight}-${subset}.woff2`, import.meta.url), bytes);
    }
  }
}
const serifLicense = await fetch("https://raw.githubusercontent.com/google/fonts/main/ofl/ptserif/OFL.txt", {signal: AbortSignal.timeout(60_000)});
if (!serifLicense.ok) throw new Error(`Font license download failed: HTTP ${serifLicense.status}`);
await writeFile(new URL("../public/fonts/PTSerif-OFL.txt", import.meta.url), await serifLicense.text());
console.error("Prepared local caption latin/Cyrillic fonts and OFL licenses.");
