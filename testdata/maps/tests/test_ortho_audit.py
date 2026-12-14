import importlib.util
import unittest
from pathlib import Path

import numpy as np


SCRIPT = Path(__file__).resolve().parents[3] / "dev/p1-det25-stage-audit.py"
SPEC = importlib.util.spec_from_file_location("ortho_audit", SCRIPT)
audit = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(audit)


class AuditTests(unittest.TestCase):
    def test_should_ignore_pixels_without_common_coverage(self):
        a = np.full((32, 32, 4), 90, dtype=np.uint8)
        b = a.copy()
        a[::2, :, :3] = 140
        b[::2, :, :3] = 140
        a[:12, :, :3] = 255
        a[:12, :, 3] = 0

        result = audit.paired_gaps(a, b, a, b, (1, 0))

        self.assertEqual((0, 0), result)

    def test_should_skip_comparison_when_one_variant_has_no_overlap(self):
        a = np.full((32, 32, 4), 255, dtype=np.uint8)
        a[::2, :, :3] = 90
        b = np.zeros_like(a)

        self.assertIsNone(audit.paired_gaps(a, a, b, a, (0, 1)))
