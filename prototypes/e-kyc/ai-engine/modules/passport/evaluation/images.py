"""Tier B evaluation: run the EXISTING OCR pipeline in-process on project-generated mock pages and score the passport components on its output.

Nothing here touches the live route: it calls `modules.ocr.pipeline.analyse` directly with a local engine instance.  Reports contain
booleans, counts, status codes and timings only: never OCR text, MRZ text or field values.
"""
from __future__ import annotations

import io
import json
import time
from datetime import date
from typing import Any, Optional

from PIL import Image

from modules.catalogue import load_catalogue
from modules.image_preprocessing.preprocess import ImageRejected
from modules.ocr import engines
from modules.ocr.engines import OcrOutput, RapidOcrEngine, check_rapidocr_models
from modules.ocr.pipeline import SideInput, analyse

from .. import catalogue as pcat, comparison, decision, mrz
from ..datasets import build as dbuild, td3_cases
from . import metrics

HINT = "PASSPORT"
FIELDS = ("passportNumber", "surname", "givenNames", "nationality", "sex", "dateOfBirth", "placeOfBirth", "dateOfIssue", "placeOfIssue", "dateOfExpiry")
CRITICAL = ("passportNumber", "dateOfBirth", "dateOfExpiry")
DATE_FIELDS = ("dateOfBirth", "dateOfIssue", "dateOfExpiry")
STUB = "HARNESS_LAYOUT_STUB"


class EvaluationInputError(RuntimeError):
    pass


class _Capturing:
    """Wraps an engine so the raw OCR lines of the single analyse() call can be read afterwards (no second OCR pass)."""
    def __init__(self, inner):
        self.inner, self.last = inner, None

    def __getattr__(self, item):          # name, version, model, is_mock, ready ... come from the wrapped engine
        return getattr(self.inner, item)

    def recognise(self, image, **kw) -> OcrOutput:
        self.last = self.inner.recognise(image, **kw)
        return self.last


def _iso(d: str) -> str:
    dd, mm, yy = d.split("/")
    return f"{yy}-{mm}-{dd}"


def _ddmmyyyy(iso: str) -> str:
    y, m, d = iso.split("-")
    return f"{d}/{m}/{y}"


def truth_fields(viz: dict) -> dict[str, str]:
    out = {k: str(v).upper() for k, v in viz.items()}
    for f in DATE_FIELDS:
        out[f] = _iso(viz[f])
    return out


def load_inputs() -> tuple[list[dict], dict]:
    """Validate everything the run depends on; refuse to run on missing or inconsistent inputs."""
    from ..datasets import registry, validate
    if not dbuild.MANIFEST.exists() or not dbuild.ANNOTATIONS.exists():
        raise EvaluationInputError("manifest or image annotations missing: run `python -m modules.passport.datasets.build`")
    manifest = json.loads(dbuild.MANIFEST.read_text(encoding="utf8"))
    problems = validate.validate_corpus(manifest["samples"]) + registry.validate(registry.load())
    if problems:
        raise EvaluationInputError("manifest/registry validation failed: " + "; ".join(problems[:5]))
    ann = json.loads(dbuild.ANNOTATIONS.read_text(encoding="utf8"))["annotations"]
    rows = [r for r in manifest["samples"] if r["evidenceTier"] == "MOCK_DOCUMENT_ROBUSTNESS"]
    for r in rows:
        path = dbuild.IMAGE_DIR / (r["sampleId"] + (".bin" if r["captureType"] == "MALFORMED_BYTES" else ".jpg"))
        if not path.is_file():
            raise EvaluationInputError(f"image missing for {r['sampleId']}")
        if dbuild.sha(path.read_bytes()) != r["sha256"]:
            raise EvaluationInputError(f"image checksum mismatch for {r['sampleId']}")
        if r["sampleId"] not in ann:
            raise EvaluationInputError(f"annotation missing for {r['sampleId']}")
    return rows, ann


def _bucket(side: int) -> str:
    return "<500px" if side < 500 else ("500-999px" if side < 1000 else ">=1000px")


def _dims(raw: bytes) -> Optional[tuple[int, int]]:
    try:
        return Image.open(io.BytesIO(raw)).size
    except Exception:  # noqa: BLE001
        return None


def evaluate_sample(row: dict, ann: dict, engine, cat, today: date) -> dict:
    path = dbuild.IMAGE_DIR / (row["sampleId"] + (".bin" if row["captureType"] == "MALFORMED_BYTES" else ".jpg"))
    raw = path.read_bytes()
    res: dict[str, Any] = {"sampleId": row["sampleId"], "split": row["split"], "template": row["templateId"], "personSeed": row["personSeed"],
                           "degradations": row["degradations"], "variant": row["captureType"].replace("GENERATED_PAGE_", "").lower(), "malformed": bool(ann.get("malformed"))}
    dims = _dims(raw)
    res["resolutionBucket"] = _bucket(max(dims)) if dims else "undecodable"
    cap = _Capturing(engine)
    t0 = time.perf_counter()
    try:
        out = analyse([SideInput("FRONT", raw)], cap, cat, hint=HINT, today=today)
    except ImageRejected as exc:
        res.update(status="REJECTED", rejectionCode=getattr(exc, "code", "IMAGE_REJECTED"), elapsedMs=round((time.perf_counter() - t0) * 1000))
        return res
    except Exception as exc:  # noqa: BLE001  (a crash is a processing failure, recorded by class name only)
        res.update(status="PROCESSING_FAILURE", errorClass=type(exc).__name__, elapsedMs=round((time.perf_counter() - t0) * 1000))
        return res
    res["elapsedMs"] = round((time.perf_counter() - t0) * 1000)
    if ann.get("malformed"):
        res["status"] = "ACCEPTED_BUT_EXPECTED_REJECTION"
        return res
    res["status"] = "PROCESSED"
    lines = cap.last.lines if cap.last else []
    texts = [l.text for l in lines]
    res["ocrLineCount"] = len(lines)
    res["ocrSuccess"] = len(lines) > 0
    res["captureIssues"] = list(out.sides[0].quality.issues)
    res["retryReasons"] = list(out.retry_reasons)
    truth = truth_fields(ann["viz"])
    got = {f.name: f for f in out.fields if f.value}
    fields: dict[str, Any] = {}
    for name in FIELDS:
        g = got.get(name)
        fields[name] = {"extracted": g is not None, "exact": (g is not None and str(g.value).upper() == truth[name]),
                        "cerEdits": metrics.levenshtein(truth[name], str(g.value).upper()) if g else None, "refChars": len(truth[name]),
                        "ocrConfidence": round(g.ocr_confidence, 4) if g else None, "validation": g.validation_status if g else None}
    res["fields"] = fields

    # MRZ: lines picked WITHOUT altering characters, parsed strictly, then with explicit repairs
    cand = mrz.candidate_lines(texts)
    res["mrzCandidateFound"] = cand is not None
    mrz_truth = ann["mrz"]
    if cand:
        res["mrzLineExact"] = [cand[0] == mrz_truth["line1"], cand[1] == mrz_truth["line2"]]
        res["mrzLineCerEdits"] = [metrics.levenshtein(mrz_truth["line1"], cand[0]), metrics.levenshtein(mrz_truth["line2"], cand[1])]
        scores = [l.score for l in lines if l.text.replace(" ", "").upper() in cand]
        res["mrzLineOcrScores"] = [round(s, 4) for s in scores]
        strict = mrz.parse_td3(cand[0], cand[1], today)
        rep = mrz.parse_with_repairs(cand[0], cand[1], today)
    else:
        strict = rep = mrz.parse_td3("", "", today)
    truth_parse = mrz.parse_td3(mrz_truth["line1"], mrz_truth["line2"], today)

    def summary(p: mrz.MrzResult) -> dict:
        crit_ok = (p.parsed and p.document_number == truth_parse.document_number and (p.birth.iso == truth_parse.birth.iso) and (p.expiry.iso == truth_parse.expiry.iso))
        return {"status": p.status, "allChecksValid": p.all_checks_valid, "checks": dict(p.checks), "repairCount": len(p.repairs),
                "criticalFieldsEqualTruth": bool(crit_ok), "acceptedButWrong": bool(p.all_checks_valid and not crit_ok)}
    res["mrzStrict"], res["mrzRepaired"] = summary(strict), summary(rep)
    if cand:   # check-digit grading vs truth: a digit should grade VALID exactly when its data+digit characters equal the truth's
        t2, c2 = mrz_truth["line2"], cand[1]
        spans = {"documentNumber": (0, 10), "birthDate": (13, 20), "expiryDate": (21, 28), "optionalData": (28, 43), "composite": (0, 44)}
        res["checkDigitGradeCorrect"] = {k: ((strict.checks.get(k) == "VALID") == (t2[a:b] == c2[a:b]) if k != "composite" else
                                              (strict.checks.get(k) == "VALID") == (t2[0:10] + t2[13:20] + t2[21:43] + t2[43] == c2[0:10] + c2[13:20] + c2[21:43] + c2[43]))
                                         for k, (a, b) in spans.items()}

    # VIZ/MRZ comparison on the extracted fields (ISO dates converted back to dd/mm/yyyy: a format change, not a repair)
    viz = {k: (_ddmmyyyy(g.value) if k in DATE_FIELDS and g else (g.value if g else None)) for k, g in got.items()}
    cmp = comparison.compare({k: viz.get(k) for k in ("passportNumber", "surname", "givenNames", "dateOfBirth", "dateOfExpiry", "sex", "nationality")}, strict)
    want_disagree = {"passportNumber"} if ann.get("tamper") == "number" else set()
    res["comparison"] = {f: {"status": c.status, "expectedDisagree": f in want_disagree,
                             "correct": (c.status == comparison.DISAGREE) if f in want_disagree else c.agrees} for f, c in cmp.items()}

    # decision policy with a stub layout (real layout is unresolved, so the real call is always MANUAL_REVIEW) and the real layout
    ex = {k: viz.get(k) for k in decision.REQUIRED_FIELDS}
    cap_issues = list(out.sides[0].quality.issues)
    d_stub = decision.decide(layout_profile=STUB, extracted=ex, mrz=strict, comparisons=cmp, capture_issues=cap_issues, today=today)
    d_real = decision.decide(layout_profile=pcat.resolve_layout(), extracted=ex, mrz=strict, comparisons=cmp, capture_issues=cap_issues, today=today)
    res["decisionStub"], res["decisionReal"] = d_stub.outcome, d_real.outcome
    return res


def run(limit: Optional[int] = None, threads: int = 4) -> dict:
    rows, ann = load_inputs()
    if limit:
        rows = rows[:limit]
    missing = [k for k, ok in check_rapidocr_models().items() if not ok]
    if missing:
        raise EvaluationInputError("OCR model files missing; image tier cannot run")
    engine = RapidOcrEngine(threads=threads, pool_size=1)
    engine.initialise()
    if not engine.ready:
        raise EvaluationInputError("OCR engine did not become ready")
    cat = load_catalogue()
    today = date.fromisoformat(td3_cases.TODAY)
    results = [evaluate_sample(r, ann[r["sampleId"]], engine, cat, today) for r in rows]
    return {"engine": {"name": engine.name, "model": engine.model, "threads": threads}, "results": results}
