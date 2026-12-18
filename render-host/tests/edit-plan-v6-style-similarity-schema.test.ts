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

function similaritySemantics(value: any): string[] {
  const metrics = Object.values(value.metrics) as any[];
  const measured = metrics.filter((metric) => metric.status === "Measured");
  const expectedCoverage = measured.length / 4;
  const expectedScore = measured.length === 0
    ? 0
    : measured.reduce((sum, metric) => sum + metric.scoreFraction, 0) / measured.length;
  const issues: string[] = [];
  if (Math.abs(value.coverageFraction - expectedCoverage) > 1e-12) issues.push("coverageFraction");
  if (Math.abs(value.scoreFraction - expectedScore) > 1e-12) issues.push("scoreFraction");
  const motion = value.metrics.motion;
  if (motion.status === "Measured" && motion.measurement.matchedShotCount > motion.measurement.comparedShotCount) issues.push("matchedShotCount");
  return issues;
}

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
  for (const name of ["edit-plan.schema.json", "edit-plan.v2.schema.json", "edit-plan.v3.schema.json", "edit-plan.v4.schema.json", "edit-plan.v5.schema.json", "edit-plan.v6.schema.json"]) {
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
});

test("Style Similarity V1 schema and arithmetic semantics reject invalid fixtures", async () => {
  const validate = new Ajv2020({allErrors: true}).compile(await loadJson("style-similarity.v1.schema.json"));
  const valid = await loadJson("fixtures/style-similarity.v1.valid.json");
  assert.equal(validate(valid), true, JSON.stringify(validate.errors));
  assert.deepEqual(similaritySemantics(valid), []);

  for (const name of ["style-similarity.v1.invalid-coverage.json", "style-similarity.v1.invalid-score.json"]) {
    const candidate = await loadJson(`fixtures/${name}`);
    assert.equal(validate(candidate), true, JSON.stringify(validate.errors));
    assert.notDeepEqual(similaritySemantics(candidate), [], name);
  }

  const rawFields = await loadJson("fixtures/style-similarity.v1.invalid-raw-fields.json");
  assert.equal(validate(rawFields), false);

  const impossibleMotion = structuredClone(valid);
  impossibleMotion.metrics.motion = {status: "Measured", scoreFraction: 1, measurement: {matchedShotCount: 2, comparedShotCount: 1}};
  impossibleMotion.coverageFraction = 1;
  impossibleMotion.scoreFraction = 0.85;
  assert.equal(validate(impossibleMotion), true, JSON.stringify(validate.errors));
  assert.ok(similaritySemantics(impossibleMotion).includes("matchedShotCount"));
});
