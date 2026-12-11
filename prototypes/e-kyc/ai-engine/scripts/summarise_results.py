"""Turns datasets/reports/<tag>_results.json into markdown tables (metrics only; no field values)."""
from __future__ import annotations

import json
import statistics
import sys
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
IDENT = {"aadhaarNumber", "panNumber", "passportNumber", "licenceNumber", "epicNumber"}
DATES = {"dateOfBirth", "dateOfIssue", "validTill", "dateOfExpiry"}


def pct(a: int, b: int) -> str:
    return "n/a" if b == 0 else f"{100 * a / b:.1f}%"


def agg(rows: list[dict]) -> dict:
    ok = [r for r in rows if not r.get("error")]
    f = [(k, v) for r in ok for k, v in r.get("fields", {}).items()]
    ident = [v for k, v in f if k in IDENT]
    dates = [v for k, v in f if k in DATES]
    sup = [r for r in ok if r["type"] == "UNSUPPORTED"]
    proceed = [r for r in ok if r["decision"] == "PROCEED"]
    tcer = [r["textCer"] for r in ok if r.get("textCer") is not None]
    ww = sum(r.get("wordMiss", 0) for r in ok), sum(r.get("wordTotal", 0) for r in ok)
    hcer = [r["hindiCer"] for r in ok if r.get("hindiCer") is not None]
    return {
        "n": len(rows), "errors": len(rows) - len(ok),
        "class": pct(sum(r["classOk"] for r in ok), len(ok)),
        "field_exact": pct(sum(v["status"] == "correct" for _, v in f), len(f)),
        "field_missing": pct(sum(v["status"] == "missing" for _, v in f), len(f)),
        "field_wrong": pct(sum(v["status"] == "wrong" for _, v in f), len(f)),
        "field_cer": f"{statistics.mean(v['cer'] for _, v in f):.3f}" if f else "n/a",
        "ident": pct(sum(v["status"] == "correct" for v in ident), len(ident)),
        "date": pct(sum(v["status"] == "correct" for v in dates), len(dates)),
        "proceed": pct(len(proceed), len(ok)),
        "abstain": pct(len(ok) - len(proceed), len(ok)),
        "fa_crit": f"{sum(r['falseAcceptCritical'] for r in ok)}/{len(proceed)}",
        "fa_any": f"{sum(r['falseAcceptAny'] for r in ok)}/{len(proceed)}",
        "unsup_fa": f"{sum(r['falseAcceptUnsupported'] for r in sup)}/{len(sup)}" if sup else "-",
        "text_cer": f"{statistics.mean(tcer):.3f}" if tcer else "n/a",
        "word_miss": pct(*ww),
        "hindi_cer": f"{statistics.mean(hcer):.3f} ({len(hcer)} docs)" if hcer else "-",
        "ms": f"{statistics.median(r['timings']['totalMs'] for r in ok):.0f}" if ok else "n/a",
    }


COLS = [("n", "docs"), ("class", "class. acc"), ("field_exact", "field exact"), ("field_missing", "field missing"),
        ("field_wrong", "field wrong"), ("field_cer", "field CER"), ("ident", "identifier exact"), ("date", "date exact"),
        ("proceed", "PROCEED"), ("abstain", "abstain"), ("fa_crit", "false-accept (critical)/PROCEED"), ("fa_any", "false-accept (any field)/PROCEED"),
        ("unsup_fa", "unsupported->PROCEED"), ("text_cer", "text CER"), ("word_miss", "word miss"), ("ms", "median ms")]


def table(title: str, groups: dict[str, list[dict]], cols=COLS) -> str:
    out = [f"### {title}", "", "| group | " + " | ".join(c[1] for c in cols) + " |", "|---|" + "---|" * len(cols)]
    for g in sorted(groups):
        a = agg(groups[g])
        out.append(f"| {g} | " + " | ".join(str(a[c[0]]) for c in cols) + " |")
    return "\n".join(out) + "\n"


def by(rows, key):
    d = defaultdict(list)
    for r in rows:
        d[key(r)].append(r)
    return d


def main() -> None:
    tag = sys.argv[1] if len(sys.argv) > 1 else "baseline"
    data = json.loads((ROOT / "datasets" / "reports" / f"{tag}_results.json").read_text(encoding="utf-8"))
    rows, meta = data["rows"], data["meta"]
    parts = [f"engine {meta['engine']}, catalogue {meta['catalogue']}, {meta['documents']} documents ({', '.join(meta['splits'])}); "
             f"machine load before run: {meta['machineLoadBeforeRun']}; peak working set {meta['peakWorkingSetMiB']} MiB\n"]
    parts.append(table("By document type", by(rows, lambda r: r["type"])))
    parts.append(table("By layout family (provenance in brackets)", by(rows, lambda r: f"{r['family']} [{r['provenance']}]")))
    parts.append(table("By quality class", by(rows, lambda r: r["quality"])))
    parts.append(table("By type and quality", by(rows, lambda r: f"{r['type']} / {r['quality']}")))
    parts.append(table("By language", by(rows, lambda r: r["language"])))
    parts.append(table("By split", by(rows, lambda r: r["split"])))
    # per field
    pf = defaultdict(lambda: defaultdict(lambda: [0, 0, 0]))
    for r in rows:
        for k, v in r.get("fields", {}).items():
            c = pf[r["family"]][k]
            c[0] += v["status"] == "correct"; c[1] += v["status"] == "missing"; c[2] += 1
    lines = ["### Per field, per layout family (exact / missing / n)", "", "| family | field | exact | missing | n |", "|---|---|---|---|---|"]
    for fam in sorted(pf):
        for k in sorted(pf[fam]):
            e, m, n = pf[fam][k]
            lines.append(f"| {fam} | {k} | {pct(e, n)} | {pct(m, n)} | {n} |")
    parts.append("\n".join(lines) + "\n")
    dec = defaultdict(lambda: defaultdict(int))
    for r in rows:
        dec[r["type"]][r.get("decision", "ERROR")] += 1
    lines = ["### Decisions by type", "", "| type | " + " | ".join(["PROCEED", "MANUAL_REVIEW", "RETRY", "REJECT", "ERROR"]) + " |", "|---|---|---|---|---|---|"]
    for t in sorted(dec):
        lines.append(f"| {t} | " + " | ".join(str(dec[t].get(k, 0)) for k in ["PROCEED", "MANUAL_REVIEW", "RETRY", "REJECT", "ERROR"]) + " |")
    parts.append("\n".join(lines) + "\n")
    hi = [r for r in rows if r.get("hindiCer") is not None]
    if hi:
        parts.append("### Hindi (Devanagari) text\n\n"
                     f"{len(hi)} documents carry Hindi text. Mean CER of Hindi strings against the OCR output: "
                     f"{statistics.mean(r['hindiCer'] for r in hi):.3f}; Devanagari characters emitted by the recogniser across all of them: "
                     f"{sum(r['devanagariCharsInOcr'] for r in hi)}.\n")
    pp = [r for r in rows if r["type"] == "PASSPORT"]
    if pp:
        parts.append(f"### Passport MRZ\n\nMRZ status correct (CHECK_DIGITS_VALID): {pct(sum(bool(r.get('mrzStatusOk')) for r in pp), len(pp))} of {len(pp)} passport documents.\n")
    rc = defaultdict(int)
    for r in rows:
        for c in r.get("reasons", []):
            rc[c] += 1
    if rc:
        body = "\n".join(f"| {k} | {v} |" for k, v in sorted(rc.items(), key=lambda x: -x[1]))
        parts.append("### Review / retry reason codes (documents carrying each code)\n\n| code | documents |\n|---|---|\n" + body + "\n")
        gl = by([r for r in rows if r["type"] != "UNSUPPORTED"], lambda r: r["family"])
        body = "\n".join(f"| {k} | {sum('IMAGE_GLARE' in r.get('reasons', []) for r in v)} / {len(v)} |" for k, v in sorted(gl.items()))
        parts.append("### Documents flagged IMAGE_GLARE, by family\n\n| family | flagged / documents |\n|---|---|\n" + body + "\n")
    spur = sum(1 for r in rows if r.get("spuriousAbsent"))
    parts.append(f"### Absent-field check\n\nDocuments where a field that is not printed (for example date of birth on an age-only card) was nevertheless extracted: {spur}.\n")
    print("\n".join(parts))


if __name__ == "__main__":
    main()
