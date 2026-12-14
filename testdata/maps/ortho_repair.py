"""Build a sparse, offline replacement layer. Never write into source tiles or renderer data."""
import argparse
import concurrent.futures as cf
import math
import os
import time
from pathlib import Path

import numpy as np
from PIL import Image

from ortho_coverage import black_rim, reduce_fine, transition, white_fill


MAP_METRES = (.9 * 111320 * math.cos(math.radians(49.25)), .3 * 111320)


def build_atlas(live, stage):
    """Tatry base, same grid and resolution as the 4x2 runtime base textures."""
    dst = stage / "base.npy"
    if dst.exists():
        raise FileExistsError(dst)
    tmp = dst.with_suffix(".tmp")
    atlas = np.lib.format.open_memmap(tmp, mode="w+", dtype=np.uint8, shape=(10924, 32768, 3))
    for row in range(2):
        for col in range(4):
            limit = Image.MAX_IMAGE_PIXELS
            try:
                Image.MAX_IMAGE_PIXELS = 16384 * 10923
                src = Image.open(live.parent.parent / f"tatry-ortho-r{row}-c{col}.png")
            finally:
                Image.MAX_IMAGE_PIXELS = limit
            with src:
                if src.size != (16384, 10923):
                    raise ValueError(f"Unexpected base geometry {src.size}")
                image = src.resize((8192, 5462), Image.Resampling.BOX).convert("RGB")
                atlas[row*5462:(row+1)*5462, col*8192:(col+1)*8192] = np.asarray(image)
    del atlas
    tmp.rename(dst)


def sample_base(atlas, x, y, extent=MAP_METRES):
    """Bilinear lookup using ground coordinates, including samples across atlas joins."""
    h, w = atlas.shape[:2]
    px, py = x*w/extent[0], y*h/extent[1]
    if px.min() < 0 or py.min() < 0 or px.max() > w or py.max() > h:
        raise ValueError("Outside Tatry coverage")
    x0, x1 = max(0, int(px.min())-1), min(w, int(px.max())+2)
    y0, y1 = max(0, int(py.min())-1), min(h, int(py.max())+2)
    chip = Image.fromarray(atlas[y0:y1, x0:x1])
    dx = (px[1]-px[0])/2 if len(x) > 1 else .5
    dy = (py[1]-py[0])/2 if len(y) > 1 else .5
    rect = (px[0]-x0-dx, py[0]-y0-dy, px[-1]-x0+dx, py[-1]-y0+dy)
    return np.asarray(chip.resize((len(x), len(y)), Image.Resampling.BILINEAR, box=rect))


def match_base(image, base, *, width):
    guide = np.empty_like(image)
    guide[..., :3] = base
    guide[..., 3] = 255
    result = transition(image, guide, width=width)
    result[image[..., 3] == 0] = 0
    return result


def tile(root, key):
    return root / str(key[0]) / f"{key[1]}.webp"


def read(path):
    with Image.open(path) as im:
        if im.size != (512, 512):
            raise ValueError(f"Bad tile: {path} {im.size}")
        return np.array(im.convert("RGBA"))


def write(path, rgba):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("xb") as f:
        Image.fromarray(rgba).save(f, "WEBP", lossless=True, exact=True, method=1)


def create_stage(stage, *sources):
    if any(stage.resolve().is_relative_to(root.resolve()) for root in sources):
        raise ValueError("Choose a separate output directory")
    stage.mkdir(parents=True)


def keys(root):
    return {(int(d.name), int(f.name[:-5]))
            for d in os.scandir(root) if d.name.isdigit() and d.is_dir()
            for f in os.scandir(d.path) if f.name.endswith(".webp")}


def manifest(path):
    return {tuple(map(int, row.split()[0].split("/"))) for row in
            path.read_text(encoding="utf-8-sig").splitlines() if row.strip()}


def record(path, scope):
    with path.open("x", encoding="utf-8") as f:
        for i, j in sorted(scope):
            f.write(f"{i}/{j}\n")


def children(key):
    for y in range(5):
        for x in range(5):
            yield key[0]*5 + x, key[1]*5 + y


def parent(key):
    return key[0] // 5, key[1] // 5


def complete(parents, fine, sk):
    return {k for k in parents - sk if all(c in fine for c in children(k))}


def at_coverage_edge(key, fine, sk, partial):
    return key in partial or any(n not in fine or n in sk for n in neighbours(key))


def neighbours(key):
    return ((key[0]+x, key[1]+y) for y in (-1, 0, 1) for x in (-1, 0, 1))


def mask_tile(src, dst, key, *, sk=False, at_edge=True):
    a = read(tile(src, key))
    mask = white_fill(a, sk=sk, at_edge=at_edge)
    if a[..., 3][mask].any():
        a[mask, 3] = 0
        write(tile(dst, key), a)
    return a


def mask_wms_margin(mixed, source):
    """Unblended WMS can have white fill too. Only use this on WMS-only parents."""
    out = mixed.copy()
    out[white_fill(source, sk=False), 3] = 0
    return out


def finish_wms(live, output, wms_only, workers):
    """Carry the original footprint through final colour matching, even outside the fine grid."""
    dest = output / "det25"

    def finish(k):
        source = read(tile(live / "det25", k))
        target = tile(dest, k)
        mixed = read(target) if target.is_file() else source
        out = mask_wms_margin(mixed, source)
        if np.array_equal(out[..., 3], mixed[..., 3]):
            return None
        # Replace only files in this newly created output directory.
        tmp = target.with_suffix(".pending")
        write(tmp, out)
        tmp.replace(target)
        return k

    with cf.ThreadPoolExecutor(workers) as pool:
        added = set(filter(None, pool.map(finish, sorted(wms_only))))
    record(output / "_wms-fill.txt", added)
    print(f"Final WMS coverage masks: {len(added)}")


def prepare(live, master, stage, workers):
    create_stage(stage, live, master / "det05", master / "det25", master / "det25-prewms")
    start = time.monotonic()
    fine = keys(live / "det05")
    coarse = keys(live / "det25")
    sk = manifest(master / "det05/_sk-pilot-added.txt")
    old = manifest(master / "det25/_wms-derived.txt")
    domain = complete(coarse, fine, manifest(master / "det25/_sk-pilot-added.txt"))
    if not old <= domain:
        raise ValueError("An existing derived tile is missing a source child")
    new = domain - old
    record(stage / "_new.txt", new)
    # Revisit historical partials. Also check previously derived tiles for hidden white
    # that the former RGB conversion brought back, even outside the partial manifest.
    suspects = (manifest(master / "det05/_partial.txt") |
                manifest(master / "det05/_white-alpha.txt"))
    extra = {k for k in fine - sk if parent(k) not in domain}
    print(f"fine={len(fine)} coarse={len(coarse)} old={len(old)} new={len(new)} "
          f"other edge children={len(extra)}", flush=True)

    def has_white(k):
        a = read(tile(live / "det25", k))
        return k if np.count_nonzero((a[..., 0] == 255) & (a[..., 1] == 255)
                                    & (a[..., 2] == 255)) >= 10 else None

    def child(k):
        return mask_tile(live / "det05", stage / "det05", k, sk=k in sk,
                         at_edge=at_coverage_edge(k, fine, sk, suspects))

    def build(k):
        mos = np.empty((2560, 2560, 4), np.uint8)
        for c in children(k):
            x, y = (c[0] % 5) * 512, (c[1] % 5) * 512
            mos[y:y+512, x:x+512] = child(c)
        reduced = reduce_fine(mos)
        np.save(stage / "box" / f"{k[0]}_{k[1]}.npy", reduced)
        return k if not reduced[..., 3].all() else None

    def edge(k):
        child(k)

    (stage / "box").mkdir()
    (stage / "det05").mkdir()
    with cf.ThreadPoolExecutor(workers) as pool:
        revisit = {parent(c) for c in suspects} & old
        revisit.update(filter(None, pool.map(has_white, sorted(old))))
        scope = new | revisit
        print(f"revisit={len(revisit)}, reducing={len(scope)}", flush=True)
        for _ in pool.map(edge, sorted(extra)):
            pass
        holes = set()
        for n, hole in enumerate(pool.map(build, sorted(scope)), 1):
            if hole:
                holes.add(hole)
            if n % 250 == 0:
                print(f"{n}/{len(scope)} holes={len(holes)} t={time.monotonic()-start:.0f}s",
                      flush=True)
    record(stage / "_holes.txt", holes)
    record(stage / "_revisited.txt", revisit)
    record(stage / "_masked.txt", keys(stage / "det05"))
    print(f"Complete in {time.monotonic()-start:.0f}s. Masked {len(keys(stage/'det05'))}")


def with_halo(k, width, fetch):
    data = np.empty((512 + 2*width, 512 + 2*width, 4), np.uint8)

    def cut(delta):
        a = width + delta * 512
        start, stop = max(0, a), min(a+512, len(data))
        return slice(start, stop), slice(start-a, stop-a)

    for x, y in neighbours(k):
        dx, sx = cut(x-k[0])
        dy, sy = cut(y-k[1])
        data[dy, dx] = fetch((x, y))[sy, sx]
    return data


def rim(domain, outside, holes, sk):
    edge = {k for k in domain if any(n not in domain for n in neighbours(k))}
    gap = {n for k in holes for n in neighbours(k) if n in domain}
    # Never derive from an incomplete parent. Include the adjacent WMS strip only for
    # its own transition to base ortho. These sites are explicitly awaiting 25/25.
    locked = {(232, 58), (258, 58), (286, 58)}
    adj = {n for k in edge for n in neighbours(k) if n in outside}
    return (edge | gap | adj) - sk - locked


def compose(live, master, stage, workers):
    from functools import lru_cache

    start = time.monotonic()
    dest = stage / "det25"
    create_stage(dest, live, master / "det25", master / "det25-prewms")
    new = manifest(stage / "_new.txt")
    old = manifest(master / "det25/_wms-derived.txt")
    holes = manifest(stage / "_holes.txt")
    sk = manifest(master / "det25/_sk-pilot-added.txt")
    domain = old | new
    sources = keys(live / "det25")
    computed = new | manifest(stage / "_revisited.txt")
    edge = rim(domain, sources-domain, holes, sk)
    if not (edge | computed) <= sources or (domain & sk) or not holes <= computed:
        raise ValueError("Inconsistent source coverage")
    if not (stage / "base.npy").exists():
        build_atlas(live, stage)
    base = np.load(stage / "base.npy", mmap_mode="r")
    empty = np.zeros((512, 512, 4), np.uint8)
    width = 128
    pad = width + 2
    centre = np.s_[pad:-pad, pad:-pad]

    @lru_cache(maxsize=96)
    def wms(k):
        if k not in sources:
            return empty
        source = master / "det25-prewms" if k in old else live / "det25"
        a = read(tile(source, k))
        a[black_rim(a), 3] = 0
        if k in old:
            a[white_fill(a, sk=False), 3] = 0
        return a

    @lru_cache(maxsize=96)
    def detail(k):
        if k in computed:
            a = np.load(stage / "box" / f"{k[0]}_{k[1]}.npy")
            a[black_rim(a), 3] = 0
            return a
        if k in old:
            return read(tile(live / "det25", k))
        return empty

    @lru_cache(maxsize=96)
    def merged(k):
        if k not in domain:
            return wms(k)
        if k not in edge:
            return detail(k)
        top = with_halo(k, pad, detail)
        # Missing det25 pages have no adjacent WMS. Fade directly to base there.
        for n in neighbours(k):
            if n not in sources:
                x, y = n[0]-k[0], n[1]-k[1]
                strips = {-1: slice(None, pad), 0: slice(pad, -pad), 1: slice(-pad, None)}
                top[strips[y], strips[x], 3] = 255
        return transition(top, with_halo(k, pad, wms), width=width)[centre].copy()

    def render(k):
        result = merged(k)
        if k in edge:
            local = with_halo(k, pad, merged)
            if not local[..., 3].all():
                axis = (np.arange(-pad, 512+pad) + .5)*.25
                guide = sample_base(base, k[0]*128 + axis, k[1]*128 + axis)
                result = match_base(local, guide, width=width)[centre]
            if k not in domain:
                # The WMS-only fringe must return continuously to the unmodified
                # WMS wherever its neighbouring pack has no active overlay.
                y, x = np.ogrid[:512, :512]
                dist = np.full((512, 512), width, np.float32)
                for n in neighbours(k):
                    if n in sources and n not in domain and n not in edge:
                        dx, dy = n[0]-k[0], n[1]-k[1]
                        a = (x if dx < 0 else 511-x) if dx else 0
                        b = (y if dy < 0 else 511-y) if dy else 0
                        np.minimum(dist, np.hypot(a, b), out=dist)
                t = (dist / width)[..., None]
                t = t*t*(3 - 2*t)
                result = np.rint(t * result + (1-t) * wms(k)).astype(np.uint8)
                if np.array_equal(result, wms(k)):
                    return
            elif k in old and k not in holes and np.array_equal(result, detail(k)):
                return
        write(tile(dest, k), result)

    scope = new | edge
    print(f"Composing {len(scope)}, rim={len(edge)}", flush=True)
    with cf.ThreadPoolExecutor(workers) as pool:
        for i, _ in enumerate(pool.map(render, sorted(scope)), 1):
            if i % 500 == 0:
                print(f"{i}/{len(scope)} t={time.monotonic()-start:.0f}s", flush=True)
    actual = keys(dest)
    if not new <= actual or not actual <= scope:
        raise ValueError("Incomplete output")
    record(dest / "_wms-derived-pending.txt", new)
    record(stage / "_overlay25.txt", actual)
    print(f"Composed {len(actual)} in {time.monotonic()-start:.0f}s")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--live", required=True, type=Path)
    parser.add_argument("--master", required=True, type=Path)
    parser.add_argument("--stage", required=True, type=Path)
    parser.add_argument("--workers", type=int, default=6)
    parser.add_argument("--compose", action="store_true", help="finish an existing prepared stage")
    a = parser.parse_args()
    action = compose if a.compose else prepare
    action(a.live, a.master, a.stage, a.workers)


if __name__ == "__main__":
    main()
