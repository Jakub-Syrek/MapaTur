import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ortho_join as join


class JoinTests(unittest.TestCase):
    def test_should_finish_wms_only_overlay_without_a_flight_crossing(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            live, master = root / "live", root / "master"
            work, output = root / "work", root / "output"
            for path in (master / "det05/_sk-pilot-added.txt", master / "det25/_sk-pilot-added.txt",
                         master / "det25/_wms-derived.txt", work / "_new.txt",
                         work / "_masked.txt", work / "_overlay25.txt"):
                path.parent.mkdir(parents=True, exist_ok=True)
                path.touch()
            source = live / "det25/40/30.webp"
            source.parent.mkdir(parents=True)
            photo = np.full((512, 512, 3), 77, np.uint8)
            photo[:128] = 255
            Image.fromarray(photo).save(source, lossless=True)

            join.join(live, master, work, output, 1)

            with Image.open(output / "det25/40/30.webp") as result:
                self.assertEqual((0, 255), result.getchannel("A").getextrema())

    def test_should_match_real_dark_forest_without_a_threshold_edge(self):
        sk = np.indices(self.photo.shape[:2])[1] >= 128
        self.photo[:, :128, :3] = 15
        self.photo[:, 128:, :3] = 65

        result = join.match_surveys(self.photo, sk, radius=48)

        self.assertLessEqual(abs(int(result[100, 127, 0]) - int(result[100, 128, 0])), 2)

    def test_should_match_sides_of_an_irregular_boundary_without_removing_detail(self):
        sk = np.indices(self.photo.shape[:2])[1] >= 128

        result = join.match_surveys(self.photo, sk, radius=48)

        self.assertLessEqual(abs(int(result[100, 127, 0]) - int(result[100, 128, 0])), 2)
        self.assertGreater(int(result[100, 127, 0]) - int(result[101, 127, 0]), 13)

    def test_should_keep_both_sides_unchanged_without_overlap(self):
        sk = np.indices(self.photo.shape[:2])[1] >= 128
        self.photo[:, 90:166, 3] = 0

        result = join.match_surveys(self.photo, sk, radius=32)

        np.testing.assert_array_equal(result, self.photo)

    def setUp(self):
        self.photo = np.full((256, 256, 4), 70, np.uint8)
        self.photo[..., 3] = 255
        self.photo[:, 128:, :3] += 60
        self.photo[::2, :, :3] += 15

    def test_should_match_at_flight_line_and_preserve_local_contrast(self):
        result = join.balance(self.photo, cut=128, radius=80)

        self.assertEqual([115, 115, 100, 100], result[:2, 127:129, 1].ravel().tolist())

    def test_should_leave_pixels_outside_strip_and_alpha_identical(self):
        result = join.balance(self.photo, cut=128, radius=80)

        np.testing.assert_array_equal(result[:, :48], self.photo[:, :48])
        np.testing.assert_array_equal(result[..., 3], self.photo[..., 3])

    def test_should_not_balance_against_hidden_white(self):
        self.photo[:, 128:] = [255, 255, 255, 0]

        result = join.balance(self.photo, cut=128, radius=80)

        np.testing.assert_array_equal(result, self.photo)

    def test_should_not_change_a_gradual_ramp(self):
        self.photo[..., :3] = np.arange(256)[None, :, None]

        result = join.balance(self.photo, cut=128, radius=80)

        np.testing.assert_array_equal(result, self.photo)
