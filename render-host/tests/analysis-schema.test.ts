import assert from "node:assert/strict";
import {readFile} from "node:fs/promises";
import {createRequire} from "node:module";
import test from "node:test";

const Ajv2020 = createRequire(import.meta.url)("ajv/dist/2020.js").default;

test("persisted Analysis V4 matches the versioned schema and dispatcher", {
  skip: !process.env.ANALYSIS_V4_ACCEPTANCE_JSON,
}, async () => {
  const ajv = new Ajv2020({allErrors: true});
  ajv.addSchema(JSON.parse(await readFile("../contracts/analysis-result.v4.schema.json", "utf8")));
  const validate = ajv.compile(JSON.parse(await readFile("../contracts/analysis-result.schema.json", "utf8")));
  const actual = JSON.parse(await readFile(process.env.ANALYSIS_V4_ACCEPTANCE_JSON!, "utf8"));
  assert.equal(validate(actual), true, JSON.stringify(validate.errors));
});

test("Analysis V4 distinguishes unavailable static measurements from measured intervals", async () => {
  const schema = JSON.parse(await readFile("../contracts/analysis-result.v4.schema.json", "utf8"));
  const validate = new Ajv2020({allErrors: true}).compile(schema);
  const identifier = {value: "11111111-1111-4111-8111-111111111111", isEmpty: false};
  const fixture = {schemaVersion: 4, revisionId: identifier, originalAssetId: identifier, masterAssetId: identifier,
    speech: [], pauses: [], scenes: [], allowedSegments: [], features: {schemaVersion: 1, segments: []}};
  assert.equal(validate(fixture), true, JSON.stringify(validate.errors));
  assert.equal(validate({...fixture, staticIntervals: []}), true);
  assert.equal(validate({...fixture, staticIntervals: [{startMicroseconds: 0, endMicroseconds: 12_000_000}]}), true);
  for (const staticIntervals of [null, "static", [{startMicroseconds: -1, endMicroseconds: 12}], [{startMicroseconds: 0, endMicroseconds: 0}]])
    assert.equal(validate({...fixture, staticIntervals}), false);
  assert.equal(validate({...fixture, schemaVersion: 3}), false);
  assert.equal(validate({...fixture, arbitraryOperation: "cut"}), false);
});
