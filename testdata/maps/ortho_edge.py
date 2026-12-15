"""Match the exposed 5 cm perimeter to the already finished 25 cm / base imagery."""
import argparse
import concurrent.futures as cf
import shutil
import time
from functools import lru_cache
from pathlib import Path

import numpy as np
from PIL import Image
from scipy import ndimage as ndi

from ortho_coverage import black_rim, transition
from ortho_join import adjusted
from ortho_repair import (create_stage, keys, manifest, neighbours, read, record,
                          sample_base, tile, write)


def coarse_window(key, fetch):
    """Sample three 25.6 m child spans with pixel centres aligned to the 25 cm grid."""
    coords = []
    for value in key:
        centres = ((value-1)*512 + 4*np.arange(384) + 2) // 5
        coords.append(np.divmod(centres, 512))
    (ix, px), (iy, py) = coords
    a = np.empty((384, 384, 4), np.uint8)
    for i in np.unique(ix):
        for j in np.unique(iy):
            x, y = ix == i, iy == j
            a[np.ix_(y, x)] = fetch((i, j))[np.ix_(py[y], px[x])]
    return a


def match_fine(photo, mosaic, guide):
    # The proxy spans a 25.6 m halo. The exposure ramp has an 18 m reach.
    # Lift only the colour difference back to source resolution. Do not copy
    # low-resolution photo texture or change the boundary of the fine image.
    if mosaic[..., 3].all():
        return photo
    matched = transition(mosaic, guide, width=90)
    valid = (mosaic[..., 3] != 0).astype(np.float32)
    weights = ndi.uniform_filter(valid, size=3)
    delta = np.empty((512, 512, 3), np.float32)
    for channel in range(3):
        difference = matched[..., channel].astype(np.float32) - mosaic[..., channel]
        field = ndi.uniform_filter(difference * valid, size=3) / np.maximum(weights, .01)
        delta[..., channel] = np.asarray(Image.fromarray(field).resize(
            (512, 512), Image.Resampling.BILINEAR, box=(128, 128, 256, 256)))
    # Exact black remains the seed used by OrthoBake, even beside a valid bright pixel.
    delta[(photo[..., 0] | photo[..., 1] | photo[..., 2]) == 0] = 0
    # Roll off neutral highlights instead of clipping bright rock/snow to white.
    # For a fixed lift the mapping stays increasing above 232, with 255 fixed.
    rgb = photo[..., :3].astype(np.float32)
    before = np.minimum(np.minimum(rgb[..., 0], rgb[..., 1]), rgb[..., 2])
    target = rgb + delta
    white = np.minimum(np.minimum(target[..., 0], target[..., 1]), target[..., 2])
    lift = np.maximum(white - before, 0)
    excess = np.maximum(white - 232, 0) * lift / (23 + lift)
    # Rounding alone must not turn a textured near-white into a new white seed.
    excess = np.maximum(excess, white - np.maximum(254, before))
    delta -= excess[..., None]
    return adjusted(photo, delta)


def finish(live, master, prepared, joined, output, workers):
    start = time.monotonic()
    create_stage(output, live, master / "det05", master / "det25", prepared, joined)
    dest = output / "det05"
    dest.mkdir()
    original = joined / "det05"
    replaced = keys(original)
    coarse = keys(joined / "det25")
    available = keys(live / "det25")
    sk = manifest(master / "det05/_sk-pilot-added.txt")
    fine = keys(live / "det05")
    masks = manifest(prepared / "_masked.txt") | manifest(master / "det05/_white-alpha.txt")
    fringe = {k for k in fine-sk if k in masks or any(n not in fine for n in neighbours(k))}
    scope = {n for k in fringe for n in neighbours(k) if n in fine}
    locked = {(232, 58), (258, 58), (286, 58)}
    scope = {k for k in scope if (k[0]//5, k[1]//5) not in locked}
    atlas = np.load(prepared / "base.npy", mmap_mode="r")
    empty = np.zeros((128, 128, 4), np.uint8)

    @lru_cache(maxsize=128)
    def guide(k):
        a = np.zeros((512, 512, 4), np.uint8)
        if k in available:
            a = read(tile((joined if k in coarse else live) / "det25", k))
            a[black_rim(a), 3] = 0
        hole = a[..., 3] == 0
        if hole.any():
            axis = (np.arange(512) + .5)*.25
            base = sample_base(atlas, k[0]*128 + axis, k[1]*128 + axis)
            a[hole, :3] = base[hole]
            a[hole, 3] = 255
        return a

    def source(k):
        return tile(original if k in replaced else live / "det05", k)

    @lru_cache(maxsize=256)
    def proxy(k):
        if k not in fine:
            return empty
        a = read(source(k))
        a[black_rim(a), 3] = 0
        reduced = np.array(Image.fromarray(a).reduce(4))
        reduced[..., 3] = (reduced[..., 3] >= 128) * 255
        return reduced

    def process(k):
        mosaic = np.empty((384, 384, 4), np.uint8)
        for n in neighbours(k):
            x = (n[0]-k[0]+1)*128
            y = (n[1]-k[1]+1)*128
            mosaic[y:y+128, x:x+128] = proxy(n)
        if mosaic[..., 3].all() or not mosaic[128:256, 128:256, 3].any():
            return
        photo = read(source(k))
        corrected = match_fine(photo, mosaic, coarse_window(k, guide))
        if not np.array_equal(photo, corrected):
            write(tile(dest, k), corrected)

    with cf.ThreadPoolExecutor(workers) as pool:
        for i, _ in enumerate(pool.map(process, sorted(scope)), 1):
            if i % 1000 == 0:
                print(f"{i}/{len(scope)} t={time.monotonic()-start:.0f}s", flush=True)
    del atlas
    changed = keys(dest)
    for k in sorted(replaced - changed):
        dst = tile(dest, k)
        dst.parent.mkdir(exist_ok=True, parents=True)
        shutil.copy2(tile(original, k), dst)
    shutil.copytree(joined / "det25", output / "det25")
    record(output / "_edge.txt", changed)
    print(f"Edge={len(changed)}, total={len(replaced|changed)}, t={time.monotonic()-start:.0f}s")


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for arg in ("live", "master", "stage", "joined", "output"):
        p.add_argument("--"+arg, required=True, type=Path)
    p.add_argument("--workers", type=int, default=6)
    args = p.parse_args()
    finish(args.live, args.master, args.stage, args.joined, args.output, args.workers)
