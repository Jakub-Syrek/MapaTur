"""Install a verified §18 det25 stage while preserving the previous WebP variant.

Run --check first. It checks structure, not image quality. Run --write only after
offline white-fill/seam QA, while holding APP-LOCK with the app closed. Owner visual
acceptance follows the AppData bake and EXE sweep.
The stage manifest is produced by derive-det25-from-det05.py --stage-dir.
"""

import argparse
import os
import shutil
from pathlib import Path

from PIL import Image


def read_keys(path):
    if not path.is_file():
        raise ValueError(f"missing key list: {path}")
    return {tuple(map(int, line.split("/")))
            for line in path.read_text(encoding="utf-8").splitlines() if line.strip()}


def tile(root, key):
    i, j = key
    return root / str(i) / f"{j}.webp"


def preflight(stage, repo, live, backup, derived_list, sk_list, *, tile_pixels=512):
    keys = read_keys(stage / "_wms-derived-pending.txt")
    if not keys:
        raise ValueError("empty stage manifest")
    staged_files = {tuple(map(int, (path.parent.name, path.stem)))
                    for path in stage.glob("*/*.webp")}
    if staged_files != keys or any(stage.glob("*/*.webp.tmp")):
        raise ValueError("stage files differ from manifest or contain temporary output")
    derived = read_keys(derived_list)
    sk = read_keys(sk_list)
    if keys & sk:
        raise ValueError(f"stage contains {len(keys & sk)} SK tiles")

    for key in sorted(keys):
        staged_path = tile(stage, key)
        with Image.open(staged_path) as image:
            if image.size != (tile_pixels, tile_pixels):
                raise ValueError(f"wrong stage shape: {staged_path}")
            image.convert("RGB").load()
        new = staged_path.read_bytes()
        old_repo = tile(repo, key).read_bytes()
        old_live = tile(live, key).read_bytes()
        backup_path = tile(backup, key)
        if backup_path.exists():
            original = backup_path.read_bytes()
            if old_repo not in (original, new) or old_live not in (original, new):
                raise ValueError(f"variant mismatch: {key}")
        elif old_repo != old_live or old_repo == new:
            raise ValueError(f"original variant not preserved or repo/live differ: {key}")
        if key in derived and (old_repo != new or old_live != new):
            raise ValueError(f"listed derived tile differs from stage: {key}")
    return sorted(keys)


def atomic_copy(source, destination):
    destination.parent.mkdir(parents=True, exist_ok=True)
    temp = destination.with_name(destination.name + ".p1tmp")
    shutil.copy2(source, temp)
    os.replace(temp, destination)


def promote(stage, repo, live, backup, derived_list, sk_list, *, tile_pixels=512):
    keys = preflight(stage, repo, live, backup, derived_list, sk_list,
                     tile_pixels=tile_pixels)
    for key in keys:
        staged_path = tile(stage, key)
        repo_path = tile(repo, key)
        live_path = tile(live, key)
        backup_path = tile(backup, key)
        if not backup_path.exists():
            atomic_copy(repo_path, backup_path)
        if repo_path.read_bytes() != staged_path.read_bytes():
            atomic_copy(staged_path, repo_path)
        if live_path.read_bytes() != staged_path.read_bytes():
            atomic_copy(staged_path, live_path)
    listed = read_keys(derived_list) | set(keys)
    temp = derived_list.with_name(derived_list.name + ".p1tmp")
    temp.write_text("".join(f"{i}/{j}\n" for i, j in sorted(listed)), encoding="utf-8")
    os.replace(temp, derived_list)
    return len(keys)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--check", action="store_true")
    action.add_argument("--write", action="store_true")
    parser.add_argument("--stage-dir", type=Path, required=True)
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[2] / "dem/ortho-detail/tatry"
    repo = root / "det25"
    backup = root / "det25-prewms"
    live = (Path.home() / "AppData/Local/User Name/com.companyname.mapatur.app"
            / "Data/dem/ortho-detail/tatry/det25")
    derived_list = repo / "_wms-derived.txt"
    sk_list = repo / "_sk-pilot-added.txt"
    if args.check:
        keys = preflight(args.stage_dir, repo, live, backup, derived_list, sk_list)
        print(f"structural checks passed: {len(keys)} tiles; repo/AppData originals preserved; visual QA still required")
    else:
        count = promote(args.stage_dir, repo, live, backup, derived_list, sk_list)
        print(f"promoted: {count} tiles to repo and AppData; originals in {backup}")


if __name__ == "__main__":
    main()
