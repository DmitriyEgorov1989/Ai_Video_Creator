import assert from "node:assert/strict";
import test from "node:test";
import {execFile} from "node:child_process";
import {promisify} from "node:util";
import {mkdtemp, readFile, rm} from "node:fs/promises";
import {tmpdir} from "node:os";
import {join, resolve} from "node:path";
import {renderRequest} from "../src/render.js";
import type {CaptionAppearance, EditPlanV7, RenderRequest} from "../src/contracts.js";

const exec = promisify(execFile);

test("V7 renders reference geometry, colors and timed word appearance", {
  skip: process.env.CAPTION_APPEARANCE_RENDER !== "1", timeout: 120_000,
}, async () => {
  const directory = await mkdtemp(join(tmpdir(), "caption-appearance-"));
  try {
    const source = join(directory, "source.mp4");
    const output = join(directory, "result.mp4");
    await exec("ffmpeg", ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=320x568:r=30:d=2", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", source]);
    const plan = JSON.parse(await readFile(resolve("../contracts/fixtures/edit-plan.v6.valid.json"), "utf8")) as EditPlanV7;
    plan.schemaVersion = 7;
    plan.output.width = 320;
    plan.output.height = 568;
    const appearance = JSON.parse(await readFile(resolve("../contracts/fixtures/caption-appearance.v1.valid.json"), "utf8")) as CaptionAppearance;
    appearance.recipe.topFraction = 0.1;
    appearance.recipe.heightFraction = 0.2;
    appearance.recipe.fontSizeHeightFraction = 0.08;
    appearance.recipe.foregroundRgb = "#00FF00";
    appearance.recipe.backgroundRgb = "#FFFFFF";
    appearance.recipe.backgroundOpacityFraction = 1;
    appearance.recipe.border = "None";
    appearance.highlightRgb = "#FF0000";
    appearance.fontPreset = "PTSerif";
    appearance.italic = true;
    appearance.confidenceFraction = 0;
    appearance.ownerApproval = {previewSha256: "a".repeat(64), approvedAt: "2026-12-24T12:00:00Z"};
    appearance.placements = [
      {startFraction: 0, endFraction: 0.5, leftFraction: 0.1, topFraction: 0.1, widthFraction: 0.8, heightFraction: 0.2},
      {startFraction: 0.5, endFraction: 1, leftFraction: 0.1, topFraction: 0.7, widthFraction: 0.8, heightFraction: 0.2},
    ];
    plan.captionAppearance = appearance;
    const words = [{text: "ONE", output: {startFrame: 0, endFrame: 30}}, {text: "TWO", output: {startFrame: 30, endFrame: 60}}];
    plan.captions = {words, groups: [{text: "ONE TWO", words, output: {startFrame: 0, endFrame: 60},
      maxLines: 2, highlight: "none", animation: "fade", placement: "bottomSafe"}]};
    const request: RenderRequest = {schemaVersion: 2, jobId: plan.jobId, variantId: plan.variantId, plan,
      assets: [{sourceAssetId: "master-1", videoPath: source, audioPath: null, frameRate: {numerator: 30, denominator: 1}}],
      outputPath: output, encoding: {videoBitrateBitsPerSecond: 2_000_000, audioBitrateBitsPerSecond: 128_000}};

    await renderRequest(request);

    const probe = JSON.parse((await exec("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_streams", "-show_format", "-of", "json", output])).stdout);
    assert.equal(probe.streams[0].codec_name, "h264");
    assert.equal(probe.streams[0].width, 320);
    assert.equal(probe.streams[0].height, 568);
    assert.equal(probe.streams[0].avg_frame_rate, "30/1");
    assert.equal(Number(probe.streams[0].duration), 2);
    assert.ok(Number(probe.format.size) > 0);
    await exec("ffmpeg", ["-nostdin", "-v", "error", "-xerror", "-i", output, "-f", "null", "-"]);
    const measure = async (frame: number) => {
      const {stdout} = await exec("ffmpeg", ["-nostdin", "-v", "error", "-i", output, "-vf", `select=eq(n\\,${frame}),format=rgb24`,
        "-frames:v", "1", "-f", "rawvideo", "-"], {encoding: "buffer"});
      assert.equal(stdout.length, 320 * 568 * 3);
      let red = 0, green = 0, outside = 0;
      const whiteRows = new Set<number>();
      for (let offset = 0; offset < stdout.length; offset += 3) {
        const r = stdout[offset], g = stdout[offset + 1], b = stdout[offset + 2];
        const isRed = r > 100 && g < 60 && b < 60;
        const isGreen = g > 100 && r < 60 && b < 60;
        if (isRed) red++;
        if (isGreen) green++;
        const y = Math.floor(offset / 3 / 320);
        if (r > 230 && g > 230 && b > 230) whiteRows.add(y);
        if ((isRed || isGreen) && (frame < 30 ? y < 54 || y > 172 : y < 395 || y > 513)) outside++;
      }
      return {red, green, outside, whiteRows: whiteRows.size};
    };
    const first = await measure(0);
    const second = await measure(45);
    assert.ok(first.red > 100, "First word must be visible immediately, without the legacy fade");
    assert.equal(first.green, 0, "Future words must stay hidden");
    assert.ok(second.red > 100 && second.green > 100, "Current word highlight must follow source word timings");
    assert.equal(first.outside + second.outside, 0, "Text must stay inside the reference caption band");
    assert.ok(first.whiteRows > 20 && first.whiteRows < 90, "A one-line card must fit its text instead of filling the entire caption area");
  } finally { await rm(directory, {recursive: true, force: true}); }
});
