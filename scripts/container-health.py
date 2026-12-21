"""Readiness без сетевых вызовов, миграций и вывода конфигурационных секретов."""

import os
from contextlib import closing
from pathlib import Path
import sqlite3
import sys
import tempfile


def main():
    workspace = Path(os.environ.get("Paths__WorkspaceRoot", "/workspace")).resolve()
    database = workspace / os.environ.get("Storage__DataRoot", "data") / os.environ.get(
        "Storage__DatabaseFileName", "jobs.sqlite"
    )
    try:
        # mode=ro сохраняет WAL-семантику и не создаёт БД при неверном пути.
        with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, timeout=2)) as connection:
            if connection.execute("PRAGMA quick_check(1)").fetchone() != ("ok",):
                raise sqlite3.DatabaseError("Integrity check failed")
            connection.execute("SELECT version FROM schema_migrations LIMIT 1").fetchone()
            connection.execute("SELECT job_id FROM jobs LIMIT 1").fetchone()
    except sqlite3.Error as error:
        print(f"container.unhealthy: database: {getattr(error, 'sqlite_errorname', 'SQLiteError')}: {error}", file=sys.stderr)
        return 1
    except (OSError, ValueError) as error:
        print(f"container.unhealthy: database: {type(error).__name__}", file=sys.stderr)
        return 1
    model = Path(os.environ.get("WHISPER_MODEL_PATH", "/models/whisper-small"))
    try:
        if any(not (model / name).is_file() or (model / name).stat().st_size == 0
               for name in ("model.bin", "config.json", "tokenizer.json")):
            raise OSError("Local model is incomplete")
    except OSError:
        print("container.unhealthy: whisper-model", file=sys.stderr)
        return 1
    try:
        for directory in (workspace / "jobs", workspace / "data" / "jobs", workspace / "style-profiles"):
            directory.mkdir(parents=True, exist_ok=True)
            with tempfile.TemporaryFile(dir=directory) as scratch:
                scratch.write(b"readiness")
                scratch.flush()
    except OSError:
        print("container.unhealthy: storage", file=sys.stderr)
        return 1
    print("container.ready")
    return 0


if __name__ == "__main__":
    sys.exit(main())
