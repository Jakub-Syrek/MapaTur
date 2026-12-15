import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ortho_edge as edge


class FineEdgeTests(unittest.TestCase):
    def test_should_preserve_bright_rock_texture_when_matching_a_lighter_survey(self):
        image = np.full((512, 512, 4), 170, np.uint8)
        image[..., 3] = 255
        image[0:2, 128, :3] = [[229]*3, [249]*3]
        mosaic = np.full((384, 384, 4), 170, np.uint8)
        mosaic[..., 3] = 255
        mosaic[:128, :, 3] = 0
        coarse = np.full_like(mosaic, 229)
        coarse[..., 3] = 255

        result = edge.match_fine(image, mosaic, coarse)

        self.assertTrue(229 <= result[0, 128, 0] < result[1, 128, 0] < 255)

    def test_should_finish_a_real_tile_and_keep_the_original(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            live, master = root / "live", root / "master"
            work, joined, out = root / "work", root / "joined", root / "new"
            for name in ("det05", "det25"):
                (joined / name).mkdir(parents=True)
            for p in (master / "det05/_sk-pilot-added.txt", work / "_masked.txt",
                      master / "det05/_white-alpha.txt"):
                p.parent.mkdir(parents=True, exist_ok=True)
                p.touch()
            np.save(work / "base.npy", np.zeros((10, 10, 3), np.uint8))
            pending = joined / "det25/_wms-derived-pending.txt"
            pending.write_text("2/2\n", encoding="utf-8")
            for level, i, v in (("det05", 12, 72), ("det25", 2, 123)):
                p = live / level / str(i) / f"{i}.webp"
                p.parent.mkdir(parents=True)
                Image.new("RGB", (512, 512), (v, v, v)).save(p, lossless=True)

            edge.finish(live, master, work, joined, out, 1)

            self.assertEqual(123, edge.read(out / "det05/12/12.webp")[0, 0, 0])
            self.assertEqual(72, edge.read(live / "det05/12/12.webp")[0, 0, 0])
            self.assertEqual(pending.read_bytes(), (out / "det25" / pending.name).read_bytes())

    def test_should_match_the_coarser_flight_at_a_fine_cut_but_keep_interior_pixels(self):
        image = np.full((512, 512, 4), 60, np.uint8)
        image[..., 3] = 255
        image[::2, :, :3] += 12
        mosaic = np.full((384, 384, 4), 66, np.uint8)
        mosaic[..., 3] = 255
        mosaic[:128, :, 3] = 0
        coarse = np.full_like(mosaic, 126)
        coarse[..., 3] = 255

        result = edge.match_fine(image, mosaic, coarse)

        self.assertEqual([132, 120, 72, 60], result[[0, 1, 508, 509], 128, 0].tolist())

    def test_should_preserve_uncovered_source_pixels_and_alpha(self):
        image = np.full((512, 512, 4), 255, np.uint8)
        image[..., 3] = 0
        mosaic = np.zeros((384, 384, 4), np.uint8)
        coarse = np.full_like(mosaic, 55)
        coarse[..., 3] = 255

        result = edge.match_fine(image, mosaic, coarse)

        np.testing.assert_array_equal(result, image)

    def test_should_read_registered_25cm_samples_across_a_column_change(self):
        def fetch(k):
            a = np.full((512, 512, 4), 45 if k[0] == 3 else 126, np.uint8)
            a[..., 3] = 255
            return a

        result = edge.coarse_window((19, 16), fetch)

        self.assertEqual([45, 126], result[190, [250, 261], 0].tolist())
