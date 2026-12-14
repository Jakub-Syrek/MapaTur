"""Derywacja det25 z det05 (box 5x5) — usuniecie nalotow WMS StandardResolution z warstwy 25 cm.

KONTEKST (pomiar 2026-08-25, TILE-PRODUCTION §14): det25 PL pochodzi z WMS StandardResolution, ktory
nad dolina Rybiego Potoku (i nie tylko) sklada plaski, mleczno-niebieski rocznik: lum ~57-75 przy normie
95-119, B-R +19..+34 przy normie -8..+7, brak swiatla kierunkowego. Na pikselach OSWIETLONYCH w det05
det25 byl ciemniejszy o 16-34 lumy i bardziej niebieski o +27..+34 B-R — defekt warstwy, nie tresci.
Refetch martwy (sonda 08-25: WMS dalej serwuje ten sam rocznik). Zasada stala usera: warstwy zgrubne
DERYWUJEMY z detalu, nie pobieramy osobno (osobny pobor = inny nalot = skok tonu i szwy).

METODA: dla kazdego istniejacego kafla det25 strony PL (spoza `_sk-pilot-added.txt` — sk25 pochodzi
z tego samego ZBGIS co sk05, zmierzone delty ==0, churn bez zysku), ktory ma KOMPLET 25/25 dzieci
det05, kladziemy box-downsample 5x5 mozaiki det05 2560^2 -> 512^2 (kraty zarejestrowane dokladnie:
dlon25 = 5*dlon05, wspolna kotwica — jak wstawki §12). Zadnej chirurgii tonalnej (KONTRAKT-ORTO:
piksel swiety) — tresc 1:1 z odebranej warstwy 5 cm. NoData det05 (czysta czern 0,0,0) nie rozcienczaja
sredniej: waga to pokrycie alfa. Blok bez danych pozostaje przezroczysty.

WEJSCIE det05 = katalog AppData (aktywny zbior po bake; odczyt read-only). Odbior wizualny
nowego obszaru regionu C pozostaje otwarty (§16), a czesc det05 ma biale braki (§18).
Nie dolaczaj dzieci dostepnych tylko w repo: nie przeszly pelnego pipeline'u §11-13.
WYJSCIE = osobny stage. Podmiana master i AppData dopiero po QA (`promote-det25-stage.py`).

Backup i lista master powstaja dopiero przy promocji stage. Zapis WebP q90 m5 (jak fetcher).

Uzycie:
  python testdata/maps/derive-det25-from-det05.py --dry                  # tylko nowe komplety, zero zapisu
  python testdata/maps/derive-det25-from-det05.py --stage-dir PATH       # nowe kafle obok przyjetej warstwy
"""
import argparse
import concurrent.futures as cf
import math
import os
import time
from pathlib import Path

import numpy as np
from PIL import Image
from ortho_coverage import reduce_fine, white_fill
from ortho_repair import at_coverage_edge, manifest

REPO = r"C:\Repos\MapaTur"
DET25 = os.path.join(REPO, "dem", "ortho-detail", "tatry", "det25")
DET05 = (r"C:\Users\jaqbs\AppData\Local\User Name\com.companyname.mapatur.app"
         r"\Data\dem\ortho-detail\tatry\det05")
SK_LIST = os.path.join(DET25, "_sk-pilot-added.txt")
OUT_LIST = os.path.join(DET25, "_wms-derived.txt")

GRID_LON0, GRID_LAT0, GRID_REF_LAT = 19.50, 49.40, 49.25
TILE_G25 = 512 * 0.25
DLAT = TILE_G25 / 111320.0
DLON = TILE_G25 / (111320.0 * math.cos(math.radians(GRID_REF_LAT)))


def scan_level(root):
    out = set()
    for d in os.scandir(root):
        if d.is_dir() and d.name.isdigit():
            i = int(d.name)
            for f in os.scandir(d.path):
                if f.name.endswith(".webp"):
                    out.add((i, int(f.name[:-5])))
    return out


def select_scope(parents, children, sk, already_derived):
    scope = []
    partial = 0
    for i, j in sorted(parents - sk - already_derived):
        n = sum((5 * i + di, 5 * j + dj) in children
                for di in range(5) for dj in range(5))
        if n == 25:
            scope.append((i, j))
        elif n > 0:
            partial += 1
    return scope, partial


def derive_one(key, *, det05_dir=DET05, output_dir, tile_pixels=512, coverage=None):
    i, j = key
    try:
        mos = np.empty((5 * tile_pixels, 5 * tile_pixels, 4), np.uint8)
        for di in range(5):
            for dj in range(5):
                p = os.path.join(det05_dir, str(5 * i + di), f"{5 * j + dj}.webp")
                with Image.open(p) as image:
                    a = np.array(image.convert("RGBA"))
                if a.shape != (tile_pixels, tile_pixels, 4):
                    return (i, j, f"BAD-SHAPE det05 {5 * i + di}/{5 * j + dj} {a.shape}")
                if coverage is not None:
                    child = (5*i + di, 5*j + dj)
                    mask = white_fill(a, sk=child in coverage[1],
                                      at_edge=at_coverage_edge(child, *coverage))
                    a[mask, 3] = 0
                mos[dj * tile_pixels:(dj + 1) * tile_pixels,
                    di * tile_pixels:(di + 1) * tile_pixels] = a
        arr = reduce_fine(mos)

        dst = os.path.join(output_dir, str(i), f"{j}.webp")
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        temp = dst + ".tmp"
        Image.fromarray(arr).save(temp, "WEBP", quality=90, method=5)
        os.replace(temp, dst)
        return (i, j, None)
    except Exception as exc:
        return (i, j, str(exc))


def main():
    ap = argparse.ArgumentParser()
    action = ap.add_mutually_exclusive_group(required=True)
    action.add_argument("--dry", action="store_true")
    action.add_argument("--stage-dir", help="zapisz nowe kafle obok przyjetej warstwy")
    ap.add_argument("--bbox", help="lonW,latS,lonE,latN — ogranicza zakres (domyslnie caly PL)")
    ap.add_argument("--workers", type=int, default=10)
    args = ap.parse_args()
    t0 = time.time()
    d25 = scan_level(DET25)
    d05 = scan_level(DET05)
    sk = set()
    with open(SK_LIST, encoding="utf-8") as f:
        for ln in f:
            a, b = ln.strip().split("/")
            sk.add((int(a), int(b)))
    print(f"det25 {len(d25)} kafli, det05(AppData) {len(d05)}, lista SK {len(sk)}")

    prev = set()
    if os.path.exists(OUT_LIST):
        with open(OUT_LIST, encoding="utf-8") as f:
            prev = {tuple(map(int, ln.strip().split("/"))) for ln in f if ln.strip()}
    scope, part = select_scope(d25, d05, sk, prev)
    if args.bbox:
        w, s, e, n_ = map(float, args.bbox.split(","))
        i0, i1 = int((w - GRID_LON0) / DLON), int((e - GRID_LON0) / DLON)
        j0, j1 = int((GRID_LAT0 - n_) / DLAT), int((GRID_LAT0 - s) / DLAT)
        scope = [(i, j) for (i, j) in scope if i0 <= i <= i1 and j0 <= j <= j1]
    print(f"zakres: {len(scope)} nowych kafli PL z kompletem 25/25 (czesciowych pominietych: {part})")
    if args.dry or not scope:
        return

    done, errs = 0, []
    output_dir = os.path.realpath(args.stage_dir)
    if output_dir in {os.path.realpath(DET25), os.path.realpath(DET05),
                      os.path.realpath(os.path.join(REPO, "dem", "ortho-detail", "tatry", "det25-prewms"))}:
        ap.error("--stage-dir musi byc odrebnym katalogiem")
    meta = Path(DET25).parent / "det05"
    coverage = (d05, manifest(meta / "_sk-pilot-added.txt"),
                manifest(meta / "_partial.txt") | manifest(meta / "_white-alpha.txt"))
    with cf.ThreadPoolExecutor(max_workers=args.workers) as ex:
        for (i, j, err) in ex.map(lambda key: derive_one(key, output_dir=output_dir,
                                                        coverage=coverage), scope):
            if err:
                errs.append((i, j, err))
            done += 1
            if done % 1000 == 0:
                print(f"  {done}/{len(scope)}  {time.time() - t0:.0f}s", flush=True)
    successful = set(scope) - {(i, j) for i, j, _ in errs}
    out_list = os.path.join(output_dir, "_wms-derived-pending.txt")
    os.makedirs(os.path.dirname(out_list), exist_ok=True)
    with open(out_list, "w", encoding="utf-8") as f:
        for i, j in sorted(successful):
            f.write(f"{i}/{j}\n")
    print(f"DONE {len(successful)}/{done} kafli w {time.time() - t0:.0f}s; bledy: {len(errs)}; lista: {out_list}")
    for e in errs[:20]:
        print("  ", e)
    if errs:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
