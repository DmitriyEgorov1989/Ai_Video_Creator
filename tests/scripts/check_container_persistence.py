"""Маркеры только для нового изолированного Compose-проекта, без бизнес-оркестрации."""

from contextlib import closing
import os
from pathlib import Path
import sqlite3
import sys


mode = sys.argv[1]
assert mode in ("seed", "verify")
assert os.getuid() == 1654
workspace = Path("/workspace")
with closing(sqlite3.connect((workspace / "data/jobs.sqlite").as_uri() + "?mode=ro", uri=True)) as connection:
    assert connection.execute("SELECT MAX(version) FROM schema_migrations").fetchone() == (24,)
    assert connection.execute("SELECT COUNT(*) FROM jobs").fetchone() == (0,)
    assert connection.execute("PRAGMA quick_check(1)").fetchone() == ("ok",)

for path in (
    workspace / "jobs/.container-acceptance/sentinel.bin",
    workspace / "data/jobs/.container-acceptance/sentinel.bin",
    workspace / "style-profiles/.container-acceptance/sentinel.bin",
    Path("/credentials/.acceptance-sentinel"),
):
    if mode == "seed":
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open("xb") as stream:
            stream.write(b"synthetic-persistence-fixture")
        path.chmod(0o600)
    assert path.read_bytes() == b"synthetic-persistence-fixture"
    assert path.stat().st_uid == 1654
    assert path.stat().st_mode & 0o077 == 0
print("container.persistence." + mode + ": passed")
