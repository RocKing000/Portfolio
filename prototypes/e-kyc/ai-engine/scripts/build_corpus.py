"""Builds the synthetic OCR corpus under ai-engine/datasets/ (deterministic; fictitious data only).

    python -m scripts.build_corpus [--persons 10] [--out datasets]

Layouts: see scripts/corpus/render.py (provenance recorded per layout). Splits are decided per person seed within a
layout family, never per image, so the clean/moderate/severe copies of one specimen always share a split.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path

import cv2
from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from modules.catalogue import load_catalogue  # noqa: E402
from scripts.corpus import render  # noqa: E402
from scripts.corpus.augment import augment, place  # noqa: E402
from scripts.corpus.people import GIVEN_F, GIVEN_M, SURNAMES, make_person  # noqa: E402

QUALITIES = ("clean", "moderate", "severe")
SPLIT_OF_INDEX = {0: "train", 1: "train", 2: "train", 3: "train", 4: "train", 5: "validation", 6: "validation",
                  7: "test", 8: "test", 9: "test"}
DIRS = {"AADHAAR": "aadhaar", "PAN": "pan", "PASSPORT": "passport", "DRIVING_LICENSE": "driving_license",
        "VOTER_ID": "voter_id", "UNSUPPORTED": "unsupported"}


def prerender_hindi() -> None:
    """Pre-shape every Devanagari string with GDI+ (Windows). Strings are fixed sets, so this is a closed list."""
    names = {n for g in GIVEN_F + GIVEN_M for n in [g[1]]}
    surn = {s[1] for s in SURNAMES}
    full = {f"{g}  {s}".replace("  ", " ") for g in names for s in surn}
    labels = {"भारत सरकार", "नाम"}
    jobs = []
    for text in sorted(full | labels):
        for size in (24, 28, 30):
            i = render.hindi_id(text, size)
            if not (render.HINDI_DIR / f"{i}.png").exists():
                jobs.append({"id": i, "text": text, "size": size})
    if not jobs:
        return
    render.HINDI_DIR.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as td:
        jf = Path(td) / "jobs.json"
        jf.write_text(json.dumps(jobs, ensure_ascii=False), encoding="utf-8")
        subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                        str(ROOT / "scripts" / "corpus" / "hindi_render.ps1"), str(jf), str(render.HINDI_DIR)], check=True)


def sha256(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--persons", type=int, default=10)
    ap.add_argument("--out", default=str(ROOT / "datasets"))
    ap.add_argument("--first", type=int, default=0, help="first person index (default 0)")
    ap.add_argument("--split-all", default=None, help="assign every generated document to this split (e.g. final_test)")
    a = ap.parse_args()
    out = Path(a.out)
    cat = load_catalogue()
    prerender_hindi()
    manifest: list[dict] = []
    for fi, lay in enumerate(render.LAYOUTS):
        cat_fields = {f.name for f in cat.documents[lay.doc_type].fields} if lay.doc_type in cat.documents else set()
        for i in range(a.first, a.first + a.persons):
            seed = (fi + 1) * 1000 + i
            p = make_person(seed)
            split = a.split_all or SPLIT_OF_INDEX[i % 10]
            for qi, quality in enumerate(QUALITIES):
                doc_id = f"{lay.family.lower()}-{seed}-{quality}"
                ddir = out / "synthetic" / DIRS[lay.doc_type] / doc_id
                ddir.mkdir(parents=True, exist_ok=True)
                sides, expected, absent = [], {}, []
                for sname, fn in lay.sides:
                    c = fn(p)
                    c.finish()
                    base = place(c.img, (c.w + 280, c.h + 230), (140, 115))
                    off = [140, 115]
                    shift = lambda poly: [[x + off[0], y + off[1]] for x, y in poly]  # noqa: E731
                    allp = [shift(f["polygon"]) for f in c.fields] + [shift(r["polygon"]) for r in c.regions] + \
                           [shift(q["polygon"]) for q in c.qrs] + ([shift(c.mrz["polygon"])] if c.mrz else [])
                    img, tp, lineage = augment(base, allp, quality, seed * 10 + qi + (7 if sname == "BACK" else 0))
                    fpath = ddir / f"{sname.lower()}.jpg"
                    cv2.imwrite(str(fpath), img, [cv2.IMWRITE_JPEG_QUALITY, 92])
                    k = 0
                    flds = []
                    for f in c.fields:
                        flds.append({**f, "polygon": tp[k]}); k += 1
                    regs = []
                    for r in c.regions:
                        regs.append({**r, "polygon": tp[k]}); k += 1
                    qrs = []
                    for q in c.qrs:
                        qrs.append({**q, "polygon": tp[k]}); k += 1
                    mrz = {**c.mrz, "polygon": tp[k]} if c.mrz else None
                    for f in flds:
                        if f["name"] in cat_fields:
                            expected[f["name"]] = f["value"]
                    sides.append({"side": sname, "file": f"{sname.lower()}.jpg", "width": img.shape[1], "height": img.shape[0],
                                  "sha256": sha256(fpath), "fields": flds, "regions": regs, "qr": qrs, "mrz": mrz,
                                  "augmentation": lineage})
                if lay.doc_type in cat.documents:
                    if "dateOfBirth" in cat_fields and "dateOfBirth" not in expected:
                        absent.append("dateOfBirth")
                has_hi = any(r["kind"] == "hindi" for s in sides for r in s["regions"])
                ann = {
                    "documentId": doc_id, "specimenId": f"{lay.family.lower()}-{seed}", "derivedFrom": f"{lay.family.lower()}-{seed}-clean",
                    "sourceIds": list(lay.sources), "documentType": lay.doc_type, "layoutFamily": lay.family,
                    "layoutVersion": lay.version, "layoutProvenance": lay.provenance,
                    "language": "en+hi" if has_hi else "en", "qualityClass": quality, "split": split,
                    "specimen": True, "synthetic": True, "sides": sides, "expected": expected, "absent": absent,
                    "annotation": {"method": "renderer ground truth", "doubleAnnotated": False,
                                   "note": "values and boxes come from the generator, not human annotation"},
                }
                (ddir / "annotation.json").write_text(json.dumps(ann, ensure_ascii=False, indent=1, default=str), encoding="utf-8")
                manifest.append({"documentId": doc_id, "type": lay.doc_type, "family": lay.family, "version": lay.version,
                                 "provenance": lay.provenance, "quality": quality, "split": split, "language": ann["language"],
                                 "dir": str(ddir.relative_to(out)).replace("\\", "/")})
    if a.split_all:
        d = out / a.split_all
        d.mkdir(parents=True, exist_ok=True)
        (d / "manifest.json").write_text(json.dumps(manifest, indent=1), encoding="utf-8")
        (d / "NOTE.txt").write_text("Held-out final comparison set: persons never inspected or used for any tuning decision.\n", encoding="utf-8")
        print(f"documents: {len(manifest)} -> {a.split_all}")
        return
    for split in ("train", "validation", "test"):
        d = out / split
        d.mkdir(parents=True, exist_ok=True)
        rows = [m for m in manifest if m["split"] == split]
        (d / "manifest.json").write_text(json.dumps(rows, indent=1), encoding="utf-8")
    ann_dir = out / "annotations"; ann_dir.mkdir(exist_ok=True)
    (ann_dir / "FORMAT.md").write_text(ANNOTATION_FORMAT, encoding="utf-8")
    (out / "reports").mkdir(exist_ok=True)
    test_hash = hashlib.sha256(json.dumps(sorted((m["documentId"], sha256(out / m["dir"] / "front.jpg")) for m in manifest if m["split"] == "test")).encode()).hexdigest()
    (out / "test" / "LOCKED.txt").write_text(f"Locked test split. Do not tune on it.\nmanifest-content-sha256: {test_hash}\n", encoding="utf-8")
    print(f"documents: {len(manifest)}; test lock {test_hash[:16]}")


ANNOTATION_FORMAT = """# Annotation format

One `annotation.json` per document next to its images (`synthetic/<type>/<documentId>/`). Fields:

- `documentId`, `specimenId`, `derivedFrom` (the clean image this one was augmented from), `sourceIds` (see docs/ocr/OCR_SOURCE_REGISTER.md)
- `documentType` (catalogue key, or `UNSUPPORTED` for negative examples), `layoutFamily`, `layoutVersion`,
  `layoutProvenance` (`source-derived` | `project-synthetic`), `language` (`en` | `en+hi`), `qualityClass`, `split`
- `sides[]`: `side`, `file`, size, `sha256`, `fields[]` (name, value = normalised ground truth, printed text, polygon in
  image pixels after augmentation), `regions[]` (kind text/hindi/photo, text, polygon), `qr[]` (synthetic payload, polygon),
  `mrz` (lines, polygon), `augmentation` (ops with parameters, seed, adversarial flag)
- `expected`: catalogue field -> value; `absent`: catalogue fields that are legitimately not printed (for example date of
  birth on an age-only card)
- `annotation`: ground truth comes from the renderer; no human double annotation exists for synthetic data.

All data is fictitious; every image carries a SPECIMEN band and watermark.
"""

if __name__ == "__main__":
    main()
