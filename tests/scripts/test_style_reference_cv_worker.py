"""Проверки versioned CLI локального CV-worker без внешних зависимостей."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


WORKER = Path(__file__).resolve().parents[2] / "scripts" / "style-reference-cv-worker.py"


def write_ppm(path, width, height, pixels):
    path.write_bytes(
        f"P6\n{width} {height}\n255\n".encode("ascii") + bytes(pixels)
    )


class StyleReferenceCvWorkerTests(unittest.TestCase):
    def test_classifies_objective_frame_features_without_returning_image_content(self):
        with tempfile.TemporaryDirectory(prefix="style cv ") as directory:
            frame = Path(directory) / "warm frame.ppm"
            write_ppm(frame, 4, 4, [220, 100, 40] * 16)

            result = subprocess.run(
                [sys.executable, str(WORKER), "--frame", str(frame),
                 "--hard-cut-count", "2"],
                capture_output=True, encoding="utf-8", timeout=10,
            )

            self.assertEqual(0, result.returncode, result.stderr)
            document = json.loads(result.stdout)
            self.assertEqual(1, document["schemaVersion"])
            self.assertEqual("1.0.0", document["analyzerVersion"])
            self.assertEqual("Vibrant", document["palette"]["value"])
            self.assertEqual("Balanced", document["exposure"]["value"])
            self.assertEqual("None", document["captions"]["value"])
            self.assertEqual("Cut", document["transitions"]["value"])
            self.assertNotIn(str(frame), result.stdout)
            self.assertNotIn("text", result.stdout.lower())

    def test_rejects_invalid_or_traversing_frame_input(self):
        with tempfile.TemporaryDirectory(prefix="style cv invalid ") as directory:
            root = Path(directory)
            invalid = root / "invalid.ppm"
            invalid.write_bytes(b"not an image")
            for frame in (invalid, root / ".." / "outside.ppm"):
                with self.subTest(frame=frame):
                    result = subprocess.run(
                        [sys.executable, str(WORKER), "--frame", str(frame),
                         "--hard-cut-count", "0"],
                        capture_output=True, encoding="utf-8", timeout=10,
                    )
                    self.assertNotEqual(0, result.returncode)
                    self.assertEqual("", result.stdout)
                    self.assertIn("style_cv.invalid_input", result.stderr)


if __name__ == "__main__":
    unittest.main()
