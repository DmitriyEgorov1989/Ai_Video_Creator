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

async function createContractValidator(): Promise<{ajv: AjvInstance; renderSchema: unknown}> {
  const ajv = new Ajv2020({allErrors: true});
  for (const name of ["edit-plan.schema.json", "edit-plan.v2.schema.json", "edit-plan.v3.schema.json", "edit-plan.v4.schema.json", "edit-plan.v5.schema.json", "edit-plan.v6.schema.json", "edit-plan.v7.schema.json", "style-profile.v2.schema.json", "style-profile.v3.schema.json", "style-profile.v4.schema.json"]) {
    ajv.addSchema(await loadJson(name));
  }
  return {ajv, renderSchema: await loadJson("render-request.schema.json")};
}

test("Edit Plan V5 schema accepts bounded presentation and rejects unknown transition and CSS", async () => {
  const schema = await loadJson("edit-plan.v5.schema.json");
  const fixture = await loadJson("fixtures/edit-plan.v5.valid.json");
  const validate = new Ajv2020({allErrors: true}).compile(schema);

  assert.equal(validate(fixture), true, JSON.stringify(validate.errors));

  const unknownTransition = structuredClone(fixture);
  unknownTransition.presentation.transition.kind = "Spin";
  assert.equal(validate(unknownTransition), false);

  const arbitraryCss = structuredClone(fixture);
  arbitraryCss.presentation.captions.css = "position: fixed";
  assert.equal(validate(arbitraryCss), false);
});

test("RenderRequest schema preserves V1-V4 and accepts V5", async () => {
  const {ajv, renderSchema} = await createContractValidator();
  const validate = ajv.compile(renderSchema);
  const legacyV1 = await loadJson("fixtures/valid-render-request.json");
  const v5Plan = await loadJson("fixtures/edit-plan.v5.valid.json");
  const request = {
    schemaVersion: 2,
    jobId: "job-1",
    variantId: "variant-1",
    outputPath: "C:/data/output.mp4",
    encoding: {videoBitrateBitsPerSecond: 4_000_000, audioBitrateBitsPerSecond: 128_000},
    assets: [{sourceAssetId: "master-1", videoPath: "C:/data/master.mp4", frameRate: {numerator: 30, denominator: 1}}],
    plan: v5Plan,
  };

  assert.equal(validate(legacyV1), true, JSON.stringify(validate.errors));
  for (const version of [2, 3, 4, 5]) {
    const candidate = structuredClone(request);
    candidate.plan.schemaVersion = version;
    if (version === 2) {
      candidate.schemaVersion = 1;
      candidate.assets = [{id: "master-1", path: "C:/data/master.mp4"}] as any;
      candidate.plan.source = {originalAssetId: "original-1", masterAssetId: "master-1"};
      delete candidate.plan.sources;
    }
    if (version === 2 || version === 3) {
      candidate.plan.skills = candidate.plan.skills.map(({id, version: skillVersion, status}: any) => ({id, version: skillVersion, status: status === "unavailable" ? "skipped" : status}));
    }
    if (version < 4) {
      delete candidate.plan.styleProfile;
      delete candidate.plan.presentation;
    }
    if (version === 4) {
      delete candidate.plan.styleProfile;
      delete candidate.plan.presentation;
    }
    assert.equal(validate(candidate), true, `V${version}: ${JSON.stringify(validate.errors)}`);
  }
});
