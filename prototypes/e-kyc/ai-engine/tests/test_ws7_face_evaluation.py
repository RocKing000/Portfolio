"""Face-matching evaluation arithmetic (WS7). Every score below is made up: it tests counting, not any matcher."""
from __future__ import annotations

import json

import pytest

from modules.face_evaluation.harness import Manifest, evaluate, load_manifest

Z2 = 1.959963984540054 ** 2


def _result(n, reference, probe, pair="MATED", outcome="COMPARED", score=None, document="PASSPORT", **extra):
    r = {"comparisonId": f"c{n}", "datasetId": "d1", "synthetic": True, "documentType": document, "referenceId": reference,
         "probeId": probe, "pairType": pair, "outcome": outcome, **extra}
    if score is not None:
        r["score"] = score
    return r


def _manifest(results=None):
    return {"manifestVersion": "1.0", "evaluationType": "FACE_MATCH",
            "subject": {"provider": "test", "model": "none", "version": "0", "scoreDefinition": "made-up numbers"},
            "datasets": [{"datasetId": "d1", "synthetic": True, "provenance": "written by hand in this test",
                          "usageRights": "project test code"}],
            "results": results if results is not None else [
                # PASSPORT: mated 0.9 0.7 0.5 0.3; non-mated 0.6 0.2
                _result(1, "r1", "p1", score=0.9), _result(2, "r2", "p2", score=0.7),
                _result(3, "r3", "p3", score=0.5), _result(4, "r4", "p4", score=0.3),
                _result(5, "r1", "p2", "NON_MATED", score=0.6), _result(6, "r2", "p1", "NON_MATED", score=0.2),
                # one portrait of 5 fails to enrol (its probe p5 is never acquired); one selfie of 5 fails to be acquired
                _result(7, "r5", "p5", outcome="FAILURE_TO_ENROL"), _result(8, "r4", "p6", outcome="FAILURE_TO_ACQUIRE"),
                _result(9, "a1", "p1", score=0.8, document="AADHAAR"),
            ]}


def _parse(m) -> Manifest:
    return Manifest.model_validate_json(json.dumps(m))


def test_rates_match_the_hand_computed_values():
    passport = evaluate(_parse(_manifest()), [0.5, 0.65, 1.0])["documentTypes"]["PASSPORT"]
    assert (passport["matedComparisons"], passport["nonMatedComparisons"]) == (4, 2)
    fte, fta = passport["failureToEnrol"], passport["failureToAcquire"]
    assert (fte["count"], fte["total"], fte["rate"]) == (1, 5, 0.2)   # r1..r5
    assert (fta["count"], fta["total"], fta["rate"]) == (1, 5, 0.2)   # p1..p4, p6; not p5
    at_half, at_065, at_one = passport["sweep"]
    # 0.5 itself matches: mated below it = {0.3}; non-mated at or above it = {0.6}
    assert (at_half["fnmr"]["count"], at_half["fnmr"]["rate"], at_half["fmr"]["rate"]) == (1, 0.25, 0.5)
    assert (at_065["fnmr"]["rate"], at_065["fmr"]["rate"]) == (0.5, 0.0)
    assert (at_one["fnmr"]["rate"], at_one["fmr"]["rate"]) == (1.0, 0.0)


def test_intervals_are_wilson_scores():
    sweep = evaluate(_parse(_manifest()), [0.5, 0.65])["documentTypes"]["PASSPORT"]["sweep"]
    assert sweep[0]["fnmr"]["ci95"] == pytest.approx([0.045586, 0.699358], abs=1e-5)  # 1 of 4
    assert sweep[0]["fmr"]["ci95"] == pytest.approx([0.094531, 0.905469], abs=1e-5)   # 1 of 2
    assert sweep[1]["fmr"]["ci95"] == pytest.approx([0.0, Z2 / (2 + Z2)])            # 0 of 2: not "zero, certainly"


def test_document_types_are_never_pooled_and_an_unobserved_rate_is_null():
    report = evaluate(_parse(_manifest()))
    assert list(report["documentTypes"]) == ["AADHAAR", "PASSPORT"]
    aadhaar = report["documentTypes"]["AADHAAR"]
    assert [p["threshold"] for p in aadhaar["sweep"]] == [0.8]
    assert aadhaar["sweep"][0]["fmr"] == {"count": 0, "total": 0, "rate": None, "ci95": None}
    assert [p["threshold"] for p in report["documentTypes"]["PASSPORT"]["sweep"]] == [0.2, 0.3, 0.5, 0.6, 0.7, 0.9]


def test_the_report_claims_and_recommends_nothing():
    report = evaluate(_parse(_manifest()))
    assert report["synthetic"] is True and "not a threshold recommendation" in report["statement"]
    text = json.dumps(report).lower()
    assert not any(word in text for word in ("accuracy", "recommended", '"eer"', "operatingpoint"))


@pytest.mark.parametrize("where", ["datasets", "results"])
@pytest.mark.parametrize("value", [False, "true", 1, None, "absent"])
def test_anything_not_declared_synthetic_is_refused(where, value):
    m = _manifest()
    if value == "absent":
        del m[where][0]["synthetic"]
    else:
        m[where][0]["synthetic"] = value
    with pytest.raises(ValueError):
        _parse(m)


@pytest.mark.parametrize("field", ["provenance", "usageRights"])
@pytest.mark.parametrize("value", ["   ", None, "absent"])
def test_a_dataset_needs_provenance_and_usage_rights(field, value):
    m = _manifest()
    if value == "absent":
        del m["datasets"][0][field]
    else:
        m["datasets"][0][field] = value
    with pytest.raises(ValueError):
        _parse(m)


@pytest.mark.parametrize("bad", [
    [_result(1, "r", "p")],                                                             # compared without a score
    [_result(1, "r", "p", outcome="FAILURE_TO_ACQUIRE", score=0.5)],                    # a failure with a score
    [_result(1, "r", "p", score=float("nan"))],
    [_result(1, "r", "p", score=0.5), _result(1, "r", "q", score=0.5)],                 # repeated id
    [_result(1, "r", "p", score=0.5), _result(2, "r", "p", score=0.5)],                 # repeated pair
    [_result(1, "r", "p", score=0.5, datasetId="other")],
    [_result(1, "r", "p", score=0.5, image="x")],                                       # unknown member
    [_result(1, "r", "p", score=0.5, document="SELFIE")],
    [_result(1, "r", "p", score=0.5), _result(2, "r", "q", score=0.5, document="PAN")],
    [_result(1, "r", "p", score=0.5), _result(2, "r", "q", outcome="FAILURE_TO_ENROL")],
    [_result(1, "r", "p", score=0.5), _result(2, "s", "p", outcome="FAILURE_TO_ACQUIRE")],
    [],
])
def test_inconsistent_results_are_refused(bad):
    with pytest.raises(ValueError):
        _parse(_manifest(bad))


@pytest.mark.parametrize("thresholds", [[], [float("nan")], [float("inf")]])
def test_thresholds_must_be_real_numbers(thresholds):
    with pytest.raises(ValueError):
        evaluate(_parse(_manifest()), thresholds)


def test_a_manifest_is_read_from_a_file(tmp_path):
    path = tmp_path / "manifest.json"
    path.write_text(json.dumps(_manifest()), encoding="utf-8")
    assert load_manifest(path) == _parse(_manifest())
