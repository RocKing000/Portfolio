"""Driving licence expiry (approved rule R1), on constructed OCR lines and through the API (mock engine).

R1: an expired driving licence is never accepted. ``validTill`` is required; the date is compared date-only with
"today" in EKYC_DOCUMENT_TIMEZONE (valid through the expiry date). Only an *established* past date is EXPIRED
(action REJECT); an OCR problem is never reported as expiry, and an unresolved expiry never proceeds.
"""
from __future__ import annotations

import base64
from datetime import date, datetime, timezone

import pytest
from fastapi.testclient import TestClient

from main import app
from modules.catalogue import CatalogueError, load_catalogue, parse_catalogue
from modules.document_validation import expiry as ex
from modules.ocr.engines import MockOcrEngine, OcrLine
from modules.ocr.pipeline import MANUAL_REVIEW, PROCEED, REJECT, RETRY, SideInput, analyse
from modules.ocr.service import OcrService, get_ocr_service, set_ocr_service
from modules.ocr.synthetic import TEST_DL, document_lines
from tests.fixtures.synthetic_cards import card_bytes
from tests.logscan import emitted_text
from tests.test_extraction import CAT, IMG, field, run

TODAY = date(2026, 12, 5)


def dl_lines(valid_till_text: str | None) -> list[str]:
    """The synthetic licence front with its validity line replaced (or removed when None)."""
    out = []
    for t in document_lines("DRIVING_LICENSE"):
        if t.startswith("Valid Till"):
            if valid_till_text is None:
                continue
            t = f"Valid Till: {valid_till_text}"
        out.append(t)
    return out


def analyse_dl(valid_till_text: str | None, *, score: float = 0.97, today: date = TODAY, hint="DRIVING_LICENSE"):
    return run(dl_lines(valid_till_text), hint=hint, score=score, today=today)


# catalogue
def test_catalogue_requires_dl_valid_till_with_expiry_rule():
    spec = CAT.documents["DRIVING_LICENSE"]
    vt = next(f for f in spec.fields if f.name == "validTill")
    assert vt.required and vt.type == "date" and vt.validator == "licence_validity"
    assert spec.expiry is not None
    assert (spec.expiry.field, spec.expiry.rule, spec.expiry.on_expired) == ("validTill", "VALID_THROUGH_EXPIRY_DATE", "REJECT")
    assert CAT.version == "IND-DOCS-2026.12-v4"


def test_other_document_types_have_no_expiry_rule_and_unchanged_fields():
    for doc in ("AADHAAR", "PAN", "PASSPORT", "VOTER_ID"):
        assert CAT.documents[doc].expiry is None, doc
    passport = {f.name: f for f in CAT.documents["PASSPORT"].fields}
    assert passport["dateOfExpiry"].validator == "expiry_date"  # passport keeps its review-only expiry check


def test_catalogue_rejects_an_expiry_rule_on_an_optional_or_unknown_field():
    import copy
    import yaml
    from modules.catalogue import CATALOGUE_PATH

    raw = yaml.safe_load(CATALOGUE_PATH.read_text(encoding="utf-8"))
    dl = raw["documents"]["DRIVING_LICENSE"]
    bad = copy.deepcopy(raw)
    bad["documents"]["DRIVING_LICENSE"]["expiry"]["field"] = "dateOfIssue"  # optional
    with pytest.raises(CatalogueError):
        parse_catalogue(bad)
    bad = copy.deepcopy(raw)
    bad["documents"]["DRIVING_LICENSE"]["expiry"]["rule"] = "GRACE_PERIOD_30_DAYS"
    with pytest.raises(CatalogueError):
        parse_catalogue(bad)
    assert dl["expiry"]["onExpired"] == "REJECT"


# date reading
@pytest.mark.parametrize("text,iso,status,code", [
    ("14/03/2039 (NT)", "2039-03-14", "VALID", None),
    ("14-03-2039", "2039-03-14", "VALID", None),
    ("14.03.2039", "2039-03-14", "VALID", None),
    ("I4/O3/2039", "2039-03-14", "UNCERTAIN", ex.EXPIRY_DATE_AMBIGUOUS),          # repaired characters
    ("14/03/39", None, "UNCERTAIN", ex.EXPIRY_DATE_AMBIGUOUS),                     # two-digit year: never guessed
    ("14/03/2039 (NT) 13/03/2029 (TR)", "2029-03-13", "UNCERTAIN", ex.EXPIRY_DATE_AMBIGUOUS),  # two dates
    ("31/02/2030", None, "UNCERTAIN", ex.EXPIRY_DATE_INVALID),                     # impossible calendar date
    ("14/13/2039", None, "UNCERTAIN", ex.EXPIRY_DATE_INVALID),
    ("00/00/0000", None, "UNCERTAIN", ex.EXPIRY_DATE_INVALID),
    ("12/12/1849", None, "UNCERTAIN", ex.EXPIRY_DATE_INVALID),                     # implausible year
    ("(NT)", None, "MISSING", ex.EXPIRY_NOT_READ),
    ("#### ~~", None, "MISSING", ex.EXPIRY_NOT_READ),
])
def test_read_validity_date(text, iso, status, code):
    r = ex.read_validity_date(text)
    assert (r.iso, r.status, r.code) == (iso, status, code)


# time zone and boundary
def test_today_is_the_calendar_date_in_the_configured_time_zone(monkeypatch):
    # 2026-12-04 20:00 UTC is already 2026-12-05 01:30 in India.
    monkeypatch.setattr(ex, "now", lambda: datetime(2026, 12, 4, 20, 0, tzinfo=timezone.utc))
    assert ex.today_in("Asia/Kolkata") == date(2026, 12, 5)
    assert ex.today_in("UTC") == date(2026, 12, 4)
    with pytest.raises(ValueError):
        ex.today_in("Mars/Olympus_Mons")


def test_licence_expiring_today_in_india_is_still_valid_when_utc_is_a_day_behind(monkeypatch):
    monkeypatch.setattr(ex, "now", lambda: datetime(2026, 12, 4, 20, 0, tzinfo=timezone.utc))
    india = analyse_dl("05/12/2026", today=ex.today_in("Asia/Kolkata"))
    assert india.expiry["status"] == "VALID" and india.expiry["code"] == "EXPIRES_TODAY"
    # ...and a licence that expired on the 4th is expired in India even though it is still the 4th in UTC.
    expired = analyse_dl("04/12/2026", today=ex.today_in("Asia/Kolkata"))
    assert expired.expiry["status"] == "EXPIRED" and expired.recommended_action == REJECT


# decision rules (spec tests 1-7)
def test_1_valid_expiry_proceeds():
    r = analyse_dl("14/03/2039")
    assert r.recommended_action == PROCEED and not r.reject_reasons
    assert r.expiry == {"field": "validTill", "rule": "VALID_THROUGH_EXPIRY_DATE", "status": "VALID",
                        "code": "EXPIRY_VALID", "evaluatedOn": "2026-12-05", "timeZone": "Asia/Kolkata"}
    assert field(r, "validTill").value == "2039-03-14"


def test_2_expired_yesterday_is_rejected_as_expired():
    r = analyse_dl("04/12/2026")
    assert r.recommended_action == REJECT
    assert r.reject_reasons == ["DOCUMENT_EXPIRED"] and "DOCUMENT_EXPIRED" in r.warnings
    assert r.expiry["status"] == "EXPIRED" and r.expiry["code"] == "DOCUMENT_EXPIRED"
    assert "DOCUMENT_EXPIRED" not in r.retry_reasons  # expiry is not an OCR failure


def test_3_expiring_today_is_valid_through_the_day():
    r = analyse_dl("05/12/2026")
    assert r.recommended_action == PROCEED
    assert r.expiry["status"] == "VALID" and r.expiry["code"] == "EXPIRES_TODAY"


def test_4_missing_validity_requests_recapture_not_expiry():
    r = analyse_dl(None)
    assert r.recommended_action == RETRY
    assert "VALIDTILL_NOT_READ" in r.retry_reasons and "EXPIRY_NOT_READ" in r.retry_reasons
    assert r.expiry["status"] == "UNRESOLVED" and r.expiry["code"] == "EXPIRY_NOT_READ"
    assert not r.reject_reasons and "DOCUMENT_EXPIRED" not in r.warnings


def test_5_unreadable_validity_requests_recapture_not_expiry():
    r = analyse_dl("#### ~~ (NT)")  # label read, value unreadable
    assert r.recommended_action == RETRY and r.expiry["code"] == "EXPIRY_NOT_READ"
    assert field(r, "validTill").value is None and field(r, "validTill").validation_status == "MISSING"
    # A past date read with LOW confidence is an OCR problem too: recapture, never EXPIRED.
    low = analyse_dl("04/12/2020", score=0.5)
    assert low.recommended_action == RETRY and low.expiry["status"] == "UNRESOLVED"
    assert low.expiry["code"] == "EXPIRY_LOW_CONFIDENCE" and not low.reject_reasons


@pytest.mark.parametrize("text", ["31/02/2030", "14/13/2039", "00/00/0000"])
def test_6_invalid_date_requires_manual_review(text):
    r = analyse_dl(text)
    assert r.recommended_action == MANUAL_REVIEW
    assert "EXPIRY_DATE_INVALID" in r.review_reasons and "VALIDTILL_UNCERTAIN" in r.review_reasons
    assert r.expiry["status"] == "UNRESOLVED" and not r.reject_reasons


@pytest.mark.parametrize("text", ["14/03/39", "I4/O3/2039", "14/03/2039 (NT) 13/03/2029 (TR)",
                                  "04/12/24", "O4/I2/2026"])  # includes ambiguous *past* readings
def test_7_ambiguous_date_requires_manual_review_never_rejects_or_proceeds(text):
    r = analyse_dl(text)
    assert r.recommended_action == MANUAL_REVIEW
    assert "EXPIRY_DATE_AMBIGUOUS" in r.review_reasons
    assert r.expiry["status"] == "UNRESOLVED" and not r.reject_reasons and "DOCUMENT_EXPIRED" not in r.warnings


def test_medium_confidence_past_date_goes_to_review_not_expired():
    r = analyse_dl("04/12/2020", score=0.75)
    assert r.recommended_action == MANUAL_REVIEW and "EXPIRY_UNCERTAIN" in r.review_reasons
    assert r.expiry["status"] == "UNRESOLVED" and "EXPIRY_DATE_IN_PAST_UNCONFIRMED" in r.warnings


def test_medium_confidence_future_date_is_unresolved_and_never_proceeds():
    r = analyse_dl("14/03/2039", score=0.75)
    assert r.recommended_action == MANUAL_REVIEW and r.expiry["status"] == "UNRESOLVED"


def test_past_date_on_uncertain_classification_is_not_established():
    # Hinted as a PAN: the DL is read but the type mismatch makes every reading unreliable.
    r = analyse_dl("04/12/2020", hint="PAN")
    assert r.document_type == "DRIVING_LICENSE" and "DOCUMENT_TYPE_MISMATCH" in r.review_reasons
    assert r.expiry["status"] == "UNRESOLVED" and r.recommended_action == MANUAL_REVIEW and not r.reject_reasons


def test_established_expiry_wins_over_other_capture_problems():
    texts = [t for t in dl_lines("04/12/2020") if not t.startswith("Name")]  # name missing -> would be RETRY
    r = run(texts, hint="DRIVING_LICENSE", today=TODAY)
    assert "NAME_NOT_READ" in r.retry_reasons
    assert r.recommended_action == REJECT and r.reject_reasons == ["DOCUMENT_EXPIRED"]


def test_unresolved_expiry_never_proceeds_exhaustively():
    """Over a grid of readings and confidences, PROCEED only ever happens with an established VALID expiry,
    and REJECT only with an established past date read with HIGH confidence."""
    texts = ["14/03/2039", "05/12/2026", "04/12/2026", "31/02/2030", "14/03/39", "I4/O3/2039", "(NT)", None,
             "14/03/2039 13/03/2029"]
    for t in texts:
        for score in (0.97, 0.86, 0.75, 0.62, 0.5):
            r = analyse_dl(t, score=score)
            if r.recommended_action == PROCEED:
                assert r.expiry["status"] == "VALID", (t, score)
            if r.recommended_action == REJECT:
                assert r.expiry["status"] == "EXPIRED" and score >= CAT.high and t == "04/12/2026", (t, score)
            if r.expiry["status"] == "UNRESOLVED":
                assert r.recommended_action in (RETRY, MANUAL_REVIEW), (t, score)


def test_decide_never_establishes_expiry_without_high_band_and_reliable_context():
    common = dict(field_status="VALID", field_code=None, today=TODAY, time_zone="Asia/Kolkata")
    assert ex.decide(iso="2026-12-04", band="HIGH", established_context=True, **common).status == "EXPIRED"
    assert ex.decide(iso="2026-12-04", band="MEDIUM", established_context=True, **common).status == "UNRESOLVED"
    assert ex.decide(iso="2026-12-04", band="HIGH", established_context=False, **common).status == "UNRESOLVED"
    assert ex.decide(iso="2026-12-04", band="LOW", established_context=True, **common).code == "EXPIRY_LOW_CONFIDENCE"
    assert ex.decide(iso="2026-12-05", band="HIGH", established_context=True, **common).code == "EXPIRES_TODAY"
    assert ex.decide(iso=None, field_status="MISSING", field_code=None, band="LOW", established_context=True,
                     today=TODAY, time_zone="UTC").code == "EXPIRY_NOT_READ"


# other documents unchanged
def test_other_document_types_are_unaffected():
    for doc in ("AADHAAR", "PAN", "PASSPORT", "VOTER_ID"):
        back = document_lines(doc, side="BACK") if doc in ("AADHAAR", "VOTER_ID", "PASSPORT") else None
        r = run(document_lines(doc), hint=doc, back=back, today=TODAY)
        assert r.expiry is None and not r.reject_reasons and r.recommended_action != REJECT, doc


# API (mock engine)
def _lines(texts):
    return [OcrLine(t, 0.97, 40, 40 + i * 50, 40 + 18 * len(t), 80 + i * 50) for i, t in enumerate(texts)]


@pytest.fixture
def expired_service():
    original = get_ocr_service()
    svc = OcrService(MockOcrEngine(_lines(dl_lines("04/12/2020"))), load_catalogue(), max_concurrency=2, timeout=5,
                     queue_timeout=1)
    set_ocr_service(svc)
    yield svc
    set_ocr_service(original)


def test_api_reports_expired_licence_as_reject_without_exposing_the_number(expired_service, caplog):
    raw = card_bytes("DRIVING_LICENSE")
    body = {"documentTypeHint": "DRIVING_LICENSE",
            "images": [{"side": "FRONT", "image": {"contentBase64": base64.b64encode(raw).decode(),
                                                   "contentType": "image/jpeg"}}]}
    caplog.set_level("DEBUG")
    r = TestClient(app).post("/api/v1/document/analyze", json=body)
    assert r.status_code == 200
    j = r.json()
    assert j["recommendedAction"] == "REJECT" and j["status"] == "SIMULATED"
    assert j["rejectReasons"] == ["DOCUMENT_EXPIRED"]
    assert j["expiry"]["status"] == "EXPIRED" and j["expiry"]["rule"] == "VALID_THROUGH_EXPIRY_DATE"
    assert j["expiry"]["timeZone"] == "Asia/Kolkata" and len(j["expiry"]["evaluatedOn"]) == 10
    assert "2020-12-04" not in str(j["expiry"])  # the decision carries no date
    logs = emitted_text(caplog.records)
    assert TEST_DL not in logs and "2020" not in logs


def test_document_types_endpoint_shows_the_expiry_rule():
    j = TestClient(app).get("/api/v1/document/types").json()
    docs = {d["id"]: d for d in j["documents"]}
    assert docs["DRIVING_LICENSE"]["expiry"] == {"field": "validTill", "rule": "VALID_THROUGH_EXPIRY_DATE",
                                                 "onExpired": "REJECT"}
    assert all(docs[d]["expiry"] is None for d in ("AADHAAR", "PAN", "PASSPORT", "VOTER_ID"))


def test_unknown_time_zone_fails_at_start_up(monkeypatch):
    from app.core.config import Settings

    monkeypatch.setenv("EKYC_DOCUMENT_TIMEZONE", "Not/AZone")
    with pytest.raises(ValueError):
        Settings()
    monkeypatch.setenv("EKYC_DOCUMENT_TIMEZONE", "UTC")
    assert Settings().document_time_zone == "UTC"
