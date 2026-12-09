#!/usr/bin/env node
import { spawn, spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync } from "node:fs";
import { mkdir, rename, writeFile } from "node:fs/promises";
import path from "node:path";
import { createInterface } from "node:readline";

const MAX_STDERR_BYTES = 1024 * 1024;
const EXPECTED_SERVER_VERSION = "0.4.0";

function parseArguments(argv) {
  const values = new Map();
  for (let index = 0; index < argv.length; index += 2) {
    const name = argv[index];
    const value = argv[index + 1];
    if (!name?.startsWith("--") || value === undefined) {
      throw new Error(`Invalid argument near '${name ?? "end of command"}'.`);
    }
    values.set(name.slice(2), value);
  }

  const required = ["server-entry", "video", "work-dir", "output", "timeout-ms"];
  for (const name of required) {
    if (!values.has(name)) {
      throw new Error(`--${name} is required.`);
    }
  }

  const timeoutMs = Number(values.get("timeout-ms"));
  if (!Number.isInteger(timeoutMs) || timeoutMs <= 0) {
    throw new Error("--timeout-ms must be a positive integer number of milliseconds.");
  }

  return {
    serverEntry: path.resolve(values.get("server-entry")),
    video: path.resolve(values.get("video")),
    workDir: path.resolve(values.get("work-dir")),
    output: path.resolve(values.get("output")),
    timeoutMs,
    fixtureId: values.get("fixture-id") ?? path.basename(values.get("video"), path.extname(values.get("video"))),
    runNumber: Number(values.get("run-number") ?? "1"),
  };
}

function stableJson(value) {
  if (Array.isArray(value)) {
    return `[${value.map(stableJson).join(",")}]`;
  }
  if (value !== null && typeof value === "object") {
    return `{${Object.keys(value)
      .sort()
      .map((key) => `${JSON.stringify(key)}:${stableJson(value[key])}`)
      .join(",")}}`;
  }
  return JSON.stringify(value);
}

function sha256(value) {
  return createHash("sha256").update(value).digest("hex");
}

function createChildEnvironment() {
  const allowed = new Set([
    "comspec",
    "localappdata",
    "path",
    "pathext",
    "systemroot",
    "temp",
    "tmp",
    "userprofile",
    "windir",
  ]);
  return Object.fromEntries(
    Object.entries(process.env).filter(
      ([name]) => allowed.has(name.toLowerCase()) || name.startsWith("MIMIC_SPIKE_FAKE_"),
    ),
  );
}

function stopProcessTree(child) {
  if (child.exitCode !== null || child.signalCode !== null) {
    return;
  }
  if (process.platform === "win32") {
    spawnSync("taskkill.exe", ["/PID", String(child.pid), "/T", "/F"], {
      windowsHide: true,
      stdio: "ignore",
    });
  } else {
    child.kill("SIGKILL");
  }
}

function extractTextResult(response) {
  if (response.isError) {
    const message = response.content?.find((item) => item.type === "text")?.text;
    throw new Error(message ?? "Mimic returned an unspecified tool error.");
  }
  const textItems = response.content?.filter((item) => item.type === "text") ?? [];
  if (textItems.length !== 1) {
    throw new Error("Mimic must return exactly one text result.");
  }
  return textItems[0].text;
}

async function run(options) {
  if (!existsSync(options.serverEntry)) {
    throw new Error(`Mimic server entry does not exist: ${options.serverEntry}`);
  }
  if (!existsSync(options.video)) {
    throw new Error(`Fixture does not exist: ${options.video}`);
  }
  await mkdir(options.workDir, { recursive: true });
  await mkdir(path.dirname(options.output), { recursive: true });

  const started = process.hrtime.bigint();
  const child = spawn(process.execPath, [options.serverEntry], {
    cwd: options.workDir,
    env: createChildEnvironment(),
    shell: false,
    windowsHide: true,
    stdio: ["pipe", "pipe", "pipe"],
  });
  let nextId = 1;
  let stderr = "";
  const pending = new Map();
  let processError;
  let discoveredServerVersion = null;

  child.stderr.setEncoding("utf8");
  child.stderr.on("data", (chunk) => {
    if (Buffer.byteLength(stderr) < MAX_STDERR_BYTES) {
      stderr += chunk;
      if (Buffer.byteLength(stderr) > MAX_STDERR_BYTES) {
        stderr = Buffer.from(stderr).subarray(0, MAX_STDERR_BYTES).toString("utf8");
      }
    }
  });
  child.on("error", (error) => {
    processError = error;
    for (const request of pending.values()) {
      request.reject(error);
    }
    pending.clear();
  });

  const lines = createInterface({ input: child.stdout });
  lines.on("line", (line) => {
    let message;
    try {
      message = JSON.parse(line);
    } catch (error) {
      for (const request of pending.values()) {
        request.reject(new Error(`Mimic emitted invalid JSON: ${error.message}`));
      }
      pending.clear();
      return;
    }
    const request = pending.get(message.id);
    if (!request) return;
    pending.delete(message.id);
    if (message.error) {
      request.reject(new Error(`MCP ${message.error.code}: ${message.error.message}`));
    } else {
      request.resolve(message.result);
    }
  });

  const deadline = new Promise((_, reject) => {
    setTimeout(() => reject(new Error(`Mimic deadline exceeded after ${options.timeoutMs} ms.`)), options.timeoutMs).unref();
  });
  const request = (method, params) => {
    if (processError) return Promise.reject(processError);
    const id = nextId++;
    const response = new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
    child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", id, method, params })}\n`);
    return Promise.race([response, deadline]);
  };
  const notify = (method) => {
    child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", method })}\n`);
  };

  let failure;
  try {
    const initialized = await request("initialize", {
      protocolVersion: "2025-03-26",
      capabilities: {},
      clientInfo: { name: "ai-video-factory-mimic-windows-spike", version: "1.0.0" },
    });
    discoveredServerVersion = initialized.serverInfo?.version ?? null;
    if (initialized.serverInfo?.version !== EXPECTED_SERVER_VERSION) {
      throw new Error(
        `Expected Mimic ${EXPECTED_SERVER_VERSION}, received ${initialized.serverInfo?.version ?? "unknown"}.`,
      );
    }
    notify("notifications/initialized");

    const listed = await request("tools/list", {});
    const tool = listed.tools?.find((candidate) => candidate.name === "analyze_reference");
    if (!tool) {
      throw new Error("Mimic does not expose analyze_reference.");
    }
    const schemaSha256 = sha256(stableJson(tool.inputSchema));
    const callResult = await request("tools/call", {
      name: "analyze_reference",
      arguments: { video: options.video },
    });
    const rawText = extractTextResult(callResult);
    const analysis = JSON.parse(rawText);
    if (!analysis.styleSpec || typeof analysis.styleSpec !== "object") {
      throw new Error("Mimic result does not contain styleSpec.");
    }

    const output = {
      schemaVersion: 1,
      fixtureId: options.fixtureId,
      runNumber: options.runNumber,
      outcome: "Succeeded",
      serverVersion: initialized.serverInfo.version,
      protocolVersion: initialized.protocolVersion,
      toolName: "analyze_reference",
      toolSchemaSha256: schemaSha256,
      rawResponseSha256: sha256(rawText),
      styleSpecSha256: sha256(stableJson(analysis.styleSpec)),
      elapsedSeconds: Number(process.hrtime.bigint() - started) / 1e9,
      styleSpec: analysis.styleSpec,
    };
    const temporaryOutput = `${options.output}.tmp-${process.pid}`;
    await writeFile(temporaryOutput, `${JSON.stringify(output, null, 2)}\n`, "utf8");
    await rename(temporaryOutput, options.output);
  } catch (error) {
    failure = error;
  } finally {
    child.stdin.end();
    await new Promise((resolve) => {
      if (child.exitCode !== null || child.signalCode !== null) {
        resolve();
        return;
      }
      const timer = setTimeout(() => {
        stopProcessTree(child);
        resolve();
      }, 1000);
      child.once("exit", () => {
        clearTimeout(timer);
        resolve();
      });
    });
    lines.close();
  }

  if (failure) {
    const timedOut = failure instanceof Error && failure.message.startsWith("Mimic deadline exceeded");
    const output = {
      schemaVersion: 1,
      fixtureId: options.fixtureId,
      runNumber: options.runNumber,
      outcome: timedOut ? "TimedOut" : "Failed",
      serverVersion: discoveredServerVersion,
      toolName: "analyze_reference",
      elapsedSeconds: Number(process.hrtime.bigint() - started) / 1e9,
      styleSpec: null,
      error: failure instanceof Error ? failure.message : String(failure),
    };
    const temporaryOutput = `${options.output}.tmp-${process.pid}`;
    await writeFile(temporaryOutput, `${JSON.stringify(output, null, 2)}\n`, "utf8");
    await rename(temporaryOutput, options.output);
    throw failure;
  }

  if (stderr.trim()) {
    process.stderr.write(stderr);
  }
}

try {
  await run(parseArguments(process.argv.slice(2)));
} catch (error) {
  process.stderr.write(`${error instanceof Error ? error.message : String(error)}\n`);
  process.exitCode = 1;
}
