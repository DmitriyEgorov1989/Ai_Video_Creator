import assert from "node:assert/strict";
import { mkdtemp, readFile, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { spawnSync } from "node:child_process";
import test from "node:test";
import { fileURLToPath } from "node:url";

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const repositoryRoot = path.resolve(testDirectory, "..", "..");

test("spike runner calls only analyze_reference", async () => {
  const directory = await mkdtemp(path.join(os.tmpdir(), "mimic-spike-test-"));
  const videoPath = path.join(directory, "fixture.mp4");
  const outputPath = path.join(directory, "result.json");
  const logPath = path.join(directory, "requests.jsonl");
  await writeFile(videoPath, "fixture", "utf8");

  const result = spawnSync(
    process.execPath,
    [
      path.join(repositoryRoot, "scripts", "mimic-windows-spike-runner.mjs"),
      "--server-entry",
      path.join(testDirectory, "mimic-windows-spike-fake-server.mjs"),
      "--video",
      videoPath,
      "--work-dir",
      directory,
      "--output",
      outputPath,
      "--timeout-ms",
      "5000",
    ],
    {
      cwd: repositoryRoot,
      encoding: "utf8",
      env: { ...process.env, MIMIC_SPIKE_FAKE_LOG: logPath },
    },
  );

  assert.equal(result.status, 0, result.stderr);
  const requests = (await readFile(logPath, "utf8"))
    .trim()
    .split("\n")
    .map((line) => JSON.parse(line));
  const toolCalls = requests.filter((request) => request.method === "tools/call");
  assert.equal(toolCalls.length, 1);
  assert.equal(toolCalls[0].params.name, "analyze_reference");
  assert.deepEqual(toolCalls[0].params.arguments, { video: videoPath });

  const output = JSON.parse(await readFile(outputPath, "utf8"));
  assert.equal(output.outcome, "Succeeded");
  assert.equal(output.styleSpec.captions, null);
});

test("spike runner records timeout and stops the child process tree", async () => {
  const directory = await mkdtemp(path.join(os.tmpdir(), "mimic-spike-timeout-"));
  const videoPath = path.join(directory, "fixture.mp4");
  const outputPath = path.join(directory, "result.json");
  const logPath = path.join(directory, "requests.jsonl");
  const childPidPath = path.join(directory, "child.pid");
  await writeFile(videoPath, "fixture", "utf8");

  const result = spawnSync(
    process.execPath,
    [
      path.join(repositoryRoot, "scripts", "mimic-windows-spike-runner.mjs"),
      "--server-entry",
      path.join(testDirectory, "mimic-windows-spike-fake-server.mjs"),
      "--video",
      videoPath,
      "--work-dir",
      directory,
      "--output",
      outputPath,
      "--timeout-ms",
      "250",
    ],
    {
      cwd: repositoryRoot,
      encoding: "utf8",
      env: {
        ...process.env,
        MIMIC_SPIKE_FAKE_LOG: logPath,
        MIMIC_SPIKE_FAKE_HANG: "1",
        MIMIC_SPIKE_FAKE_CHILD_PID: childPidPath,
      },
    },
  );

  assert.notEqual(result.status, 0);
  const output = JSON.parse(await readFile(outputPath, "utf8"));
  assert.equal(output.outcome, "TimedOut");
  const childPid = Number(await readFile(childPidPath, "utf8"));
  assert.throws(() => process.kill(childPid, 0));
});
