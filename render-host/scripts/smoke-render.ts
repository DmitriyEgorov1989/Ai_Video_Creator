import { execFile, spawn } from "node:child_process";
import { promisify } from "node:util";
import assert from "node:assert/strict";
import { mkdir, rm, stat, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { renderRequest } from "../src/render.js";
import type { CaptionPreset, EditPlanV5, EditPlanV6, RenderRequest } from "../src/contracts.js";

const execFileAsync = promisify(execFile);
const directory = resolve(".smoke");
const sourceA = join(directory, "source-a.mp4");
const sourceB = join(directory, "source-b.mp4");
const output = join(directory, "multi-source-audio.mp4");

await rm(directory, { recursive: true, force: true });
await mkdir(directory, { recursive: true });
await execFileAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=red:s=320x568:d=1", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=1", "-shortest", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", sourceA]);
await execFileAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=blue:s=320x568:d=2", "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=1", "-f", "lavfi", "-i", "sine=frequency=1320:sample_rate=48000:duration=1", "-filter_complex", "[1:a][2:a]concat=n=2:v=0:a=1[a]", "-map", "0:v", "-map", "[a]", "-shortest", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", sourceB]);

const request: RenderRequest = {
  schemaVersion: 2,
  jobId: "smoke-job",
  variantId: "smoke-variant",
  outputPath: output,
  encoding: { videoBitrateBitsPerSecond: 4_000_000, audioBitrateBitsPerSecond: 128_000 },
  assets: [
    { sourceAssetId: "master-1", videoPath: sourceA, audioPath: sourceA, frameRate: { numerator: 25, denominator: 1 } },
    { sourceAssetId: "master-2", videoPath: sourceB, audioPath: sourceB, frameRate: { numerator: 25, denominator: 1 } },
  ],
  plan: {
    schemaVersion: 3,
    jobId: "smoke-job",
    variantId: "smoke-variant",
    revisionId: "revision-1",
    analysisRevisionId: "analysis-1",
    output: { width: 320, height: 568, frameRate: { numerator: 30, denominator: 1 }, durationFrames: 60 },
    sources: [
      { originalAssetId: "original-1", masterAssetId: "master-1", durationMicroseconds: 1_000_000 },
      { originalAssetId: "original-2", masterAssetId: "master-2", durationMicroseconds: 2_000_000 },
    ],
    video: { clips: [
      { sourceAssetId: "master-1", source: { startMicroseconds: 0, endMicroseconds: 1_000_000 }, master: { startMicroseconds: 0, endMicroseconds: 1_000_000 }, output: { startFrame: 0, endFrame: 30 }, crop: { preset: "fill", focalX: 0.5, focalY: 0.5, zoom: 1 }, effects: [] },
      { sourceAssetId: "master-2", source: { startMicroseconds: 0, endMicroseconds: 1_000_000 }, master: { startMicroseconds: 0, endMicroseconds: 1_000_000 }, output: { startFrame: 30, endFrame: 60 }, crop: { preset: "fill", focalX: 0.5, focalY: 0.5, zoom: 1 }, effects: [] },
    ] },
    effects: [],
    captions: { words: [] },
    audio: { sourceGain: 1 },
    skills: [],
  },
};

await writeFile(join(directory, "request.json"), JSON.stringify(request, null, 2));
await renderRequest(request);
await verifyMp4(request, 2);
const firstPixel = await readPixel(output, 0.25);
const secondPixel = await readPixel(output, 1.25);
assert.ok(firstPixel[0] > firstPixel[2] * 2, `Expected red first source, got ${firstPixel.join(",")}`);
assert.ok(secondPixel[2] > secondPixel[0] * 2, `Expected blue second source, got ${secondPixel.join(",")}`);
const first440 = await bandVolume(output, 0.1, 0.7, 440);
const first880 = await bandVolume(output, 0.1, 0.7, 880);
const second880 = await bandVolume(output, 1.1, 0.7, 880);
const removed1320 = await bandVolume(output, 1.1, 0.7, 1320);
assert.ok(first440 > first880 + 10, `Expected 440 Hz in first clip: ${first440} dB vs ${first880} dB`);
assert.ok(second880 > removed1320 + 10, `Expected 880 Hz and no removed 1320 Hz: ${second880} dB vs ${removed1320} dB`);

const presentationCases = [
  { name: "none-cut", palette: "Neutral", layout: "None", preset: "none", transition: "Cut" },
  { name: "minimal-dissolve", palette: "Warm", layout: "LowerThird", preset: "minimal", transition: "Dissolve" },
  { name: "emphasis-fade", palette: "Cool", layout: "Center", preset: "emphasis", transition: "Fade" },
  { name: "emphasis-wipe", palette: "Muted", layout: "FullFrame", preset: "emphasis", transition: "Wipe" },
] as const;
const presentationPixels: Buffer[] = [];

for (const smokeCase of presentationCases) {
  const presentationRequest = createPresentationRequest(smokeCase);
  await writeFile(join(directory, `${smokeCase.name}.request.json`), JSON.stringify(presentationRequest, null, 2));
  await renderRequest(presentationRequest);
  await verifyMp4(presentationRequest, 0.8);
  presentationPixels.push(await readPixel(presentationRequest.outputPath, 0.03));
}

const v6Request = createV6Request();
await writeFile(join(directory, "style-v6.request.json"), JSON.stringify(v6Request, null, 2));
await renderRequest(v6Request);
await verifyMp4(v6Request, 0.8);
const v6FirstPixel = await readPixel(v6Request.outputPath, 0.03);
const v6TransitionPixel = await readPixel(v6Request.outputPath, 0.3);
const v6IncomingPixel = await readPixel(v6Request.outputPath, 0.6);
assert.ok(v6FirstPixel[0] > v6FirstPixel[2] * 2, `Expected no transition on frame 0, got ${v6FirstPixel.join(",")}`);
assert.ok(v6TransitionPixel[0] > 30 && v6TransitionPixel[2] > 30, `Expected outgoing/incoming transition mix, got ${v6TransitionPixel.join(",")}`);
assert.ok(v6IncomingPixel[2] > v6IncomingPixel[0] * 2, `Expected incoming clip after transition, got ${v6IncomingPixel.join(",")}`);

// V6 projectionVersion 1 previews a frozen incoming first frame, then starts playback at the boundary.
// A moving white stripe distinguishes this documented preview from a two-moving-clip crossfade.
const motionSource = join(directory, "moving-stripe.mp4");
await execFileAsync("ffmpeg", ["-y", "-f", "lavfi", "-i", "color=c=blue:s=320x568:r=30:d=1", "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=1",
  "-vf", "format=rgb24,geq=r='if(lt(abs(X-(40+N*8)),8),255,0)':g='if(lt(abs(X-(40+N*8)),8),255,0)':b=255,format=yuv420p",
  "-shortest", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", motionSource]);
assert.ok((await readPixel(motionSource, 0, "crop=8:8:36:96"))[1] > 200, "Motion fixture must start with a white stripe at x=40");
assert.ok((await readPixel(motionSource, 4 / 30, "crop=8:8:36:96"))[1] < 30, "Motion fixture stripe must move away by frame 4");
for (const kind of ["dissolve", "fade", "wipe"] as const) {
  const motionRequest = createV6Request();
  assert.equal(motionRequest.schemaVersion, 2);
  const motionPlan = motionRequest.plan as EditPlanV6;
  motionRequest.outputPath = join(directory, `style-v6-motion-${kind}.mp4`);
  motionRequest.assets[1] = {sourceAssetId: "master-2", videoPath: motionSource, audioPath: motionSource, frameRate: {numerator: 30, denominator: 1}};
  motionPlan.styleExecution.transitions = [{boundaryFrame: 12, kind, durationFrames: 6, direction: kind === "wipe" ? "left" : "none"}];
  motionPlan.captions.words = [];
  motionPlan.styleExecution.captionTokens = [];
  motionPlan.presentation.captions = {layout: "None", preset: "none"};
  for (const shot of motionPlan.styleExecution.shots) {
    shot.motionPreset = "static";
    shot.motionKeyframes = [shot.output.startFrame, shot.output.endFrame - 1].map((outputFrame) => ({outputFrame, scale: 1, panX: 0, panY: 0, easing: "linear"}));
  }
  await renderRequest(motionRequest);
  await verifyMp4(motionRequest, 0.8);
  for (const frame of [10, 11, 12]) {
    const pixel = await readPixel(motionRequest.outputPath, frame / 30, "crop=20:20:125:320");
    assert.ok(pixel[1] > 100, `${kind}: expected frozen incoming stripe at frame ${frame}, got ${pixel.join(",")}`);
  }
  const movingPixel = await readPixel(motionRequest.outputPath, 14 / 30, "crop=20:20:125:320");
  assert.ok(movingPixel[1] < 30, `${kind}: incoming stripe must move after boundary, got ${movingPixel.join(",")}`);
}

for (let index = 1; index < presentationPixels.length; index += 1) {
  const difference = presentationPixels[index].reduce(
    (total, value, channel) => total + Math.abs(value - presentationPixels[0][channel]),
    0,
  );
  assert.ok(difference > 20, `Expected ${presentationCases[index].transition} pixels to differ from Cut, got delta ${difference}`);
}
console.error(`Smoke render completed: ${5 + presentationCases.length} verified MP4 outputs in ${directory}`);

function createPresentationRequest(smokeCase: {
  name: string;
  palette: EditPlanV5["presentation"]["palette"];
  layout: EditPlanV5["presentation"]["captions"]["layout"];
  preset: CaptionPreset;
  transition: EditPlanV5["presentation"]["transition"]["kind"];
}): RenderRequest {
  const jobId = `smoke-${smokeCase.name}`;
  const plan: EditPlanV5 = {
    schemaVersion: 5,
    jobId,
    variantId: smokeCase.name,
    revisionId: "revision-1",
    analysisRevisionId: "analysis-1",
    output: { width: 320, height: 568, frameRate: { numerator: 30, denominator: 1 }, durationFrames: 24 },
    sources: [
      { originalAssetId: "original-1", masterAssetId: "master-1", durationMicroseconds: 1_000_000 },
      { originalAssetId: "original-2", masterAssetId: "master-2", durationMicroseconds: 2_000_000 },
    ],
    video: { clips: [
      { sourceAssetId: "master-1", source: { startMicroseconds: 0, endMicroseconds: 400_000 }, master: { startMicroseconds: 0, endMicroseconds: 400_000 }, output: { startFrame: 0, endFrame: 12 }, crop: { preset: "fill", focalX: 0.5, focalY: 0.5, zoom: 1 }, effects: [] },
      { sourceAssetId: "master-2", source: { startMicroseconds: 0, endMicroseconds: 400_000 }, master: { startMicroseconds: 0, endMicroseconds: 400_000 }, output: { startFrame: 12, endFrame: 24 }, crop: { preset: "fill", focalX: 0.5, focalY: 0.5, zoom: 1 }, effects: [] },
    ] },
    effects: [],
    captions: { words: [{ text: "Smoke caption", output: { startFrame: 0, endFrame: 24 } }] },
    audio: { sourceGain: 1 },
    skills: [
      "multi-clip-director", "semantic-story", "hook-builder", "smart-cut", "best-shot", "pacing-director",
      "speech-tightening", "caption-director", "visual-director", "smart-reframe", "audio-director",
    ].map((id) => ({ id, version: "1.0.0", status: "applied" as const, reasons: [] })),
    styleProfile: {
      id: "11111111111111111111111111111111",
      revisionId: "22222222222222222222222222222222",
      fingerprint: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      provenance: [{ analyzerId: "smoke", analyzerVersion: "1.0.0", referenceSha256: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }],
    },
    presentation: {
      palette: smokeCase.palette,
      captions: { layout: smokeCase.layout, preset: smokeCase.preset },
      transition: { kind: smokeCase.transition, durationFrames: 6 },
      zoom: { amount: 0.1 },
    },
  };
  return {
    schemaVersion: 2,
    jobId,
    variantId: smokeCase.name,
    outputPath: join(directory, `${smokeCase.name}.mp4`),
    encoding: { videoBitrateBitsPerSecond: 2_000_000, audioBitrateBitsPerSecond: 128_000 },
    assets: request.schemaVersion === 2 ? request.assets : [],
    plan,
  };
}

function createV6Request(): RenderRequest {
  const base = createPresentationRequest({
    name: "style-v6",
    palette: "Warm",
    layout: "LowerThird",
    preset: "emphasis",
    transition: "Cut",
  });
  assert.equal(base.schemaVersion, 2);
  base.plan.captions.words[0].text = "Проверка локального шрифта";
  const plan: EditPlanV6 = {
    ...base.plan as EditPlanV5,
    schemaVersion: 6,
    output: { width: 1080, height: 1920, frameRate: { numerator: 30, denominator: 1 }, durationFrames: 24 },
    presentation: {...(base.plan as EditPlanV5).presentation, fontPreset: "Inter"},
    styleExecution: {
      projectionVersion: 1,
      recipeIdentity: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      hardCutFrames: [12],
      shots: [
        {
          output: {startFrame: 0, endFrame: 12},
          motionPreset: "subtle-pan",
          motionKeyframes: [
            {outputFrame: 0, scale: 1.04, panX: -0.04, panY: 0, easing: "ease-in-out"},
            {outputFrame: 11, scale: 1.04, panX: 0.04, panY: 0, easing: "ease-in-out"},
          ],
        },
        {
          output: {startFrame: 12, endFrame: 24},
          motionPreset: "subtle-zoom",
          motionKeyframes: [
            {outputFrame: 12, scale: 1, panX: 0, panY: 0, easing: "ease-in-out"},
            {outputFrame: 23, scale: 1.1, panX: 0, panY: 0, easing: "ease-in-out"},
          ],
        },
      ],
      transitions: [{boundaryFrame: 12, kind: "wipe", durationFrames: 6, direction: "left"}],
      captionTokens: [{
        output: {startFrame: 0, endFrame: 24},
        bbox: {x: 0.1, y: 0.7, width: 0.8, height: 0.15},
        relativeSize: 0.08,
        band: "lower",
        casing: "upper",
      }],
      fallbackReasons: [],
    },
  };
  return {...base, plan};
}

async function verifyMp4(renderRequestValue: RenderRequest, expectedDurationSeconds: number): Promise<void> {
  const outputStats = await stat(renderRequestValue.outputPath);
  assert.ok(outputStats.size > 0, `Expected non-empty output: ${renderRequestValue.outputPath}`);
  const probe = JSON.parse((await execFileAsync("ffprobe", ["-v", "error", "-count_frames", "-show_entries", "format=duration:stream=codec_type,codec_name,width,height,r_frame_rate,nb_read_frames", "-of", "json", renderRequestValue.outputPath])).stdout);
  assert.equal(probe.streams.filter((stream: { codec_type: string }) => stream.codec_type === "video").length, 1);
  assert.equal(probe.streams.filter((stream: { codec_type: string }) => stream.codec_type === "audio").length, 1);
  const video = probe.streams.find((stream: { codec_type: string }) => stream.codec_type === "video");
  assert.equal(video.codec_name, "h264");
  assert.equal(video.width, renderRequestValue.plan.output.width);
  assert.equal(video.height, renderRequestValue.plan.output.height);
  assert.equal(video.r_frame_rate, `${renderRequestValue.plan.output.frameRate.numerator}/${renderRequestValue.plan.output.frameRate.denominator}`);
  assert.equal(Number(video.nb_read_frames), renderRequestValue.plan.output.durationFrames);
  assert.ok(Math.abs(Number(probe.format.duration) - expectedDurationSeconds) <= 0.1, `Unexpected duration for ${renderRequestValue.outputPath}: ${probe.format.duration}`);
  await execFileAsync("ffmpeg", ["-v", "error", "-i", renderRequestValue.outputPath, "-f", "null", "-"]);
  const temporaryOutput = join(directory, `.${renderRequestValue.jobId}-${renderRequestValue.variantId}.rendering.mp4`);
  await assert.rejects(stat(temporaryOutput), (error: NodeJS.ErrnoException) => error.code === "ENOENT");
}

async function bandVolume(path: string, start: number, duration: number, frequency: number): Promise<number> {
  const result = await execFileAsync("ffmpeg", ["-v", "info", "-ss", String(start), "-t", String(duration), "-i", path, "-af", `bandpass=f=${frequency}:width_type=h:w=40,volumedetect`, "-f", "null", "-"]);
  const match = result.stderr.match(/mean_volume:\s*(-?[0-9.]+) dB/);
  assert.ok(match, `No volume measurement for ${frequency} Hz`);
  return Number(match[1]);
}

async function readPixel(path: string, seconds: number, crop?: string): Promise<Buffer> {
  return await new Promise((resolvePixel, reject) => {
    const process = spawn("ffmpeg", ["-v", "error", "-ss", String(seconds), "-i", path, "-vf", crop ? `${crop},scale=1:1` : "scale=1:1", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], { stdio: ["ignore", "pipe", "pipe"] });
    const outputChunks: Buffer[] = [];
    const errorChunks: Buffer[] = [];
    process.stdout.on("data", (chunk: Buffer) => outputChunks.push(chunk));
    process.stderr.on("data", (chunk: Buffer) => errorChunks.push(chunk));
    process.on("error", reject);
    process.on("close", (code) => code === 0
      ? resolvePixel(Buffer.concat(outputChunks))
      : reject(new Error(Buffer.concat(errorChunks).toString("utf8"))));
  });
}
