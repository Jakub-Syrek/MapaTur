"""Offline local exposure matching for known Tatry survey joins, after ortho_repair."""
import argparse
import concurrent.futures as cf
import shutil
import time
from functools import lru_cache
from pathlib import Path

import numpy as np
from scipy import ndimage as ndi

from ortho_repair import (children, create_stage, finish_wms, keys, manifest, neighbours, parent,
                          read, record, tile, with_halo, write)


# Repeated steps in the aligned source images, in 25 cm grid coordinates.
# Axis (0=x, 1=y), tile, pixel, inclusive range along the other axis.
FLIGHTS = (
    (0, 319, 169, 76, 166),
    (1, 112, 171, 213, 318),
    (0, 230, 321, 60, 158),
    (0, 212, 454, 94, 129),
    (1, 166, 353, 289, 319),
    (1, 94, 111, 213, 229),
    (1, 130, 232, 213, 230),
    (0, 301, 302, 58, 75),
    (1, 76, 51, 303, 319),
)


def adjusted(image, diff):
    out = image.copy()
    rgb = out[..., :3]
    change = image[..., 3] != 0
    candidate = np.clip(np.rint(rgb + diff), 1, 255).astype(np.uint8)
    np.copyto(rgb, candidate, where=change[..., None] & (diff != 0))
    return out


def balance(image, *, cut, radius):
    """Match the two sides of a registered straight cut, keeping texture in place."""
    left, right = image[:, cut-2:cut], image[:, cut:cut+2]
    valid = np.all(left[..., 3] != 0, axis=1) & np.all(right[..., 3] != 0, axis=1)
    delta = right[..., :3].mean(1) - left[..., :3].mean(1)
    weight = ndi.uniform_filter1d(valid.astype(float), 41)
    local = ndi.uniform_filter1d(delta * valid[:, None], 41, axis=0)
    local /= np.maximum(.25, weight[:, None])
    # Suppress gentle lighting gradients and limit the correction on real contrast edges.
    strength = np.clip((np.max(np.abs(local), axis=1) - 3) / 9, 0, 1) * valid
    offset = np.clip(local * .5, -55, 55) * strength[:, None]
    x = np.arange(image.shape[1]) - cut + .5
    ramp = np.clip(1 - (np.abs(x)-.5) / radius, 0, 1)
    factor = -np.sign(x) * ramp*ramp*(3 - 2*ramp)
    return adjusted(image, (offset[:, None, :] * factor[None, :, None]).astype(np.float32))


def match_surveys(image, sk, *, radius):
    """Match low frequencies across mixed PL/SK coverage, excluding missing samples."""
    # Black NoData was resolved into alpha upstream. Forest shadows remain valid
    # on both sides, including pixels that straddle the codec fringe threshold.
    valid = image[..., 3] > 0
    left = (valid & ~sk).astype(np.float32)
    right = (valid & sk).astype(np.float32)
    window = 2*radius + 1
    plw, skw = (ndi.uniform_filter(a, window) for a in (left, right))
    total = np.maximum(plw + skw, .01)
    influence = np.where(sk, -plw, skw) / total
    influence *= np.clip(np.minimum(plw, skw)*8, 0, 1) * valid
    if not influence.any():
        return image
    offset = np.empty((*valid.shape, 3), np.float32)
    for c in range(3):
        value = image[..., c]
        pl_mean = ndi.uniform_filter(value * left, window) / np.maximum(plw, .01)
        sk_mean = ndi.uniform_filter(value * right, window) / np.maximum(skw, .01)
        offset[..., c] = np.clip((sk_mean - pl_mean) * influence, -50, 50)
    return adjusted(image, offset)


def join(live, master, prepared, output, workers):
    start = time.monotonic()
    create_stage(output, live, master / "det05", master / "det25", prepared)
    for level in ("det05", "det25"):
        (output / level).mkdir()
    domain = manifest(master / "det25/_wms-derived.txt") | manifest(prepared / "_new.txt")
    sk = manifest(master / "det05/_sk-pilot-added.txt")
    old_mask = manifest(prepared / "_masked.txt")
    overlay = manifest(prepared / "_overlay25.txt")
    sources = keys(live / "det25")
    mixed = {parent(c) for c in sk if parent(c) in domain}
    border = {n for k in mixed for n in neighbours(k) if n in domain}
    cuts = {}
    locked = {(232, 58), (258, 58), (286, 58)}
    for axis, col, pos, low, high in FLIGHTS:
        for idx in range(low, high+1):
            k = (col, idx) if axis == 0 else (idx, col)
            if k in sources and k not in locked:
                cuts.setdefault(k, []).append((axis, pos, idx-low, high-idx))
    scope = set(cuts) | border
    print(f"Survey edge {len(border)} flight lines {len(cuts)}", flush=True)
    empty = np.zeros((512, 512, 4), np.uint8)

    @lru_cache(maxsize=96)
    def fetch(k):
        if k not in sources:
            return empty
        a = read(tile((prepared if k in overlay else live) / "det25", k))
        a[(a[..., 0] | a[..., 1] | a[..., 2]) == 0, 3] = 0
        return a

    def apply(k):
        pad = 64
        original = fetch(k)
        image = with_halo(k, pad, fetch)
        if k in border:
            # Infer ownership from the common map origin. 512/5 is fractional.
            axis = (np.arange(-pad, 512+pad)+.5)*5/512
            ix = np.floor(axis).astype(int)
            grid = np.array([[(k[0]*5+x, k[1]*5+y) in sk for x in range(-1, 6)]
                            for y in range(-1, 6)])
            owner = grid[ix[:, None]+1, ix[None, :]+1]
            image = match_surveys(image, owner, radius=56)
        for axis, pos, lo, hi in cuts.get(k, ()):
            work = image.swapaxes(0, 1) if axis else image
            result = balance(work, cut=pos+pad, radius=min(72, pos-1, 511-pos))
            # Fade at the ends of the flight line so no new cross seam is introduced.
            if lo == 0 or hi == 0:
                rows = np.arange(len(work)) - pad
                fade = np.clip((rows if lo == 0 else 511-rows) / pad, 0, 1)
                result = adjusted(work, (result.astype(float)-work)[..., :3] * fade[:, None, None])
            image = result.swapaxes(0, 1) if axis else result
        corrected = image[pad:-pad, pad:-pad]
        diff = corrected[..., :3].astype(np.int16) - original[..., :3]
        if not diff.any():
            return
        write(tile(output / "det25", k), corrected)
        if k not in domain:
            return
        # The same additive field at both resolutions avoids an exposure change on zoom.
        # Only the colour difference is sampled. Original 5 cm texture and alpha survive.
        for c in children(k):
            x = ((c[0] % 5) * 512 + np.arange(512)) // 5
            y = ((c[1] % 5) * 512 + np.arange(512)) // 5
            if not diff[y[0]:y[-1]+1, x[0]:x[-1]+1].any():
                continue
            src = (prepared if c in old_mask else live) / "det05"
            photo = read(tile(src, c))
            offset = diff[y[:, None], x[None, :]].copy()
            offset[(photo[..., 0] | photo[..., 1] | photo[..., 2]) == 0] = 0
            moved = adjusted(photo, offset)
            if not np.array_equal(photo, moved):
                write(tile(output / "det05", c), moved)

    with cf.ThreadPoolExecutor(workers) as pool:
        for i, _ in enumerate(pool.map(apply, sorted(scope)), 1):
            if i % 200 == 0:
                print(f"{i}/{len(scope)} t={time.monotonic()-start:.0f}s", flush=True)
    for name, known in (("det05", old_mask), ("det25", overlay)):
        target = output / name
        changed = keys(target)
        record(output / f"_tone-{name}.txt", changed)
        for k in sorted(known - changed):
            dst = tile(target, k)
            dst.parent.mkdir(exist_ok=True, parents=True)
            shutil.copy2(tile(prepared / name, k), dst)
        print(f"{name} matched={len(changed)}, total={len(known|changed)}")
    sk25 = manifest(master / "det25/_sk-pilot-added.txt")
    finish_wms(live, output, sources - domain - sk25 - locked, workers)
    record(output / "det25/_wms-derived-pending.txt", manifest(prepared / "_new.txt"))
    print(f"Finished in {time.monotonic()-start:.0f}s")


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for arg in ("live", "master", "stage", "output"):
        p.add_argument("--"+arg, required=True, type=Path)
    p.add_argument("--workers", type=int, default=6)
    args = p.parse_args()
    join(args.live, args.master, args.stage, args.output, args.workers)
