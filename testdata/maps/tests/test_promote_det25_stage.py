import importlib.util
import tempfile
import unittest
from pathlib import Path

from PIL import Image


SCRIPT = Path(__file__).resolve().parents[3] / "testdata/maps/promote-det25-stage.py"
SPEC = importlib.util.spec_from_file_location("promote_det25", SCRIPT)
promote = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(promote)


def write_tile(path, colour):
    path.parent.mkdir(parents=True, exist_ok=True)
    Image.new("RGB", (2, 2), colour).save(path, "WEBP")


class PromoteDet25Tests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        root = Path(self.temp.name)
        self.stage = root / "stage"
        self.repo = root / "repo"
        self.live = root / "live"
        self.backup = root / "backup"
        self.derived = self.repo / "_wms-derived.txt"
        self.sk = self.repo / "_sk-pilot-added.txt"
        write_tile(self.stage / "1/2.webp", (25, 100, 150))
        write_tile(self.repo / "1/2.webp", (100, 100, 100))
        write_tile(self.live / "1/2.webp", (100, 100, 100))
        (self.stage / "_wms-derived-pending.txt").write_text("1/2\n", encoding="utf-8")
        self.derived.write_text("", encoding="utf-8")
        self.sk.write_text("", encoding="utf-8")

    def tearDown(self):
        self.temp.cleanup()

    def test_should_preserve_original_and_promote_stage_to_both_trees(self):
        # Arrange
        original = (self.repo / "1/2.webp").read_bytes()
        staged = (self.stage / "1/2.webp").read_bytes()

        # Act
        promote.promote(self.stage, self.repo, self.live, self.backup,
                        self.derived, self.sk, tile_pixels=2)

        # Assert
        self.assertEqual(original, (self.backup / "1/2.webp").read_bytes())
        self.assertEqual(staged, (self.repo / "1/2.webp").read_bytes())
        self.assertEqual(staged, (self.live / "1/2.webp").read_bytes())
        self.assertEqual("1/2\n", self.derived.read_text(encoding="utf-8"))

    def test_should_be_safe_to_resume_after_complete_promotion(self):
        # Arrange
        promote.promote(self.stage, self.repo, self.live, self.backup,
                        self.derived, self.sk, tile_pixels=2)
        original = (self.backup / "1/2.webp").read_bytes()

        # Act
        promote.promote(self.stage, self.repo, self.live, self.backup,
                        self.derived, self.sk, tile_pixels=2)

        # Assert
        self.assertEqual(original, (self.backup / "1/2.webp").read_bytes())

    def test_should_resume_after_repo_copy_but_before_live_copy(self):
        # Arrange
        original = (self.repo / "1/2.webp").read_bytes()
        staged = (self.stage / "1/2.webp").read_bytes()
        promote.atomic_copy(self.repo / "1/2.webp", self.backup / "1/2.webp")
        promote.atomic_copy(self.stage / "1/2.webp", self.repo / "1/2.webp")

        # Act
        promote.promote(self.stage, self.repo, self.live, self.backup,
                        self.derived, self.sk, tile_pixels=2)

        # Assert
        self.assertEqual(original, (self.backup / "1/2.webp").read_bytes())
        self.assertEqual(staged, (self.live / "1/2.webp").read_bytes())

    def test_should_reject_live_mismatch_before_any_write(self):
        # Arrange
        write_tile(self.live / "1/2.webp", (200, 200, 200))
        original = (self.repo / "1/2.webp").read_bytes()

        # Act and assert
        with self.assertRaises(ValueError):
            promote.promote(self.stage, self.repo, self.live, self.backup,
                            self.derived, self.sk, tile_pixels=2)
        self.assertEqual(original, (self.repo / "1/2.webp").read_bytes())
        self.assertFalse(self.backup.exists())


if __name__ == "__main__":
    unittest.main()
