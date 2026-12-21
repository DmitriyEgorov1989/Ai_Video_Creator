import { mkdir, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { getInfo } from "@remotion/google-fonts/Inter";

// URLs come from the already pinned package, not the current Google Fonts CSS API.
const info = getInfo();
const directory = fileURLToPath(new URL("../public/fonts/", import.meta.url));
await mkdir(directory, { recursive: true });
for (const subset of ["latin", "cyrillic"]) {
  const url = info.fonts.normal["400"][subset];
  if (["600", "700", "800"].some((weight) => info.fonts.normal[weight][subset] !== url)) {
    throw new Error("Pinned Inter weights no longer share a variable font asset.");
  }
  const response = await fetch(url, { signal: AbortSignal.timeout(60_000) });
  if (!response.ok) throw new Error(`Font download failed: HTTP ${response.status}`);
  const bytes = Buffer.from(await response.arrayBuffer());
  if (bytes.subarray(0, 4).toString("ascii") !== "wOF2") throw new Error("Expected WOFF2 font bytes.");
  await writeFile(new URL(`../public/fonts/Inter-${subset}.woff2`, import.meta.url), bytes);
}
const license = await fetch("https://raw.githubusercontent.com/google/fonts/main/ofl/inter/OFL.txt", {
  signal: AbortSignal.timeout(60_000),
});
if (!license.ok) throw new Error(`Font license download failed: HTTP ${license.status}`);
await writeFile(new URL("../public/fonts/OFL.txt", import.meta.url), await license.text());
console.error("Prepared local Inter latin/Cyrillic fonts and OFL license.");
