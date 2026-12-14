import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ortho_coverage as coverage


def solid(side, value):
    image = np.full((side, side, 4), value, np.uint8)
    image[..., 3] = 255
    return image


class CoverageTests(unittest.TestCase):
    def test_should_remove_compressed_white_strip_even_when_exact_core_is_fragmented(self):
        image = solid(128, 75)
        image[:, -16:, :3] = 255
        image[:, -16::2, :3] = 253

        self.assertEqual(16 * 128, int(coverage.white_fill(image, sk=False).sum()))

    def test_should_ignore_dark_shadow_without_a_black_seed_on_boundary(self):
        image = solid(128, 13)
        image[1:-1, 1:-1, :3] = 3

        self.assertFalse(coverage.black_rim(image).any())

    def test_should_mask_black_coverage_and_near_black_connected_fringe(self):
        image = solid(128, 75)
        image[:, :36, :3] = 0
        image[:, 36:38, :3] = 7
        image[20:40, 50:60, :3] = 7

        self.assertEqual(38*128, int(coverage.black_rim(image).sum()))

    def test_should_remove_only_connected_flat_margin_and_codec_fringe(self):
        image = solid(128, 72)
        image[:13, :60, :3] = 255
        image[13, :60, :3] = 244
        image[40:100, 40:100, :3] = 255
        image[20:40, -8:, :3] = 255
        image[101:, 32:, :3] = 248

        mask = coverage.white_fill(image, sk=False)

        expected = np.zeros((128, 128), bool)
        expected[:14, :60] = True
        np.testing.assert_array_equal(expected, mask)

    def test_should_keep_bright_slovak_snow_at_tile_edge(self):
        image = solid(128, 90)
        image[:60, :, :3] = 255

        self.assertFalse(coverage.white_fill(image, sk=True).any())

    def test_should_keep_textured_snow_touching_edge(self):
        image = solid(128, 70)
        image[:50, :, :3] = 255
        image[:50:2, ::2, :3] = 243

        self.assertFalse(coverage.white_fill(image, sk=False).any())

    def test_should_ignore_transparent_rgb_and_black_in_5_by_5_mean(self):
        mosaic = solid(10, 255)
        mosaic[..., 3] = 0
        mosaic[2, 1] = [70, 90, 50, 255]
        mosaic[3, 1] = [50, 70, 30, 255]
        mosaic[2, 2] = [0, 0, 0, 255]

        reduced = coverage.reduce_fine(mosaic)

        self.assertEqual([[60, 80, 40, 255], [0, 0, 0, 0]], reduced[0].tolist())

    def test_should_weight_semipermeable_edge_by_alpha(self):
        mosaic = solid(5, 255)
        mosaic[..., 3] = 0
        mosaic[0, 0] = [40, 80, 120, 255]
        mosaic[0, 1] = [120, 160, 200, 85]

        self.assertEqual([60, 100, 140, 255], coverage.reduce_fine(mosaic)[0, 0].tolist())

    def test_should_use_real_coverage_only(self):
        detail, wms = solid(64, 80), solid(64, 140)
        detail[:5, :, 3] = 0
        wms[:, :10, 3] = 0

        result = coverage.transition(detail, wms, width=16)

        self.assertEqual([0, 140, 80, 80], [result[0, 5, 3], result[1, 25, 0],
                                          result[9, 5, 0], result[28, 25, 0]])

    def test_should_feather_from_valid_wms_at_actual_hole_without_changing_interior(self):
        detail, wms = solid(128, 60), solid(128, 160)
        detail[:, :33, 3] = 0

        row = coverage.transition(detail, wms, width=32)[64, :, 1].astype(int)

        self.assertTrue(row[33] == 160 and row[65] == 60 and np.abs(np.diff(row)).max() <= 5)

    def test_should_match_whole_mosaic_across_two_pages_with_halo(self):
        detail, wms = solid(192, 65), solid(192, 166)
        detail[51:131, :92, 3] = 0
        reference = coverage.transition(detail, wms, width=24)

        left = coverage.transition(detail[:, :120], wms[:, :120], width=24)
        right = coverage.transition(detail[:, 72:], wms[:, 72:], width=24)

        np.testing.assert_array_equal(reference, np.hstack((left[:, :96], right[:, 24:])))

    def test_should_retain_detail_contrast_inside_exposure_ramp(self):
        fine, other = solid(256, 60), solid(256, 160)
        fine[:, :32, 3] = 0
        fine[:, 32::2, :3] += 40

        row = coverage.transition(fine, other, width=128)[128, :, 0]

        self.assertGreaterEqual(int(row[64]) - int(row[65]), 38)
