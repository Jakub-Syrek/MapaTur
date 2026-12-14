import importlib.util
import tempfile
import unittest
from pathlib import Path

from PIL import Image


SCRIPT = Path(__file__).resolve().parents[3] / "testdata/maps/derive-det25-from-det05.py"
SPEC = importlib.util.spec_from_file_location("derive_det25", SCRIPT)
derive = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(derive)


class DeriveDet25Tests(unittest.TestCase):
    def test_should_select_only_complete_unlisted_pl_parents(self):
        # Arrange
        parents = {(1, 1), (2, 2), (3, 3), (4, 4)}
        children = {
            (5 * i + di, 5 * j + dj)
            for i, j in {(1, 1), (2, 2), (3, 3)}
            for di in range(5)
            for dj in range(5)
        }
        children.add((20, 20))

        # Act
        selected, partial = derive.select_scope(
            parents, children, sk={(2, 2)}, already_derived={(3, 3)}
        )

        # Assert
        self.assertEqual(([(1, 1)], 1), (selected, partial))

    def test_should_stage_tile_without_changing_original_or_backup(self):
        # Arrange
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            fine = root / "det05"
            coarse = root / "det25"
            backup = root / "det25-prewms"
            stage = root / "stage"
            original = coarse / "1" / "1.webp"
            original.parent.mkdir(parents=True)
            Image.new("RGB", (2, 2), (200, 30, 30)).save(original, "WEBP")
            original_bytes = original.read_bytes()
            for di in range(5):
                for dj in range(5):
                    child = fine / str(5 + di) / f"{5 + dj}.webp"
                    child.parent.mkdir(parents=True, exist_ok=True)
                    Image.new("RGB", (2, 2), (30, 100, 150)).save(child, "WEBP")

            # Act
            result = derive.derive_one(
                (1, 1), det05_dir=fine, output_dir=stage, tile_pixels=2,
            )

            # Assert
            self.assertEqual((1, 1, None), result)
            self.assertTrue((stage / "1" / "1.webp").is_file())
            self.assertEqual(original_bytes, original.read_bytes())
            self.assertFalse(backup.exists())


if __name__ == "__main__":
    unittest.main()
