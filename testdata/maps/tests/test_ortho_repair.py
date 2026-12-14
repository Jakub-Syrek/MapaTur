import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ortho_repair as repair


class OrthoRepairTests(unittest.TestCase):
    def test_should_remove_wms_fill_using_unblended_image_and_keep_real_snow(self):
        source = self.pixels.copy()
        source[300:450, 180:330, :3] = 255
        mixed = source.copy()
        mixed[:80, :, :3] = 212

        final = repair.mask_wms_margin(mixed, source)

        self.assertEqual([0, 0, 255], list(final[[0, 130, 320], 220, 3]))

    def test_should_pull_halo_from_adjacent_tiles_in_map_order(self):
        def fetch(k):
            return np.full((512, 512, 4), k[0] + k[1]*10, np.uint8)

        canvas = repair.with_halo((5, 6), 16, fetch)

        np.testing.assert_array_equal([[54, 55, 56], [64, 65, 66], [74, 75, 76]],
                                      canvas[::271, ::271, 0])

    def test_should_keep_three_excluded_incomplete_parents_out_of_the_transition(self):
        partial = (232, 58)
        neighbourhood = set(repair.neighbours(partial))

        selected = repair.rim(neighbourhood - {partial}, {partial}, set(), set())

        self.assertNotIn(partial, selected)

    def test_should_protect_a_white_roof_interior_to_the_same_flight(self):
        area = {(i, j) for i in range(3) for j in range(3)}

        self.assertFalse(repair.at_coverage_edge((1, 1), area, set(), set()))

    def test_should_treat_a_slanted_cut_with_adjacent_sk_as_a_coverage_edge(self):
        area = {(i, j) for i in range(3) for j in range(3)}

        self.assertTrue(repair.at_coverage_edge((1, 1), area, {(2, 2)}, set()))

    def test_should_read_both_sides_of_base_cell_boundary(self):
        atlas = np.repeat(np.arange(32, dtype=np.uint8)[None, :, None], 3, axis=2)
        atlas = np.repeat(atlas, 16, axis=0)

        # 32 equally spaced pixel centres along the entire map width.
        result = repair.sample_base(atlas, np.arange(32) + .5, np.array([4.5]), (32, 16))

        np.testing.assert_array_equal(result[0, :, 0], np.arange(32))

    def test_should_keep_alpha_holes_in_both_surveys_when_matching_to_base(self):
        image = np.full((256, 256, 4), 80, np.uint8)
        image[..., 3] = 255
        image[:70, :, 3] = 0
        base = np.full((256, 256, 3), 160, np.uint8)

        result = repair.match_base(image, base, width=48)

        self.assertEqual([0, 160, 80], [result[30, 80, 3], result[70, 80, 0],
                                       result[160, 80, 0]])

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.live = self.root / "source"
        self.stage = self.root / "stage"
        self.key = (3, 5)
        self.src = repair.tile(self.live, self.key)
        self.src.parent.mkdir(parents=True)
        self.pixels = np.full((512, 512, 4), 80, np.uint8)
        self.pixels[..., 3] = 255
        self.pixels[:80, :, :3] = 255
        self.pixels[128:160, :, 3] = 0
        Image.fromarray(self.pixels).save(self.src, lossless=True, exact=True)

    def test_should_write_only_masked_copy_and_keep_previous_transparency(self):
        expected = self.pixels.copy()
        expected[:80, :, 3] = 0

        repair.mask_tile(self.live, self.stage, self.key)

        np.testing.assert_array_equal(expected, repair.read(repair.tile(self.stage, self.key)))
        np.testing.assert_array_equal(self.pixels, repair.read(self.src))

    def test_should_reject_existing_stage(self):
        self.stage.mkdir()

        with self.assertRaises(FileExistsError):
            repair.create_stage(self.stage, self.live)

    def test_should_reject_writing_under_live_sources(self):
        with self.assertRaises(ValueError):
            repair.create_stage(self.live / "subdir", self.live)

    def test_should_not_derive_incomplete_or_sk_parents(self):
        children = {(i, j) for i in range(15) for j in range(5)} - {(0, 0)}

        parents = repair.complete({(0, 0), (1, 0), (2, 0)}, children, sk={(2, 0)})

        self.assertEqual({(1, 0)}, parents)
