import { spawn } from "node:child_process";
import { appendFileSync, writeFileSync } from "node:fs";
import { createInterface } from "node:readline";

const logPath = process.env.MIMIC_SPIKE_FAKE_LOG;
if (!logPath) {
  throw new Error("MIMIC_SPIKE_FAKE_LOG is required.");
}

const lines = createInterface({ input: process.stdin });
lines.on("line", (line) => {
  const request = JSON.parse(line);
  appendFileSync(logPath, `${JSON.stringify(request)}\n`, "utf8");

  if (request.method === "notifications/initialized") {
    return;
  }

  let result;
  if (request.method === "initialize") {
    result = {
      protocolVersion: "2025-03-26",
      capabilities: { tools: {} },
      serverInfo: { name: "mimic-spike-fake", version: "0.4.0" },
    };
  } else if (request.method === "tools/list") {
    result = {
      tools: [
        {
          name: "analyze_reference",
          inputSchema: {
            type: "object",
            properties: { video: { type: "string" } },
            required: ["video"],
            additionalProperties: false,
          },
        },
      ],
    };
  } else if (request.method === "tools/call") {
    if (process.env.MIMIC_SPIKE_FAKE_HANG === "1") {
      const child = spawn(process.execPath, ["-e", "setInterval(() => {}, 1000)"], {
        detached: false,
        stdio: "ignore",
      });
      writeFileSync(process.env.MIMIC_SPIKE_FAKE_CHILD_PID, String(child.pid), "utf8");
      return;
    }
    result = {
      content: [
        {
          type: "text",
          text: JSON.stringify({
            styleSpec: {
              source: request.params.arguments.video,
              durationSeconds: 1,
              width: 360,
              height: 640,
              fps: 30,
              shots: [{ start: 0, end: 1, motion: null }],
              transitions: [],
              overlayChanges: [],
              captions: null,
              beats: [],
              bpm: null,
            },
          }),
        },
      ],
    };
  } else {
    process.stdout.write(
      `${JSON.stringify({
        jsonrpc: "2.0",
        id: request.id,
        error: { code: -32601, message: "Method not found" },
      })}\n`,
    );
    return;
  }

  process.stdout.write(
    `${JSON.stringify({ jsonrpc: "2.0", id: request.id, result })}\n`,
  );
});
