"""Проверки готовности через публичную команду контейнера без внешних API."""

import os
from contextlib import closing
from pathlib import Path
import subprocess
import sqlite3
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "container-health.py"


class ContainerHealthTests(unittest.TestCase):
    def test_existing_database_and_local_model_files_are_ready(self):
        with tempfile.TemporaryDirectory() as directory:
            workspace = Path(directory)
            (workspace / "data").mkdir()
            with closing(sqlite3.connect(workspace / "data" / "jobs.sqlite")) as connection:
                connection.executescript("CREATE TABLE schema_migrations(version INTEGER); CREATE TABLE jobs(job_id TEXT);")
            model = workspace / "model"
            model.mkdir()
            for name in ("model.bin", "config.json", "tokenizer.json"):
                (model / name).write_bytes(b"synthetic-model-presence-fixture")
            result = subprocess.run(
                [sys.executable, str(SCRIPT)], capture_output=True, text=True,
                env={**os.environ, "Paths__WorkspaceRoot": str(workspace), "WHISPER_MODEL_PATH": str(model)}, timeout=10,
            )

            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("container.ready", result.stdout.strip())
            self.assertEqual([], list((workspace / "jobs").iterdir()))

    def test_workspace_that_cannot_store_original_is_unhealthy(self):
        with tempfile.TemporaryDirectory() as directory:
            workspace = Path(directory)
            (workspace / "data").mkdir()
            with closing(sqlite3.connect(workspace / "data" / "jobs.sqlite")) as connection:
                connection.executescript("CREATE TABLE schema_migrations(version INTEGER); CREATE TABLE jobs(job_id TEXT);")
            model = workspace / "model"
            model.mkdir()
            for name in ("model.bin", "config.json", "tokenizer.json"):
                (model / name).write_bytes(b"synthetic-model-presence-fixture")
            (workspace / "jobs").write_bytes(b"not a directory")
            result = subprocess.run(
                [sys.executable, str(SCRIPT)], capture_output=True, text=True,
                env={**os.environ, "Paths__WorkspaceRoot": str(workspace), "WHISPER_MODEL_PATH": str(model)}, timeout=10,
            )

            self.assertEqual(1, result.returncode)
            self.assertIn("container.unhealthy: storage", result.stderr)

    def test_missing_local_model_is_unhealthy(self):
        with tempfile.TemporaryDirectory() as directory:
            workspace = Path(directory)
            (workspace / "data").mkdir()
            with closing(sqlite3.connect(workspace / "data" / "jobs.sqlite")) as connection:
                connection.executescript("CREATE TABLE schema_migrations(version INTEGER); CREATE TABLE jobs(job_id TEXT);")
            result = subprocess.run(
                [sys.executable, str(SCRIPT)], capture_output=True, text=True,
                env={**os.environ, "Paths__WorkspaceRoot": str(workspace),
                     "WHISPER_MODEL_PATH": str(workspace / "missing-model")}, timeout=10,
            )

            self.assertEqual(1, result.returncode)
            self.assertIn("container.unhealthy: whisper-model", result.stderr)

    def test_corrupt_database_is_unhealthy_and_unchanged(self):
        with tempfile.TemporaryDirectory() as directory:
            workspace = Path(directory)
            (workspace / "data").mkdir()
            database = workspace / "data" / "jobs.sqlite"
            database.write_bytes(b"not a SQLite database")
            result = subprocess.run(
                [sys.executable, str(SCRIPT)], capture_output=True, text=True,
                env={**os.environ, "Paths__WorkspaceRoot": str(workspace)}, timeout=10,
            )

            self.assertEqual(1, result.returncode)
            self.assertIn("container.unhealthy: database", result.stderr)
            self.assertEqual(b"not a SQLite database", database.read_bytes())


if __name__ == "__main__":
    unittest.main()
