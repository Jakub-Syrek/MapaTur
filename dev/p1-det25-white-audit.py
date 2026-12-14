"""Read-only census of flat-white fill in the 2026-12-14 det25 stage."""

import csv
from pathlib import Path

import numpy as np
from PIL import Image


stage = Path("dem/ortho-detail/tatry/det25-p1-20261214")
repo = Path("dem/ortho-detail/tatry/det25")
keys = [line.strip() for line in (stage / "_wms-derived-pending.txt").read_text().splitlines()]
rows = []
for key in keys:
    i, j = key.split("/")
    with Image.open(stage / i / f"{j}.webp") as image:
        a = np.asarray(image.convert("RGB"))[::4, ::4]
    white = (a > 250).all(axis=2)
    black = (a < 8).all(axis=2)
    border = np.zeros(white.shape, bool)
    border[:4, :] = border[-4:, :] = True
    border[:, :4] = border[:, -4:] = True
    rows.append((key, float(white.mean()), float(white[border].mean()), float(black.mean())))

out = Path("dev/p1-det25-white-audit.csv")
with out.open("w", newline="", encoding="utf-8") as fp:
    writer = csv.writer(fp)
    writer.writerow(["key", "white_fraction", "border_white_fraction", "black_fraction"])
    writer.writerows(rows)
for threshold in (0.001, 0.02, 0.10, 0.50):
    print(f"white>{threshold:.1%}: {sum(r[1] > threshold for r in rows)}")
print("top white", sorted(rows, key=lambda row: row[1], reverse=True)[:12])
print("csv", out)
