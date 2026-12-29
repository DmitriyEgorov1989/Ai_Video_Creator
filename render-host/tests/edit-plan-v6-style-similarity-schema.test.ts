import assert from "node:assert/strict";
import {readFile} from "node:fs/promises";
import {createRequire} from "node:module";
import path from "node:path";
import test from "node:test";
import {fileURLToPath} from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
type Validate = ((value: unknown) => boolean) & {errors?: unknown};
type AjvInstance = {addSchema: (schema: unknown) => void; compile: (schema: unknown) => Validate};
type AjvConstructor = new (options: {allErrors: boolean}) => AjvInstance;
const Ajv2020 = createRequire(import.meta.url)("ajv/dist/2020.js").default as AjvConstructor;

async function loadJson(fileName: string): Promise<any> {
  return JSON.parse(await readFile(path.join(root, "contracts", fileName), "utf8"));
}

test("Edit Plan V7 schema carries caption appearance and preserves closed V6 operations", async () => {
  const ajv = new Ajv2020({allErrors: true});
  for (const name of ["edit-plan.v5.schema.json", "edit-plan.v6.schema.json", "style-profile.v2.schema.json", "style-profile.v3.schema.json", "style-profile.v4.schema.json"])
    ajv.addSchema(await loadJson(name));
  const validate = ajv.compile(await loadJson("edit-plan.v7.schema.json"));
  const plan = await loadJson("fixtures/edit-plan.v6.valid.json");
  plan.schemaVersion = 7;
  plan.captionAppearance = await loadJson("fixtures/caption-appearance.v1.valid.json");
  assert.equal(validate(plan), true, JSON.stringify(validate.errors));
  plan.captionAppearance.recipe.css = "position:fixed";
  assert.equal(validate(plan), false);
});

function similaritySemantics(value: any): string[] {
  const metrics = Object.values(value.metrics) as any[];
  const measured = metrics.filter((metric) => metric.status === "Measured");
  const expectedCoverage = measured.length / (value.schemaVersion === 2 ? 7 : 6);
  const expectedScore = measured.reduce((sum, metric) => sum + metric.scoreFraction, 0) / (value.schemaVersion === 2 ? measured.length || 1 : 6) * 100;
  const issues: string[] = [];
  if (Math.abs(value.coverageFraction - expectedCoverage) > 1e-12) issues.push("coverageFraction");
  if (Math.abs(value.score - expectedScore) > 1e-12) issues.push("score");
  for (const name of ["transitions", "motion"]) {
    const metric = value.metrics[name];
    if (metric.status === "Measured" && metric.measurement.matchedCount > metric.measurement.comparedCount) issues.push(`${name}.matchedCount`);
  }
  return issues;
}

test("Style Similarity V2 separates applicable quality, coverage and unavailable transition effects", async () => {
  const ajv = new Ajv2020({allErrors: true});
  ajv.addSchema(await loadJson("style-similarity.v1.schema.json"));
  const validate = ajv.compile(await loadJson("style-similarity.v2.schema.json"));
  const report = await loadJson("fixtures/style-similarity.v1.positive.json");
  report.schemaVersion = 2;
  report.thresholdsVersion = "style-similarity-thresholds.v2";
  report.metrics.hardCutBoundaries = report.metrics.transitions;
  report.metrics.transitions = {status: "Skipped", reason: "TransitionEffectsUnavailable"};
  report.metrics.captions = {status: "Skipped", reason: "ReferenceMetricUnavailable"};
  report.metrics.bpm = {status: "Skipped", reason: "ReferenceMetricUnavailable"};
  for (const name of ["cutTiming", "shotDuration", "hardCutBoundaries", "motion"]) report.metrics[name].scoreFraction = 1;
  report.score = 100;
  report.coverageFraction = 0.571428571429;
  assert.equal(validate(report), true, JSON.stringify(validate.errors));
  assert.deepEqual(similaritySemantics(report), []);
  const unsupported = structuredClone(report);
  unsupported.metrics.transitions = {status: "Measured", scoreFraction: 1, measurement: {matchFraction: 1, matchedCount: 1, comparedCount: 1}};
  assert.equal(validate(unsupported), false);
  const missing = structuredClone(report);
  delete missing.metrics.hardCutBoundaries;
  assert.equal(validate(missing), false);
  report.score = 99;
  assert.ok(similaritySemantics(report).includes("score"));
});

test("Edit Plan V6 schema accepts closed frame-only style execution", async () => {
  const schema = await loadJson("edit-plan.v6.schema.json");
  const valid = await loadJson("fixtures/edit-plan.v6.valid.json");
  const ajv = new Ajv2020({allErrors: true});
  ajv.addSchema(await loadJson("edit-plan.v5.schema.json"));
  const validate = ajv.compile(schema);

  assert.equal(validate(valid), true, JSON.stringify(validate.errors));

  const measuredCaptions = structuredClone(valid);
  measuredCaptions.styleExecution.captionTokens = [{
    output: {startFrame: 0, endFrame: 20},
    bbox: {x: 0.1, y: 0.7, width: 0.8, height: 0.15},
    relativeSize: 0.08,
    band: "lower",
    casing: "upper",
  }];
  measuredCaptions.styleExecution.fallbackReasons = [];
  assert.equal(validate(measuredCaptions), true, JSON.stringify(validate.errors));

  for (const fixtureName of ["edit-plan.v6.invalid-boundaries.json", "edit-plan.v6.invalid-exact-motion.json"]) {
    const candidate = await loadJson(`fixtures/${fixtureName}`);
    assert.equal(validate(candidate), false, fixtureName);
  }
});

test("Render Request V2 accepts Edit Plan V3 through V6", async () => {
  const ajv = new Ajv2020({allErrors: true});
  for (const name of ["edit-plan.schema.json", "edit-plan.v2.schema.json", "edit-plan.v3.schema.json", "edit-plan.v4.schema.json", "edit-plan.v5.schema.json", "edit-plan.v6.schema.json", "edit-plan.v7.schema.json", "style-profile.v2.schema.json", "style-profile.v3.schema.json", "style-profile.v4.schema.json"]) {
    ajv.addSchema(await loadJson(name));
  }
  const validate = ajv.compile(await loadJson("render-request.schema.json"));
  const plan = await loadJson("fixtures/edit-plan.v6.valid.json");
  const request = {
    schemaVersion: 2,
    jobId: "job-1",
    variantId: "variant-1",
    outputPath: "C:/data/output.mp4",
    encoding: {videoBitrateBitsPerSecond: 4_000_000, audioBitrateBitsPerSecond: 128_000},
    assets: [{sourceAssetId: "master-1", videoPath: "C:/data/master.mp4", frameRate: {numerator: 30, denominator: 1}}],
    plan,
  };

  assert.equal(validate(request), true, JSON.stringify(validate.errors));
  request.plan.audio.musicAssetId = "master-1";
  assert.equal(validate(request), false, "Render Request V2 cannot execute musicAssetId");
});

test("Style Similarity V1 schema and arithmetic semantics reject invalid fixtures", async () => {
  const validate = new Ajv2020({allErrors: true}).compile(await loadJson("style-similarity.v1.schema.json"));
  const expectedReports = [
    ["style-similarity.v1.positive.json", 76.666666666667, 1],
    ["style-similarity.v1.degraded.json", 35, 1],
    ["style-similarity.v1.missing-ocr.json", 58.333333333333, 0.833333333333],
  ] as const;
  for (const [name, expectedScore, expectedCoverage] of expectedReports) {
    const report = await loadJson(`fixtures/${name}`);
    assert.equal(validate(report), true, `${name}: ${JSON.stringify(validate.errors)}`);
    assert.deepEqual(similaritySemantics(report), [], name);
    assert.equal(report.score, expectedScore, name);
    assert.equal(report.coverageFraction, expectedCoverage, name);
  }

  for (const name of ["style-similarity.v1.invalid-coverage.json", "style-similarity.v1.invalid-score.json"]) {
    const candidate = await loadJson(`fixtures/${name}`);
    assert.equal(validate(candidate), true, JSON.stringify(validate.errors));
    assert.notDeepEqual(similaritySemantics(candidate), [], name);
  }

  const rawFields = await loadJson("fixtures/style-similarity.v1.invalid-raw-fields.json");
  assert.equal(validate(rawFields), false);

  const positive = await loadJson("fixtures/style-similarity.v1.positive.json");
  const impossibleMotion = structuredClone(positive);
  impossibleMotion.metrics.motion = {status: "Measured", scoreFraction: 1, measurement: {matchFraction: 1, matchedCount: 2, comparedCount: 1}};
  impossibleMotion.score = 81.666666666667;
  assert.equal(validate(impossibleMotion), true, JSON.stringify(validate.errors));
  assert.ok(similaritySemantics(impossibleMotion).includes("motion.matchedCount"));
});
