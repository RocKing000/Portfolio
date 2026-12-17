"""identify/1: hint-free document and page identification (synthetic text only; no real OCR, no applicant data)."""
import base64
import hashlib
import hmac as hmac_mod
import json
import time
import uuid
from dataclasses import replace
from types import SimpleNamespace

import pytest
from fastapi.testclient import TestClient

import main
from app.core import config as config_module
from app.core.config import settings
from app.schemas.identification import IdentifyRequest, Operation, Outcome
from modules.catalogue import load_catalogue
from modules.field_extraction.classify import classify
from modules.identification import security
from modules.identification.decision import decide, resolve_type
from modules.ocr.service import OcrService, set_ocr_service
from modules.ocr.synthetic import document_lines
from tests.fixtures.synthetic_cards import card_bytes

KEY = "identify-synthetic-service-key"
PATH = "/api/v1/document/identify"
CAT = load_catalogue()
client = TestClient(main.app)

AADHAAR_ROUTE = {"AADHAAR": ["FRONT", "BACK"]}
ALL_ROUTES = {"AADHAAR": ["FRONT", "BACK"], "PAN": ["FRONT"], "PASSPORT": ["INFO_PAGE", "ADDRESS_PAGE"]}


# ---------------------------------------------------------------------------------------------------- decision logic
def run(lines, routes=ALL_ROUTES, operation=Operation.INTAKE, expected=None):
    return decide(lines, catalogue=CAT, permitted_roles=routes, operation=operation, expected=expected)


@pytest.mark.parametrize("doc,side,role", [("AADHAAR", "FRONT", "FRONT"), ("PAN", "FRONT", "FRONT"),
                                           ("PASSPORT", "FRONT", "INFO_PAGE")])
def test_primary_pages_are_identified_from_text_alone(doc, side, role):
    d = run(document_lines(doc, side=side))
    assert (d.outcome, d.document_type, d.page_role) == (Outcome.IDENTIFIED, doc, role)
    assert d.type_basis == "CLASSIFIER"


def test_a_single_page_route_has_an_implied_role_and_says_so():
    d = run(document_lines("PAN"))
    assert d.role_basis == "IMPLIED_SINGLE_PAGE_ROUTE"


def test_the_passport_address_page_is_identified_by_its_page_rule_not_the_classifier():
    d = run(document_lines("PASSPORT", side="BACK"), operation=Operation.ADDITIONAL_PAGE,
            expected=SimpleNamespace(document_type="PASSPORT", role="ADDRESS_PAGE"))
    assert (d.outcome, d.document_type, d.page_role, d.type_basis, d.confidence) == (
        Outcome.IDENTIFIED, "PASSPORT", "ADDRESS_PAGE", "PAGE_RULE", None)


def test_a_valid_later_page_offered_first_is_recognised_but_not_accepted_as_intake():
    d = run(document_lines("AADHAAR", side="BACK"))
    assert (d.outcome, d.document_type, d.page_role) == (Outcome.PRIMARY_PAGE_REQUIRED, "AADHAAR", "BACK")
    d = run(document_lines("PASSPORT", side="BACK"))
    assert (d.outcome, d.page_role) == (Outcome.PRIMARY_PAGE_REQUIRED, "ADDRESS_PAGE")


def test_additional_page_matches_the_page_asked_for():
    expected = SimpleNamespace(document_type="AADHAAR", role="BACK")
    ok = run(document_lines("AADHAAR", side="BACK"), operation=Operation.ADDITIONAL_PAGE, expected=expected)
    assert (ok.outcome, ok.page_role) == (Outcome.IDENTIFIED, "BACK")
    same_again = run(document_lines("AADHAAR", side="FRONT"), operation=Operation.ADDITIONAL_PAGE, expected=expected)
    assert same_again.outcome is Outcome.PAGE_ROLE_MISMATCH
    other_doc = run(document_lines("PAN"), operation=Operation.ADDITIONAL_PAGE, expected=expected)
    assert other_doc.outcome is Outcome.PAGE_TYPE_MISMATCH


def test_a_known_type_the_workflow_does_not_accept_is_not_accepted_not_unsupported():
    d = run(document_lines("PAN"), routes=AADHAAR_ROUTE)
    assert (d.outcome, d.document_type) == (Outcome.NOT_ACCEPTED_BY_WORKFLOW, "PAN")
    assert d.page_role is None


def test_text_matching_nothing_is_unsupported_and_no_text_is_uncertain():
    assert run(["lorem ipsum dolor", "sit amet"]).outcome is Outcome.UNSUPPORTED_DOCUMENT
    assert run([]).outcome is Outcome.UNCERTAIN_TYPE
    assert run(["  ", ""]).outcome is Outcome.UNCERTAIN_TYPE


def test_a_two_page_type_whose_page_cannot_be_told_is_uncertain_role():
    lines = document_lines("AADHAAR", side="FRONT") + ["Address:"]  # both pages on one sheet
    d = run(lines)
    assert (d.outcome, d.document_type, d.page_role) == (Outcome.UNCERTAIN_ROLE, "AADHAAR", None)


def test_a_role_the_route_does_not_permit_is_refused():
    d = run(document_lines("AADHAAR", side="BACK"), routes={"AADHAAR": ["FRONT"], "PAN": ["FRONT"]})
    assert d.outcome is Outcome.ROLE_NOT_IN_ROUTE


def test_resolve_type_never_picks_between_tied_or_nearly_tied_types():
    kw = dict(min_score=3.0, strong_score=6.0, high=0.85)
    assert resolve_type({"A": 9.0, "B": 9.0}, **kw).kind == "TIE"
    assert resolve_type({"A": 9.0, "B": 8.5}, **kw).kind == "NEAR_TIE"
    assert resolve_type({"A": 9.0, "B": 8.0}, **kw).kind == "NEAR_TIE"  # within 1.0 is a near tie, as in classify()
    assert resolve_type({"A": 9.0, "B": 7.9}, **kw).kind == "CONFIDENT"
    assert resolve_type({"A": 4.0, "B": 0.0}, **kw).kind == "LOW_CONFIDENCE"  # 4/6 = 0.667 < 0.85
    assert resolve_type({"A": 2.0}, **kw).kind == "NONE"
    assert resolve_type({}, **kw).kind == "NONE"


def test_tied_text_is_uncertain_not_resolved():
    # Text that scores two documents identically must never resolve to either.
    both = document_lines("PAN") + document_lines("VOTER_ID")
    d = run(both, routes={**ALL_ROUTES, "VOTER_ID": ["FRONT"]})
    assert d.outcome is Outcome.UNCERTAIN_TYPE
    assert d.document_type is None


@pytest.mark.parametrize("doc,side", [("AADHAAR", "FRONT"), ("AADHAAR", "BACK"), ("PAN", "FRONT"), ("PASSPORT", "FRONT"),
                                      ("DRIVING_LICENSE", "FRONT"), ("VOTER_ID", "FRONT")])
def test_resolve_type_confidence_matches_the_classifier_so_it_cannot_drift(doc, side):
    lines = document_lines(doc, side=side)
    found = classify(lines, CAT)
    mine = resolve_type(found.scores, min_score=CAT.min_score, strong_score=CAT.strong_score, high=CAT.high)
    assert mine.confidence == found.confidence
    assert (mine.best if mine.kind in ("CONFIDENT", "LOW_CONFIDENCE") else None) == (
        found.document_type if found.confidence >= CAT.high else None) or found.document_type is None


def test_the_decision_ignores_any_hint_because_it_has_no_hint_input():
    import inspect
    assert not any("hint" in name for name in inspect.signature(decide).parameters)


# ---------------------------------------------------------------------------------------------------- request contract
def evidence(raw: bytes) -> dict:
    return {"evidenceId": str(uuid.uuid4()), "sha256": hashlib.sha256(raw).hexdigest(), "contentType": "image/jpeg",
            "sizeBytes": len(raw)}


def body_for(raw: bytes, **over) -> dict:
    body = {
        "contractVersion": "identify/1", "requestId": str(uuid.uuid4()), "operation": "INTAKE", "evidence": evidence(raw),
        "image": {"contentBase64": base64.b64encode(raw).decode()}, "candidateTypes": ["AADHAAR", "PAN", "PASSPORT"],
        "permittedRoles": ALL_ROUTES, "pageOrderPolicy": "PRIMARY_FIRST",
        "binding": {"snapshotHash": "a" * 64, "routeCatalogueVersion": "routes/1", "routeCatalogueHash": "b" * 64,
                    "policyVersion": "p/1"},
    }
    body.update(over)
    return body


def test_an_unknown_field_such_as_a_type_hint_is_rejected_by_the_contract():
    raw = card_bytes("PAN")
    for extra in ("documentTypeHint", "hint", "expectedType"):
        with pytest.raises(Exception):
            IdentifyRequest.model_validate(body_for(raw, **{extra: "PAN"}))


@pytest.mark.parametrize("patch", [
    {"candidateTypes": ["AADHAAR", "AADHAAR"]},
    {"candidateTypes": ["AADHAAR"]},  # permittedRoles lists more
    {"permittedRoles": {"AADHAAR": ["FRONT", "FRONT"], "PAN": ["FRONT"], "PASSPORT": ["INFO_PAGE"]}},
    {"permittedRoles": {"AADHAAR": [], "PAN": ["FRONT"], "PASSPORT": ["INFO_PAGE"]}},
    {"permittedRoles": {"AADHAAR": ["SIDEWAYS"], "PAN": ["FRONT"], "PASSPORT": ["INFO_PAGE"]}},
    {"operation": "ADDITIONAL_PAGE"},  # needs expectedForAdditionalPage
    {"expectedForAdditionalPage": {"documentType": "PAN", "role": "FRONT"}},  # only for ADDITIONAL_PAGE
    {"operation": "ADDITIONAL_PAGE", "expectedForAdditionalPage": {"documentType": "PAN", "role": "BACK"}},
])
def test_inconsistent_requests_are_refused(patch):
    with pytest.raises(Exception):
        IdentifyRequest.model_validate(body_for(card_bytes("PAN"), **patch))


# ---------------------------------------------------------------------------------------------------- security
def sign(body: bytes, *, key=KEY, timestamp=None, nonce=None, path=PATH):
    timestamp = str(int(time.time())) if timestamp is None else str(timestamp)
    nonce = nonce or uuid.uuid4().hex
    return {"X-EKYC-Timestamp": timestamp, "X-EKYC-Nonce": nonce,
            "X-EKYC-Signature": security.sign_request(key, "POST", path, timestamp, nonce, body),
            "Content-Type": "application/json"}


def test_the_signature_matches_an_independent_computation():
    body = b'{"a":1}'
    key = hmac_mod.new(b"k", b"ekyc-identify/1|request", hashlib.sha256).digest()
    text = "\n".join(["identify/1", "POST", "/p", "1700000000", "n" * 16, hashlib.sha256(body).hexdigest()]).encode()
    expected = hmac_mod.new(key, text, hashlib.sha256).hexdigest()
    assert security.sign_request("k", "POST", "/p", "1700000000", "n" * 16, body) == expected
    assert len(expected) == 64  # the .NET side must reproduce this value from the definition in security.py's docstring


class FakeEngine:
    name, version, model, is_mock, ready = "fake", "0", "fake", False, True

    def __init__(self):
        self.lines: list[str] = []

    def initialise(self):
        pass

    def recognise(self, image, side=None):
        return SimpleNamespace(lines=[SimpleNamespace(text=t) for t in self.lines])


@pytest.fixture
def env(monkeypatch):
    engine = FakeEngine()
    set_ocr_service(OcrService(engine, CAT, max_concurrency=1, timeout=30, queue_timeout=5))
    configured = replace(settings, service_key=KEY, allow_unauthenticated=False,
                         identify_freshness_seconds=60, identify_nonce_cache_entries=100)
    monkeypatch.setattr(main, "settings", configured)
    monkeypatch.setattr(config_module, "settings", configured)
    security.reset_nonce_cache()
    yield SimpleNamespace(engine=engine, settings=configured)
    set_ocr_service(None)
    security.reset_nonce_cache()


def post(env, raw_image: bytes, lines, *, headers=None, body=None, **over):
    env.engine.lines = lines
    payload = json.dumps(body if body is not None else body_for(raw_image, **over)).encode()
    h = {"X-EKYC-Service-Key": KEY, **(headers if headers is not None else sign(payload))}
    return client.post(PATH, content=payload, headers=h), payload


def test_an_identified_page_comes_back_authenticated_and_bound_to_the_request(env):
    raw = card_bytes("PAN")
    r, payload = post(env, raw, document_lines("PAN"))
    assert r.status_code == 200, r.text
    body = r.json()
    sent = json.loads(payload)
    assert (body["outcome"], body["documentType"], body["pageRole"]) == ("IDENTIFIED", "PAN", "FRONT")
    assert body["requestId"] == sent["requestId"] and body["evidenceSha256"] == sent["evidence"]["sha256"]
    assert body["echo"]["snapshotHash"] == "a" * 64 and body["echo"]["candidateTypes"] == sent["candidateTypes"]
    assert body["versions"]["policy"]["calibrated"] is False and body["isSimulated"] is False
    assert body["requestNonce"] in r.request.headers["X-EKYC-Nonce"]
    assert body["responseMac"] == security.response_mac(KEY, body)
    body["outcome"] = "UNSUPPORTED_DOCUMENT"
    assert body["responseMac"] != security.response_mac(KEY, body)  # any change to the answer breaks the MAC
    assert security.response_mac("another-key", body) != security.response_mac(KEY, body)


def test_no_applicant_input_can_change_the_answer(env):
    raw = card_bytes("PAN")
    r, _ = post(env, raw, document_lines("AADHAAR"))
    assert r.json()["documentType"] == "AADHAAR"  # the text decides; the image bytes are only evidence


def test_a_workflow_that_does_not_accept_the_document_is_an_outcome_not_an_error(env):
    raw = card_bytes("PAN")
    r, _ = post(env, raw, document_lines("PAN"), candidateTypes=["AADHAAR"], permittedRoles=AADHAAR_ROUTE)
    assert r.status_code == 200 and r.json()["outcome"] == "NOT_ACCEPTED_BY_WORKFLOW"


def test_a_simulated_engine_is_a_technical_unavailable_never_an_identification(env):
    env.engine.is_mock = True
    raw = card_bytes("PAN")
    r, _ = post(env, raw, document_lines("PAN"))
    body = r.json()
    assert (r.status_code, body["outcome"], body["isSimulated"], body["documentType"]) == (200, "UNAVAILABLE", True, None)


def test_ocr_not_ready_is_an_http_error(env):
    env.engine.ready = False
    r, _ = post(env, card_bytes("PAN"), [])
    assert r.status_code == 503 and r.json()["error"] == "OCR_NOT_READY"


@pytest.mark.parametrize("what", ["hash", "size"])
def test_the_image_must_be_the_evidence_it_claims_to_be(env, what):
    raw = card_bytes("PAN")
    body = body_for(raw)
    if what == "hash":
        body["evidence"]["sha256"] = "0" * 64
    else:
        body["evidence"]["sizeBytes"] += 1
    r, _ = post(env, raw, document_lines("PAN"), body=body)
    assert r.status_code == 422 and r.json()["error"] == ("EVIDENCE_HASH_MISMATCH" if what == "hash" else "EVIDENCE_SIZE_MISMATCH")


def test_an_unexpected_rule_set_version_is_refused_by_name(env):
    raw = card_bytes("PAN")
    body = body_for(raw)
    body["binding"]["expectedRuleSetVersion"] = "identify-rules/0"
    r, _ = post(env, raw, document_lines("PAN"), body=body)
    assert r.status_code == 409 and r.json()["error"] == "RULESET_MISMATCH"


def test_any_order_is_refused_by_name_because_it_is_not_evaluated(env):
    r, _ = post(env, card_bytes("PAN"), document_lines("PAN"), pageOrderPolicy="ANY_ORDER")
    assert r.status_code == 422 and r.json()["error"] == "PAGE_ORDER_POLICY_NOT_SUPPORTED"


def test_a_hint_in_the_body_is_a_validation_error_naming_the_field_only(env):
    raw = card_bytes("PAN")
    r, _ = post(env, raw, document_lines("PAN"), documentTypeHint="PAN")
    assert r.status_code == 422 and r.json()["error"] == "VALIDATION_ERROR" and "documentTypeHint" in r.json()["message"]
    assert "contentBase64" not in r.text


def test_signature_failures_are_refused_before_the_body_is_read(env):
    raw = card_bytes("PAN")
    payload = json.dumps(body_for(raw)).encode()
    good = sign(payload)
    for headers, code in [
        ({k: v for k, v in good.items() if k != "X-EKYC-Signature"}, "IDENTIFY_SIGNATURE_INVALID"),
        ({**good, "X-EKYC-Signature": "0" * 64}, "IDENTIFY_SIGNATURE_INVALID"),
        ({**good, "X-EKYC-Nonce": "short"}, "IDENTIFY_SIGNATURE_INVALID"),
        (sign(payload, key="wrong-key"), "IDENTIFY_SIGNATURE_INVALID"),
        (sign(payload, path="/api/v1/document/classify"), "IDENTIFY_SIGNATURE_INVALID"),
        (sign(payload, timestamp=int(time.time()) - 3600), "IDENTIFY_STALE_REQUEST"),
        (sign(payload, timestamp=int(time.time()) + 3600), "IDENTIFY_STALE_REQUEST"),
    ]:
        r, _ = post(env, raw, document_lines("PAN"), headers=headers, body=json.loads(payload))
        assert r.status_code == 401 and r.json()["error"] == code, (code, r.text)
    tampered = payload + b" "
    r = client.post(PATH, content=tampered, headers={"X-EKYC-Service-Key": KEY, **good})
    assert r.status_code == 401  # the signature covers the exact bytes


def test_a_replayed_request_is_refused_and_an_invalid_one_does_not_use_a_nonce(env):
    raw = card_bytes("PAN")
    payload = json.dumps(body_for(raw)).encode()
    headers = sign(payload)
    first = client.post(PATH, content=payload, headers={"X-EKYC-Service-Key": KEY, **headers})
    assert first.status_code == 200
    again = client.post(PATH, content=payload, headers={"X-EKYC-Service-Key": KEY, **headers})
    assert again.status_code == 409 and again.json()["error"] == "IDENTIFY_REPLAYED"
    bad = {**sign(payload), "X-EKYC-Signature": "1" * 64}
    client.post(PATH, content=payload, headers={"X-EKYC-Service-Key": KEY, **bad})
    assert len(security.get_nonce_cache(100, 60)) == 1  # only the one valid request occupied a slot


def test_a_full_replay_cache_refuses_and_never_evicts_an_unexpired_nonce(env):
    cache = security.NonceCache(2, 60, clock=lambda: 1000.0)
    cache.claim("a" * 16)
    cache.claim("b" * 16)
    with pytest.raises(security.IdentifyRefused) as full:
        cache.claim("c" * 16)
    assert full.value.code == "IDENTIFY_REPLAY_CACHE_FULL"
    with pytest.raises(security.IdentifyRefused) as replay:
        cache.claim("a" * 16)
    assert replay.value.code == "IDENTIFY_REPLAYED"  # a was not evicted to make room
    later = security.NonceCache(1, 60, clock=iter([1000.0, 1000.0 + 121.0]).__next__)
    later.claim("a" * 16)
    later.claim("b" * 16)  # a has expired by now


def test_the_endpoint_is_closed_until_the_security_values_are_configured(monkeypatch, env):
    for patch in ({"identify_freshness_seconds": 0}, {"identify_nonce_cache_entries": 0}, {"service_key": ""}):
        unconfigured = replace(env.settings, allow_unauthenticated=True, **patch)
        monkeypatch.setattr(main, "settings", unconfigured)
        monkeypatch.setattr(config_module, "settings", unconfigured)
        raw = card_bytes("PAN")
        payload = json.dumps(body_for(raw)).encode()
        r = client.post(PATH, content=payload, headers={"X-EKYC-Service-Key": KEY, **sign(payload)})
        assert r.status_code == 503 and r.json()["error"] == "IDENTIFY_NOT_CONFIGURED", patch


def test_settings_default_to_not_configured(monkeypatch):
    monkeypatch.delenv("EKYC_IDENTIFY_FRESHNESS_SECONDS", raising=False)
    monkeypatch.delenv("EKYC_IDENTIFY_NONCE_CACHE_ENTRIES", raising=False)
    s = config_module.Settings()
    assert (s.identify_freshness_seconds, s.identify_nonce_cache_entries) == (0, 0)
