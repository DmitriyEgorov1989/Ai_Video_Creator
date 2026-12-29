import assert from "node:assert/strict";
import {readFile} from "node:fs/promises";
import {createRequire} from "node:module";
import path from "node:path";
import test from "node:test";
import {fileURLToPath} from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
type Validate = ((value: unknown) => boolean) & {errors?: unknown};
type AjvConstructor = new (options: {allErrors: boolean}) => {
  addSchema: (schema: unknown) => void;
  compile: (schema: unknown) => Validate;
};
const Ajv2020 = createRequire(import.meta.url)("ajv/dist/2020.js").default as AjvConstructor;

test("style profile V4 carries bounded caption appearance without accepting CSS or arbitrary fonts", async () => {
  const ajv = new Ajv2020({allErrors: true});
  ajv.addSchema(await loadJson("style-profile.v2.schema.json"));
  ajv.addSchema(await loadJson("style-profile.v3.schema.json"));
  const validate = ajv.compile(await loadJson("style-profile.v4.schema.json"));
  const fixture = await loadJson("fixtures/style-profile.v3.valid.json") as any;
  const recipe = (await loadJson("fixtures/style-profile.v2.valid.json") as any).editingRecipe.captions;
  fixture.schemaVersion = 4;
  fixture.captionAppearance = {recipe, fontPreset: "Montserrat", highlight: "ActiveWord", highlightRgb: "#FFFF00",
    borderWidthHeightFraction: 0.001, confidenceFraction: 0.9, fontIsApproximate: true};
  assert.equal(validate(fixture), true, JSON.stringify(validate.errors));
  fixture.captionAppearance.ownerApproval = {previewSha256: "a".repeat(64), approvedAt: "2026-12-24T12:00:00Z"};
  fixture.captionAppearance.confidenceFraction = 0;
  assert.equal(validate(fixture), true, JSON.stringify(validate.errors));
  for (const approval of [null, {}, {previewSha256: "invalid", approvedAt: "2026-12-24T12:00:00Z"},
    {previewSha256: "a".repeat(64), approvedAt: "yesterday"}]) {
    const invalid = structuredClone(fixture);
    invalid.captionAppearance.ownerApproval = approval;
    assert.equal(validate(invalid), false);
  }
  for (const [field, value] of [["fontPreset", "remote-font"], ["css", "color:red"], ["confidenceFraction", 2], ["borderWidthHeightFraction", 1]]) {
    const invalid = structuredClone(fixture);
    invalid.captionAppearance[field as string] = value;
    assert.equal(validate(invalid), false);
  }
  const invalid = structuredClone(fixture);
  invalid.captionAppearance.recipe.maximumLines = 3;
  assert.equal(validate(invalid), false);
});

async function loadJson(fileName: string): Promise<unknown> {
  return JSON.parse(await readFile(path.join(root, "contracts", fileName), "utf8"));
}

test("style profile V1 schema accepts the complete profile", async () => {
  const schema = await loadJson("style-profile.v1.schema.json");
  const fixture = await loadJson("fixtures/style-profile.v1.valid.json");
  const validate = new Ajv2020({allErrors: true}).compile(schema);

  assert.equal(validate(fixture), true, JSON.stringify(validate.errors));
});

test("style profile V1 schema rejects unknown fields, wrong units, and invalid ranges", async () => {
  const schema = await loadJson("style-profile.v1.schema.json");
  const validate = new Ajv2020({allErrors: true}).compile(schema);
  const invalidFixtures = [
    "fixtures/style-profile.v1.invalid-unknown-property.json",
    "fixtures/style-profile.v1.invalid-units.json",
    "fixtures/style-profile.v1.invalid-ranges.json",
  ];

  for (const fixtureName of invalidFixtures) {
    assert.equal(validate(await loadJson(fixtureName)), false, fixtureName);
  }
});

test("style profile V1 schema rejects empty identity and provenance", async () => {
  const schema = await loadJson("style-profile.v1.schema.json");
  const validFixture = await loadJson("fixtures/style-profile.v1.valid.json");
  const validate = new Ajv2020({allErrors: true}).compile(schema);
  const emptyIdentity = structuredClone(validFixture) as {id: string};
  const emptyProvenance = structuredClone(validFixture) as {
    provenance: Array<{analyzerId: string; analyzerVersion: string}>;
  };
  emptyIdentity.id = "0".repeat(32);
  emptyProvenance.provenance[0].analyzerId = " ";
  emptyProvenance.provenance[0].analyzerVersion = "\t";

  assert.equal(validate(emptyIdentity), false);
  assert.equal(validate(emptyProvenance), false);

  emptyProvenance.provenance[0].analyzerId = "\u0085";
  assert.equal(validate(emptyProvenance), false);

  const oversizedMetric = structuredClone(validFixture) as {
    pacing: {durationMilliseconds: {value: number}};
  };
  oversizedMetric.pacing.durationMilliseconds.value = 1e100;
  assert.equal(validate(oversizedMetric), false);
});

test("style profile V2 schema accepts a complete editing recipe", async () => {
  const schema = await loadJson("style-profile.v2.schema.json");
  const fixture = await loadJson("fixtures/style-profile.v2.valid.json");
  const validate = new Ajv2020({allErrors: true}).compile(schema);

  assert.equal(validate(fixture), true, JSON.stringify(validate.errors));
});

test("style profile V2 schema requires caption recipe and validates hash shape only", async () => {
  const schema = await loadJson("style-profile.v2.schema.json");
  const validate = new Ajv2020({allErrors: true}).compile(schema);
  const missingCaption = await loadJson("fixtures/style-profile.v2.invalid-missing-caption.json");
  const mismatchedHash = await loadJson("fixtures/style-profile.v2.invalid-recipe-hash.json");

  assert.equal(validate(missingCaption), false);
  assert.equal(validate(mismatchedHash), true, JSON.stringify(validate.errors));
});

test("style profile V3 schema accepts owned measurements and rejects exact motion", async () => {
  const ajv = new Ajv2020({allErrors: true});
  ajv.addSchema(await loadJson("style-profile.v2.schema.json"));
  const validate = ajv.compile(await loadJson("style-profile.v3.schema.json"));

  assert.equal(
    validate(await loadJson("fixtures/style-profile.v3.valid.json")),
    true,
    JSON.stringify(validate.errors),
  );
  assert.equal(validate(await loadJson("fixtures/style-profile.v3.invalid-exact-motion.json")), false);

  const softTransition = await loadJson("fixtures/style-profile.v3.valid.json") as any;
  softTransition.transitions.dominantKind.value = "Dissolve";
  assert.equal(validate(softTransition), false);

  const measuredCaptions = await loadJson("fixtures/style-profile.v3.valid.json") as any;
  measuredCaptions.captions.layout = {value: "FullFrame", confidenceFraction: 1};
  assert.equal(validate(measuredCaptions), false);

  for (const [container, property, value] of [
    ["referenceAnalysis", "sourcePath", "C:\\private\\reference.mp4"],
    ["referenceCaptions", "text", "invented OCR content"],
    ["root", "css", ".caption { color: red; }"],
    ["root", "reactComponent", "export default function Video() {}"],
  ] as const) {
    const excluded = await loadJson("fixtures/style-profile.v3.valid.json") as any;
    const target = container === "root"
      ? excluded
      : container === "referenceCaptions"
        ? excluded.referenceAnalysis.captions
        : excluded.referenceAnalysis;
    target[property] = value;
    assert.equal(validate(excluded), false, `${property} must be excluded from V3`);
  }
});
