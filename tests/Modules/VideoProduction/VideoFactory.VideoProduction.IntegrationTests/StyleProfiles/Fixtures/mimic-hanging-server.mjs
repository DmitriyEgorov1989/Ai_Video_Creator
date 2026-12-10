const { spawn } = require("node:child_process");
const { writeFileSync } = require("node:fs");
const path = require("node:path");
const { createInterface } = require("node:readline");

const lines = createInterface({ input: process.stdin });
lines.on("line", (line) => {
  const request = JSON.parse(line);
  if (request.method === "notifications/initialized") return;

  if (request.method === "initialize") {
    respond(request.id, {
      protocolVersion: "2025-03-26",
      capabilities: { tools: {} },
      serverInfo: { name: "mimic-process-fake", version: "0.4.0" },
    });
    return;
  }

  if (request.method === "tools/list") {
    const child = spawn(process.execPath, ["-e", "setInterval(() => {}, 1000)"], {
      stdio: "ignore",
      windowsHide: true,
    });
    writeFileSync(
      path.join(process.cwd(), "..", "mimic-process-pids.txt"),
      `${process.pid}\n${child.pid}\n`,
      "utf8",
    );
  }
});

function respond(id, result) {
  process.stdout.write(`${JSON.stringify({ jsonrpc: "2.0", id, result })}\n`);
}
