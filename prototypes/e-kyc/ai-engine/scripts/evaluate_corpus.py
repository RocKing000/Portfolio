"""Evaluates the current OCR pipeline on the synthetic corpus and writes metrics (no OCR text, no field values).

    python -m scripts.evaluate_corpus --splits validation test --tag baseline [--limit N]

Results: datasets/reports/<tag>_results.json (one row per document) and <tag>_summary.json (aggregates). The OCR
recogniser output is held in memory only, to measure text-level CER/word-miss and Devanagari recall.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import statistics
import sys
import time
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from modules.catalogue import load_catalogue  # noqa: E402
from modules.ocr.engines import RapidOcrEngine  # noqa: E402
from modules.ocr.pipeline import PROCEED, SideInput, analyse  # noqa: E402
from scripts.benchmark_ocr import cpu_load, memory_mb  # noqa: E402

IDENT = {"aadhaarNumber", "panNumber", "passportNumber", "licenceNumber", "epicNumber"}
DATES = {"dateOfBirth", "dateOfIssue", "validTill", "dateOfExpiry"}
CRITICAL = IDENT | DATES


def norm(v) -> str:
    return "".join(ch for ch in str(v or "").upper() if ch.isalnum())


def lev(a: str, b: str) -> int:
    if a == b:
        return 0
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i]
        for j, cb in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (ca != cb)))
        prev = cur
    return prev[-1]


def best_window_cer(gt: str, text: str) -> float:
    """CER of the best-matching window of ``text`` against ``gt`` (0 = found exactly). Position-independent."""
    if not gt:
        return 0.0
    if not text:
        return 1.0
    n = len(gt)
    best = n
    for w in {max(1, n - 2), n, n + 2}:
        for s in range(0, max(1, len(text) - w + 1)):
            d = lev(gt, text[s:s + w])
            if d < best:
                best = d
                if best == 0:
                    return 0.0
    return min(1.0, best / n)


class RecordingEngine:
    """Delegates to the real engine; keeps the recognised text of the current document in memory only."""

    def __init__(self, inner):
        self.inner = inner
        self.buf: list[str] = []

    def __getattr__(self, k):
        return getattr(self.inner, k)

    def recognise(self, image, **kw):
        out = self.inner.recognise(image, **kw)
        self.buf.extend(l.text for l in out.lines)
        return out


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--splits", nargs="+", default=["validation", "test"])
    ap.add_argument("--tag", default="baseline")
    ap.add_argument("--limit", type=int, default=0)
    ap.add_argument("--data", default=str(ROOT / "datasets"))
    a = ap.parse_args()
    data = Path(a.data)
    cat = load_catalogue()
    print(f"machine load: {cpu_load()}")
    eng = RapidOcrEngine(threads=int(os.environ.get("EKYC_OCR_THREADS", "4")), pool_size=1,
                         det_limit_side=int(os.environ.get("EKYC_OCR_DET_LIMIT", "960")))
    eng.initialise()
    rec = RecordingEngine(eng)
    rows = []
    items = [m for s in a.splits for m in json.loads((data / s / "manifest.json").read_text(encoding="utf-8"))]
    if a.limit:
        items = items[:a.limit]
    t0 = time.time()
    for n, m in enumerate(items, 1):
        d = data / m["dir"]
        ann = json.loads((d / "annotation.json").read_text(encoding="utf-8"))
        inputs = [SideInput(s["side"], (d / s["file"]).read_bytes()) for s in ann["sides"]]
        rec.buf.clear()
        w = time.perf_counter()
        try:
            r = analyse(inputs, rec, cat, hint=None)
            err = None
        except Exception as e:  # noqa: BLE001 - recorded as a processing failure
            r, err = None, type(e).__name__
        wall = (time.perf_counter() - w) * 1000
        text_norm = norm("".join(rec.buf))
        text_dev = "".join(rec.buf)
        exp, absent = ann["expected"], ann["absent"]
        row = {"documentId": ann["documentId"], "type": ann["documentType"], "family": ann["layoutFamily"],
               "version": ann["layoutVersion"], "provenance": ann["layoutProvenance"], "quality": ann["qualityClass"],
               "language": ann["language"], "split": ann["split"], "sides": len(inputs), "error": err, "wallMs": round(wall)}
        if r is not None:
            got = {f.name: f.value for f in r.fields if f.value}
            conf = {f.name: f.band for f in r.fields}
            row["classified"] = r.document_type
            row["classOk"] = (r.document_type == ann["documentType"]) or (ann["documentType"] == "UNSUPPORTED" and r.document_type is None)
            row["decision"] = r.recommended_action
            row["fields"] = {}
            for k, v in exp.items():
                g = got.get(k)
                ok = g is not None and norm(g) == norm(v)
                cer = 1.0 if g is None else min(1.0, lev(norm(v), norm(g)) / max(1, len(norm(v))))
                row["fields"][k] = {"status": "correct" if ok else ("missing" if g is None else "wrong"), "cer": round(cer, 3),
                                    "band": conf.get(k)}
            row["spuriousAbsent"] = [k for k in absent if got.get(k)]
            wrong_crit = [k for k, f in row["fields"].items() if f["status"] == "wrong" and k in CRITICAL]
            wrong_any = [k for k, f in row["fields"].items() if f["status"] == "wrong"]
            row["falseAcceptCritical"] = r.recommended_action == PROCEED and bool(wrong_crit or row["spuriousAbsent"])
            row["falseAcceptAny"] = r.recommended_action == PROCEED and bool(wrong_any or row["spuriousAbsent"])
            row["falseAcceptUnsupported"] = ann["documentType"] == "UNSUPPORTED" and r.recommended_action == PROCEED
            row["timings"] = r.timings
            row["reasons"] = sorted(set(r.review_reasons) | set(r.retry_reasons) | set(r.reject_reasons))
            # text-level measures on the printed strings, wherever they appear in the OCR output
            cers, miss_w, tot_w = [], 0, 0
            toks = set(re.findall(r"[A-Za-z0-9]+", " ".join(rec.buf).upper()))
            for s in ann["sides"]:
                for f in s["fields"]:
                    p = f.get("printed") or ""
                    if len(norm(p)) < 3:
                        continue
                    cers.append(best_window_cer(norm(p), text_norm))
                    for tk in re.findall(r"[A-Za-z0-9]+", p.upper()):
                        tot_w += 1
                        miss_w += tk not in toks
            row["textCer"] = round(sum(cers) / len(cers), 4) if cers else None
            row["wordMiss"], row["wordTotal"] = miss_w, tot_w
            hi = [x["text"] for s in ann["sides"] for x in s["regions"] if x["kind"] == "hindi"]
            if hi:
                hcers = [best_window_cer(h.replace(" ", ""), text_dev.replace(" ", "")) for h in hi]
                row["hindiCer"] = round(sum(hcers) / len(hcers), 4)
                row["hindiRegions"] = len(hi)
                row["devanagariCharsInOcr"] = sum(1 for ch in text_dev if "\u0900" <= ch <= "\u097f")
            if ann["documentType"] == "PASSPORT":
                row["mrzStatusOk"] = row["fields"].get("mrzStatus", {}).get("status") == "correct"
        rows.append(row)
        if n % 10 == 0 or n == len(items):
            print(f"{n}/{len(items)} elapsed {time.time() - t0:.0f}s", flush=True)
    cur, peak = memory_mb()
    rep = data / "reports"
    rep.mkdir(exist_ok=True)
    meta = {"tag": a.tag, "engine": f"{eng.name} {eng.version}", "catalogue": cat.version, "documents": len(rows),
            "splits": a.splits, "machineLoadBeforeRun": cpu_load(), "peakWorkingSetMiB": round(peak),
            "cpus": os.cpu_count(), "note": "shared, loaded machine; timings pessimistic"}
    (rep / f"{a.tag}_results.json").write_text(json.dumps({"meta": meta, "rows": rows}, indent=1), encoding="utf-8")
    print(json.dumps(meta))


if __name__ == "__main__":
    main()
