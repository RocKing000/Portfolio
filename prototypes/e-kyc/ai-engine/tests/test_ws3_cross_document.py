import logging

import pytest
from fastapi.testclient import TestClient

from app.schemas.programme_contracts import CheckOutcome, ReasonCategory
from main import app
from modules.cross_document import DocumentInput, FieldInput, compare_documents
from modules.cross_document.evaluate import cases, doc, evaluate

client = TestClient(app)
URL = "/api/v1/document/cross-check"


def test_synthetic_harness_has_no_false_consistent_or_false_conflict():
    report = evaluate()
    assert report["mismatches"] == []
    assert (report["falseConsistent"], report["falseConflict"], report["missedConflict"]) == (0, 0, 0)
    assert set(report["byCategory"]) == {"consistent", "conflict", "near_miss", "missing", "unsupported"}


def test_harness_counts_a_wrong_outcome():
    broken = [c for c in cases() if c.case_id in ("same_two", "different_person")]
    swapped = [type(c)(c.case_id, c.category, e, c.documents) for c, e in
               zip(broken, (CheckOutcome.FAILED, CheckOutcome.PASSED))]
    report = evaluate(swapped)
    assert (report["falseConsistent"], report["falseConflict"], report["missedConflict"]) == (1, 1, 1)
    assert len(report["mismatches"]) == 2


def test_result_does_not_depend_on_document_order():
    for case in cases():
        forward = compare_documents(case.documents)
        backward = compare_documents(tuple(reversed(case.documents)))
        assert forward.outcome is backward.outcome, case.case_id
        assert [(f.outcome, f.reasons) for f in forward.fields] == [(f.outcome, f.reasons) for f in backward.fields], case.case_id


def test_explanations_never_carry_values():
    values = {f.value for c in cases() for d in c.documents for f in d.fields if f.value and len(f.value) > 2}
    for case in cases():
        r = compare_documents(case.documents)
        text = " ".join([r.explanation, *(f.explanation for f in r.fields)])
        assert not [v for v in values if v in text and v not in ("name", "MALE", "FEMALE")], case.case_id


def test_conflict_names_the_field_and_reason_category():
    r = compare_documents([doc("a", "PAN", name="TESTA SAMPLE", dateOfBirth="1990-01-01"),
                           doc("b", "AADHAAR", name="TESTA SAMPLE", dateOfBirth="1991-01-01")])
    assert r.outcome is CheckOutcome.FAILED and r.reason_category is ReasonCategory.DATA_CONFLICT
    assert r.field("person.date_of_birth").outcome is CheckOutcome.FAILED
    assert r.field("person.full_name").outcome is CheckOutcome.PASSED
    assert r.field("person.gender").reasons == ("INSUFFICIENT_DATA",)


def test_simulated_input_never_passes():
    a = doc("a", "PAN", name="TESTA SAMPLE", dateOfBirth="1990-01-01")
    b = DocumentInput("b", "AADHAAR", a.fields, simulated=True)
    r = compare_documents([a, b])
    assert r.outcome is CheckOutcome.SIMULATED and r.simulated
    assert {f.outcome for f in r.fields} == {CheckOutcome.SIMULATED}


@pytest.mark.parametrize("documents", [
    [doc("a", "PAN"), doc("a", "AADHAAR")],
    [doc("a", "PAN", gender="FEMALE")],
    [DocumentInput("a", "PAN", (FieldInput("name", "X Y", "USABLE"), FieldInput("name", "X Z", "USABLE")))],
])
def test_bad_input_is_refused(documents):
    with pytest.raises(ValueError):
        compare_documents(documents)


def _field(name, value, status="USABLE"):
    return {"name": name, "value": value, "status": status}


def _body(second_dob="1990-08-14", is_mock=False, **extra):
    def document(ref, kind, dob):
        return {"documentRef": ref, "documentType": kind, "isMock": is_mock,
                "fields": [_field("name", "ZZSYNTH PERSONA"), _field("dateOfBirth", dob)]}

    return {"documents": [document("pan", "PAN", "1990-08-14"), document("aadhaar", "AADHAAR", second_dob)], **extra}


def test_endpoint_consistent_and_conflicting(caplog):
    caplog.set_level(logging.INFO)
    ok = client.post(URL, json=_body()).json()
    assert (ok["outcome"], ok["status"], ok["isMock"], ok["layer"]) == ("PASSED", "SUCCESS", False, "CROSS_DOCUMENT")
    bad = client.post(URL, json=_body("1991-08-14"))
    assert bad.json()["outcome"] == "FAILED" and bad.json()["reasonCategory"] == "DATA_CONFLICT"
    assert "ZZSYNTH" not in bad.text and "1991-08-14" not in bad.text
    logged = " ".join(str(vars(r)) for r in caplog.records)
    assert "cross-document compared" in logged and "ZZSYNTH" not in logged and "1991-08-14" not in logged


def test_endpoint_simulated():
    body = client.post(URL, json=_body(is_mock=True)).json()
    assert (body["outcome"], body["status"], body["isMock"]) == ("SIMULATED", "SIMULATED", True)


@pytest.mark.parametrize("mutate", [
    lambda b: b["documents"][0]["fields"][0].pop("status"),
    lambda b: b["documents"][0].pop("isMock"),
    lambda b: b["documents"][1].update(documentRef="pan"),
    lambda b: b["documents"][0]["fields"].append(_field("notAField", "ZZSYNTH")),
    lambda b: b.update(documents=[]),
])
def test_endpoint_refuses_bad_requests_without_echoing_values(mutate):
    body = _body()
    mutate(body)
    response = client.post(URL, json=body)
    assert response.status_code == 422 and response.json()["error"] == "VALIDATION_ERROR"
    assert "ZZSYNTH" not in response.text


def test_endpoint_accepts_what_document_analysis_returns():
    """The fields of /document/analyze can be passed on as they are (name, value, status)."""
    from modules.catalogue import load_catalogue
    from modules.ocr.engines import MockOcrEngine
    from modules.ocr.pipeline import SideInput, analyse
    from tests.test_extraction import _png

    cat, engine = load_catalogue(), MockOcrEngine()
    documents = []
    for kind in ("PAN", "DRIVING_LICENSE"):
        result = analyse([SideInput("FRONT", _png())], engine, cat, hint=kind)
        documents.append({"documentRef": kind, "documentType": result.document_type, "isMock": False,
                          "fields": [_field(f.name, f.value, f.status) for f in result.fields]})
    body = client.post(URL, json={"documents": documents}).json()
    assert body["outcome"] == "PASSED", body
