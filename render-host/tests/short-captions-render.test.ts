import assert from "node:assert/strict";
import test from "node:test";
import {execFile} from "node:child_process";
import {promisify} from "node:util";
import {mkdtemp, rm, stat} from "node:fs/promises";
import {tmpdir} from "node:os";
import {join} from "node:path";
import {renderRequest} from "../src/render.js";
import type {RenderRequest} from "../src/contracts.js";

const exec = promisify(execFile);

test("renders one-to-eight-frame faded captions with visible midpoints", {
  skip: process.env.SHORT_CAPTION_RENDER !== "1",
  timeout: 120_000,
}, async () => {
  const directory = await mkdtemp(join(tmpdir(), "short-captions-"));
  try {
    const source = join(directory, "source.mp4");
    const output = join(directory, "output.mp4");
    await exec("ffmpeg", ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=320x568:r=30:d=2", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", source]);
    const intervals = [[0, 1], [3, 5], [7, 10], [12, 16], [18, 23], [25, 31], [33, 40], [42, 50]]
      .map(([startFrame, endFrame]) => ({startFrame, endFrame}));
    const request: RenderRequest = {
      schemaVersion: 2, jobId: "short-captions", variantId: "test", outputPath: output,
      encoding: {videoBitrateBitsPerSecond: 2_000_000, audioBitrateBitsPerSecond: 128_000},
      assets: [{sourceAssetId: "master", videoPath: source, audioPath: null, frameRate: {numerator: 30, denominator: 1}}],
      plan: {
        schemaVersion: 3, jobId: "short-captions", variantId: "test", revisionId: "revision", analysisRevisionId: "analysis",
        output: {width: 320, height: 568, frameRate: {numerator: 30, denominator: 1}, durationFrames: 60},
        sources: [{originalAssetId: "original", masterAssetId: "master", durationMicroseconds: 2_000_000}],
        video: {clips: [{sourceAssetId: "master", source: {startMicroseconds: 0, endMicroseconds: 2_000_000},
          master: {startMicroseconds: 0, endMicroseconds: 2_000_000}, output: {startFrame: 0, endFrame: 60},
          crop: {preset: "fit", focalX: 0.5, focalY: 0.5, zoom: 1}, effects: []}]},
        effects: [], audio: {sourceGain: 0}, skills: [],
        captions: {words: intervals.map((output) => ({text: "TEST", output})),
          groups: intervals.map((output) => ({text: "TEST", words: [{text: "TEST", output}],
            output, maxLines: 1, highlight: "none", animation: "fade", placement: "bottomSafe"}))},
      },
    };

    await renderRequest(request);

    assert.ok((await stat(output)).size > 0);
    const probe = JSON.parse((await exec("ffprobe", ["-v", "error", "-show_streams", "-show_format", "-of", "json", output])).stdout);
    const video = probe.streams.find((stream: {codec_type: string}) => stream.codec_type === "video");
    assert.equal(video.codec_name, "h264");
    assert.equal(video.width, 320);
    assert.equal(video.height, 568);
    assert.equal(video.avg_frame_rate, "30/1");
    assert.equal(Number(video.duration), 2);
    assert.ok(Number(probe.format.duration) >= 2 && Number(probe.format.duration) <= 2.1, "Container padding must remain below 100 ms");
    await exec("ffmpeg", ["-nostdin", "-v", "error", "-xerror", "-i", output, "-f", "null", "-"]);
    const brightness = async (frame: number) => {
      const {stdout} = await exec("ffmpeg", ["-nostdin", "-v", "error", "-i", output,
        "-vf", `select=eq(n\\,${frame}),format=gray`, "-frames:v", "1", "-f", "rawvideo", "-"], {encoding: "buffer"});
      assert.equal(stdout.length, 320 * 568);
      return stdout.reduce((sum, value) => sum + value, 0);
    };
    const background = await brightness(55);
    for (const interval of intervals) {
      const duration = interval.endFrame - interval.startFrame;
      const peak = await brightness(interval.startFrame + Math.floor(duration / 2));
      assert.ok(peak > background, `Caption lasting ${duration} frames must be visible`);
      if (duration > 1) assert.ok(peak > await brightness(interval.startFrame), "Caption must fade in");
      if (duration >= 4) assert.ok(peak > await brightness(interval.endFrame - 1), "Caption must fade out");
    }
  } finally {
    await rm(directory, {recursive: true, force: true});
  }
});
