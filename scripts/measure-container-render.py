"""Измеряет всё дерево пробного рендера в отдельном контейнере без сети."""

import json
from pathlib import Path
import subprocess
import time


def optional_integer(path):
    try:
        return int(Path(path).read_text().strip())
    except (OSError, ValueError):
        return None


def size_bytes(directory):
    total = 0
    for path in directory.rglob("*"):
        try:
            if path.is_file():
                total += path.stat().st_size
        except FileNotFoundError:
            pass
    return total


started = time.monotonic()
process = subprocess.Popen(["/usr/local/bin/node", "--import", "tsx", "scripts/smoke-render.ts"])
temporary_peak = 0
assets_peak = 0
pids_peak = 0
try:
    while process.poll() is None:
        if time.monotonic() - started > 300:
            raise TimeoutError("Container smoke render exceeded 300 seconds")
        temporary_peak = max(temporary_peak, size_bytes(Path("/tmp")))
        assets_peak = max(assets_peak, size_bytes(Path("public/render-assets")))
        current_pids = optional_integer("/sys/fs/cgroup/pids.current")
        if current_pids is None:
            current_pids = optional_integer("/sys/fs/cgroup/pids/pids.current")
        pids_peak = max(pids_peak, current_pids or 0)
        time.sleep(0.25)
finally:
    if process.poll() is None:
        process.kill()
        process.wait()
if process.returncode != 0:
    raise SystemExit(process.returncode)
memory_peak = optional_integer("/sys/fs/cgroup/memory.peak")
if memory_peak is None:
    memory_peak = optional_integer("/sys/fs/cgroup/memory/memory.max_usage_in_bytes")
print(json.dumps({
    "type": "container-render-measurements",
    "wallSeconds": round(time.monotonic() - started, 3),
    "memoryPeakBytes": memory_peak,
    "pidSampledPeak": pids_peak,
    "sampleIntervalSeconds": 0.25,
    "temporarySampledPeakBytes": temporary_peak,
    "renderAssetsSampledPeakBytes": assets_peak,
    "fixtureAndOutputBytes": size_bytes(Path(".smoke")),
}))
