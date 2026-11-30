import assert from "node:assert/strict";
import {createRequire} from "node:module";
import {readFile} from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import {fileURLToPath} from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
type Validate = ((value: unknown) => boolean) & {errors?: unknown};
type AjvConstructor = new (options: {allErrors: boolean}) => {compile: (schema: unknown) => Validate};
const Ajv2020 = createRequire(import.meta.url)("ajv/dist/2020.js").default as AjvConstructor;
const schema = JSON.parse(
  await readFile(path.join(root, "contracts", "comparison-evidence.v1.schema.json"), "utf8"),
);
const validate = new Ajv2020({allErrors: true}).compile(schema);
const hash = "a".repeat(64);

const passedFlow = {
  label: "A",
  revision: {commit: "1".repeat(40), tag: "v0.1.0-mvp"},
  outcome: "Passed",
  finalMp4: {sha256: hash, sizeBytes: 123, exists: true},
  checks: {ffprobe: true, fullDecode: true},
  resources: {elapsedSeconds: 12.5, cpuTimeSeconds: 8.25, peakRamBytes: 1024, diskDeltaBytes: 2048},
  failure: null,
};

const objectiveMeasurements = {
  mediaProfile: {container: "mov,mp4,m4a,3gp,3g2,mj2", videoCodec: "h264", audioCodec: "aac", width: 1080, height: 1920, frameRateNumerator: 30, frameRateDenominator: 1, pixelFormat: "yuv420p"},
  durationMicroseconds: 10_000_000,
  pauseIntervals: [{startMicroseconds: 1_000_000, endMicroseconds: 1_500_000}],
  repeatedSourceIntervals: [{sourceAssetId: "source-1", startMicroseconds: 2_000_000, endMicroseconds: 3_000_000}],
  blackIntervals: [],
  frozenIntervals: [],
  captions: {outcome: "Passed"},
  focalMarker: {outcome: "Passed"},
  audio: {rmsDecibelsFullScale: -18.5, samplePeakDecibelsFullScale: -2.1, integratedLoudnessLufs: -16, truePeakDecibelsTruePeak: -1},
};

const validEvidence = {
  schemaVersion: 1,
  outcome: "Passed",
  fixture: {sha256: hash, sizeBytes: 456},
  baseline: passedFlow,
  current: {
    ...passedFlow,
    label: "B",
    revision: {commit: "2".repeat(40), tag: null},
  },
  objective: {
    baseline: objectiveMeasurements,
    current: objectiveMeasurements,
  },
  subjective: null,
  limitations: [],
};

test("comparison evidence V1 accepts a complete passed report", () => {
  assert.equal(validate(validEvidence), true, JSON.stringify(validate.errors));
});

test("comparison evidence V1 rejects a passed flow without verifiable MP4 evidence", () => {
  const withoutArtifact = {...passedFlow, finalMp4: null};
  assert.equal(validate({...validEvidence, baseline: withoutArtifact}), false);

  const withoutDecode = {...passedFlow, checks: {...passedFlow.checks, fullDecode: false}};
  assert.equal(validate({...validEvidence, baseline: withoutDecode}), false);

  const withoutRevision = {...passedFlow, revision: {commit: null, tag: null}};
  assert.equal(validate({...validEvidence, baseline: withoutRevision}), false);
});

test("comparison evidence V1 rejects unrelated fields and malformed hashes", () => {
  assert.equal(validate({...validEvidence, secret: "must-not-be-accepted"}), false);
  assert.equal(validate({...validEvidence, fixture: {sha256: "invalid", sizeBytes: 456}}), false);
});

test("comparison evidence V1 requires explicit units and bounded subjective scores", () => {
  const invalidDuration = {
    ...validEvidence,
    objective: {...validEvidence.objective, current: {...objectiveMeasurements, durationMicroseconds: -1}},
  };
  assert.equal(validate(invalidDuration), false);

  const subjective = {
    method: "blind-a-b",
    raterCount: 1,
    baseline: {hook: 3, meaningPreservation: 4, pacing: 3, captions: 4, visualDesign: 3, sound: 4, overallImpression: 4},
    current: {hook: 6, meaningPreservation: 4, pacing: 3, captions: 4, visualDesign: 3, sound: 4, overallImpression: 4},
  };
  assert.equal(validate({...validEvidence, subjective}), false);
});

test("comparison evidence V1 represents a failed baseline without invented measurements", () => {
  const failedBaseline = {
    ...passedFlow,
    outcome: "Failed",
    finalMp4: null,
    checks: {ffprobe: false, fullDecode: false},
    resources: null,
    failure: {code: "planning.provider_response_invalid", message: "Planning failed before rendering."},
  };
  const failedEvidence = {
    ...validEvidence,
    outcome: "Failed",
    baseline: failedBaseline,
    objective: {baseline: null, current: objectiveMeasurements},
    limitations: ["Baseline did not produce an MP4."],
  };
  assert.equal(validate(failedEvidence), true, JSON.stringify(validate.errors));
});

test("issue 59 comparison evidence conforms to V1", async () => {
  const report = JSON.parse(
    await readFile(path.join(root, "docs", "issue-59-comparison-evidence.json"), "utf8"),
  );
  assert.equal(validate(report), true, JSON.stringify(validate.errors));
});
