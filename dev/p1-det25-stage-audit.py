"""Read-only paired seam audit for the 2026-12-14 det25 stage."""

import argparse
import math
from pathlib import Path

import numpy as np
from PIL import Image


def load(path):
    with Image.open(path) as image:
        return np.asarray(image.convert("RGB"), dtype=np.float32)


def lum(array):
    return array[..., 0] * 0.299 + array[..., 1] * 0.587 + array[..., 2] * 0.114


def edge_gap(a, b, delta, strip=8):
    if delta == (1, 0):
        aa, bb = a[:, -strip:], b[:, :strip]
    elif delta == (-1, 0):
        aa, bb = a[:, :strip], b[:, -strip:]
    elif delta == (0, 1):
        aa, bb = a[-strip:], b[:strip]
    else:
        aa, bb = a[:strip], b[-strip:]
    la, lb = lum(aa), lum(bb)
    if min(la.mean(), lb.mean()) < 20 or min(la.std(), lb.std()) < 3:
        return None
    return abs(float(np.median(la) - np.median(lb)))


def quantiles(values):
    if not values:
        return "none"
    a = np.asarray(values)
    return (f"n={len(a)} med={np.median(a):.2f} p90={np.percentile(a, 90):.2f} "
            f"p95={np.percentile(a, 95):.2f} p99={np.percentile(a, 99):.2f} "
            f">15={(a > 15).mean() * 100:.1f}%")


def main(stage, repo):
    keys = {tuple(map(int, line.split("/"))) for line in
            (stage / "_wms-derived-pending.txt").read_text().splitlines()}
    boundary, inner = [], []
    for i, j in sorted(keys):
        for delta in ((1, 0), (0, 1), (-1, 0), (0, -1)):
            neighbour = i + delta[0], j + delta[1]
            other_in_stage = neighbour in keys
            if other_in_stage and (delta[0] < 0 or delta[1] < 0):
                continue
            if not other_in_stage and not (repo / str(neighbour[0]) / f"{neighbour[1]}.webp").is_file():
                continue
            pair = (i, j, neighbour, delta)
            (inner if other_in_stage else boundary).append(pair)
    print(f"stage={len(keys)} boundary_pairs={len(boundary)} inner_pairs={len(inner)}")
    for label, pairs in (("boundary", boundary), ("inner", inner)):
        step = max(1, math.ceil(len(pairs) / 400))
        before, after, changes = [], [], []
        for i, j, neighbour, delta in pairs[::step]:
            a0 = load(repo / str(i) / f"{j}.webp")
            b0 = load(repo / str(neighbour[0]) / f"{neighbour[1]}.webp")
            a1 = load(stage / str(i) / f"{j}.webp")
            b1 = (load(stage / str(neighbour[0]) / f"{neighbour[1]}.webp")
                  if neighbour in keys else b0)
            old, new = edge_gap(a0, b0, delta), edge_gap(a1, b1, delta)
            if old is not None and new is not None:
                before.append(old)
                after.append(new)
                changes.append((new - old, i, j, neighbour))
        print(f"{label} old: {quantiles(before)}")
        print(f"{label} new: {quantiles(after)}")
        print(f"{label} worst increases: {sorted(changes, reverse=True)[:8]}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("stage", type=Path)
    parser.add_argument("repo", type=Path)
    args = parser.parse_args()
    main(args.stage, args.repo)
