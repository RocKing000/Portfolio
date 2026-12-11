"""Stage-by-stage profile of the analysis pipeline on corpus documents (metrics only; no text or values are written).

    python -m scripts.profile_pipeline --split validation --per-family 2 --tag perf_baseline [--threads 4] [--det-limit 960]

Per document: image dimensions, time for decode / quality / boundary / warp / resize (measured individually), OCR passes and
det/cls/rec time per pass, extraction+validation time, total analyse() time. Cold-start (engine init) is measured separately.
"""
from __future__ import annotations

import argparse
import json
import os
import statistics
import sys
import time
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from modules.catalogue import load_catalogue  # noqa: E402
from modules.image_preprocessing import preprocess as pp  # noqa: E402
from modules.ocr.engines import RapidOcrEngine  # noqa: E402
from modules.ocr.pipeline import SideInput, analyse  # noqa: E402
from scripts.benchmark_ocr import cpu_load, memory_mb  # noqa: E402


class CountingEngine:
    def __init__(self, inner):
        self.inner, self.passes = inner, []

    def __getattr__(self, k):
        return getattr(self.inner, k)

    def recognise(self, image, **kw):
        out = self.inner.recognise(image, **kw)
        self.passes.append({"shape": list(image.shape[:2]), "ms": out.duration_ms, **out.detail_ms, "lines": len(out.lines)})
        return out


def t(fn, *a, **k):
    s = time.perf_counter()
    r = fn(*a, **k)
    return r, (time.perf_counter() - s) * 1000


def preprocess_stages(raw: bytes) -> dict:
    opts = pp.PreprocessOptions()
    bgr, decode_ms = t(pp.decode, raw, opts)
    q, quality_ms = t(pp.assess, bgr, opts)
    quad, quad_ms = t(pp.find_document_quad, bgr)
    warp_ms = 0.0
    img = bgr
    if quad is not None:
        img, warp_ms = t(pp.warp, bgr, quad)
    _, glare_ms = t(pp.glare_fraction, img)
    (img2, _), resize_ms = t(pp.resize_for_ocr, img, opts)
    return {"inShape": list(bgr.shape[:2]), "outShape": list(img2.shape[:2]), "decodeMs": decode_ms, "qualityMs": quality_ms,
            "boundaryMs": quad_ms, "warpMs": warp_ms, "glareMs": glare_ms, "resizeMs": resize_ms, "boundary": quad is not None}


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--split", default="validation")
    ap.add_argument("--per-family", type=int, default=2)
    ap.add_argument("--qualities", nargs="+", default=["clean", "moderate"])
    ap.add_argument("--tag", default="perf_baseline")
    ap.add_argument("--threads", type=int, default=int(os.environ.get("EKYC_OCR_THREADS", "4")))
    ap.add_argument("--det-limit", type=int, default=960)
    ap.add_argument("--repeat", type=int, default=1)
    ap.add_argument("--data", default=str(ROOT / "datasets"))
    a = ap.parse_args()
    data = Path(a.data)
    man = [m for m in json.loads((data / a.split / "manifest.json").read_text(encoding="utf-8")) if m["quality"] in a.qualities]
    per: dict[str, int] = {}
    docs = []
    for m in man:
        if per.get(m["family"] + m["quality"], 0) < a.per_family:
            per[m["family"] + m["quality"]] = per.get(m["family"] + m["quality"], 0) + 1
            docs.append(m)
    cat = load_catalogue()
    load = cpu_load()
    m0 = memory_mb()[0]
    t0 = time.perf_counter()
    inner = RapidOcrEngine(threads=a.threads, pool_size=1, det_limit_side=a.det_limit)
    inner.initialise()
    init_ms = (time.perf_counter() - t0) * 1000
    eng = CountingEngine(inner)
    rows = []
    first = True
    for m in docs:
        d = data / m["dir"]
        ann = json.loads((d / "annotation.json").read_text(encoding="utf-8"))
        raws = [(s["side"], (d / s["file"]).read_bytes()) for s in ann["sides"]]
        stages = [preprocess_stages(r) for _, r in raws]
        best = None
        for _ in range(a.repeat):
            eng.passes.clear()
            w = time.perf_counter()
            r = analyse([SideInput(s, b) for s, b in raws], eng, cat, hint=None)
            wall = (time.perf_counter() - w) * 1000
            if best is None or wall < best["wallMs"]:
                best = {"wallMs": wall, "timings": r.timings, "passes": list(eng.passes), "decision": r.recommended_action}
        row = {"documentId": ann["documentId"], "type": ann["documentType"], "family": ann["layoutFamily"], "quality": ann["qualityClass"],
               "sides": len(raws), "bytes": [len(b) for _, b in raws], "preprocess": stages, "firstRequest": first, **best}
        first = False
        rows.append(row)
    cur, peak = memory_mb()

    def med(xs):
        return round(statistics.median(xs), 1) if xs else None

    def p95(xs):
        return round(sorted(xs)[max(0, int(round(0.95 * len(xs))) - 1)], 1) if xs else None

    warm = [r for r in rows if not r["firstRequest"]]
    summary = {
        "tag": a.tag, "threads": a.threads, "detLimitSide": a.det_limit, "documents": len(rows), "machineLoad": load,
        "engineInitMs": round(init_ms), "memoryBeforeInitMiB": round(m0), "memoryAfterRunMiB": round(cur), "peakMiB": round(peak),
        "firstRequestMs": round(rows[0]["wallMs"]) if rows else None,
        "warmWallMs": {"median": med([r["wallMs"] for r in warm]), "p95": p95([r["wallMs"] for r in warm])},
        "ocrPassesPerDocument": {"mean": round(statistics.mean(len(r["passes"]) / r["sides"] for r in rows), 2),
                                 "max": max(len(r["passes"]) for r in rows), "sidesMean": round(statistics.mean(r["sides"] for r in rows), 2)},
        "stageMedianMsPerSide": {k: med([s[k] for r in warm for s in r["preprocess"]]) for k in
                                 ("decodeMs", "qualityMs", "boundaryMs", "warpMs", "glareMs", "resizeMs")},
        "ocrMedianMsPerPass": {k: med([p.get(k, 0) for r in warm for p in r["passes"]]) for k in ("ms", "det", "cls", "rec")},
        "ocrLinesMedian": med([p["lines"] for r in warm for p in r["passes"]]),
        "ocrInputLongSideMedian": med([max(p["shape"]) for r in warm for p in r["passes"]]),
        "extractionAndRestMsMedian": med([r["wallMs"] - sum(p["ms"] for p in r["passes"]) - r["timings"]["preprocessMs"] for r in warm]),
        "byFamily": {},
    }
    for fam in sorted({r["family"] for r in warm}):
        rs = [r for r in warm if r["family"] == fam]
        summary["byFamily"][fam] = {"n": len(rs), "sides": rs[0]["sides"], "medianWallMs": med([r["wallMs"] for r in rs]),
                                    "medianOcrPasses": med([len(r["passes"]) for r in rs])}
    rep = data / "reports"
    rep.mkdir(exist_ok=True)
    (rep / f"{a.tag}_profile.json").write_text(json.dumps({"summary": summary, "rows": rows}, indent=1), encoding="utf-8")
    print(json.dumps(summary, indent=1))


if __name__ == "__main__":
    main()
