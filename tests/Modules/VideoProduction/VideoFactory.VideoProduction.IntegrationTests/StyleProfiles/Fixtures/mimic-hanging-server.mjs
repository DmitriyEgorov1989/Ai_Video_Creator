const { spawn } = require("node:child_process");
const { writeFileSync, appendFileSync } = require("node:fs");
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
    const temporaryDirectory = require("node:os").tmpdir();
    // Refuse to create fixture files outside its owned workspace.
    if (path.resolve(temporaryDirectory) === path.resolve(process.cwd())) {
      setInterval(() => appendFileSync(path.join(temporaryDirectory, "partial.bin"), Buffer.alloc(8192)), 20);
    }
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
