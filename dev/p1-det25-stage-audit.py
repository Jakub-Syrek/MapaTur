"""Read-only paired seam audit for the 2026-12-14 det25 stage."""

import argparse
import math
from functools import lru_cache
from pathlib import Path

import numpy as np
from PIL import Image


@lru_cache(maxsize=32)
def load(path):
    with Image.open(path) as image:
        return np.asarray(image.convert("RGBA"))


def lum(array):
    return array[..., 0] * 0.299 + array[..., 1] * 0.587 + array[..., 2] * 0.114


def strips(a, b, delta, strip):
    if delta == (1, 0):
        aa, bb = a[:, -strip:], b[:, :strip]
    elif delta == (-1, 0):
        aa, bb = a[:, :strip], b[:, -strip:]
    elif delta == (0, 1):
        aa, bb = a[-strip:], b[:strip]
    else:
        aa, bb = a[:strip], b[-strip:]
    return aa, bb


def edge_gap(a, b, delta, strip=8):
    aa, bb = strips(a, b, delta, strip)
    la, lb = lum(aa), lum(bb)
    if min(la.mean(), lb.mean()) < 20 or min(la.std(), lb.std()) < 3:
        return None
    return abs(float(np.median(la) - np.median(lb)))


def paired_gaps(a0, b0, a1, b1, delta, strip=8):
    # Compare only the same ground positions in both versions. Align the strips
    # by distance from the shared edge and discard NoData on either side.
    before = strips(a0, b0, delta, strip)
    after = strips(a1, b1, delta, strip)
    axis = 1 if delta[0] else 0
    sides = [before[0], np.flip(before[1], axis), after[0], np.flip(after[1], axis)]
    covered = np.logical_and.reduce([(a[..., 3] > 0) & (lum(a) > 16) for a in sides])
    if covered.mean() < .25:
        return None
    medians = [float(np.median(lum(a)[covered])) for a in sides]
    return abs(medians[0] - medians[1]), abs(medians[2] - medians[3])


def quantiles(values):
    if not values:
        return "none"
    a = np.asarray(values)
    return (f"n={len(a)} med={np.median(a):.2f} p90={np.percentile(a, 90):.2f} "
            f"p95={np.percentile(a, 95):.2f} p99={np.percentile(a, 99):.2f} "
            f">15={(a > 15).mean() * 100:.1f}%")


def main(stage, repo, full=False):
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
        step = 1 if full else max(1, math.ceil(len(pairs) / 400))
        before, after, changes = [], [], []
        for i, j, neighbour, delta in pairs[::step]:
            a0 = load(repo / str(i) / f"{j}.webp")
            b0 = load(repo / str(neighbour[0]) / f"{neighbour[1]}.webp")
            a1 = load(stage / str(i) / f"{j}.webp")
            peer = stage / str(neighbour[0]) / f"{neighbour[1]}.webp"
            b1 = load(peer) if peer.is_file() else b0
            if full:
                gaps = paired_gaps(a0, b0, a1, b1, delta)
                if gaps is None:
                    continue
                old, new = gaps
            else:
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
    parser.add_argument("--full", action="store_true", help="compare all edges on common coverage")
    args = parser.parse_args()
    main(args.stage, args.repo, args.full)
