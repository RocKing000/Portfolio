"""Evaluation arithmetic against hand-computed values. The "results" are typed in here: no detector produced them,
and none of these numbers says anything about any detector."""
import json

import pytest

from modules.pad_evaluation.harness import Manifest, evaluate, load_manifest, wilson_interval


def _rows(prefix, label, instrument, bona_fide=0, attack=0, none=0):
    decisions = ["BONA_FIDE"] * bona_fide + ["ATTACK"] * attack + ["NO_RESPONSE"] * none
    rows = []
    for i, decision in enumerate(decisions):
        row = {"sampleId": f"{prefix}-{i}", "datasetId": "typed", "synthetic": True, "label": label, "decision": decision}
        if instrument:
            row["attackInstrument"] = instrument
        rows.append(row)
    return rows


def _manifest(results=None):
    if results is None:
        results = (_rows("p", "ATTACK", "PRINT", bona_fide=1, attack=9, none=2)      # APCER 1/10, APNRR 2/12
                   + _rows("r", "ATTACK", "REPLAY", bona_fide=5, attack=5)           # APCER 5/10, APNRR 0/10
                   + _rows("b", "BONA_FIDE", None, bona_fide=10, none=10))           # BPCER 0/10, BPNRR 10/20
    return {
        "manifestVersion": "1.0", "evaluationType": "PAD",
        "subject": {"provider": "none", "model": "typed-in", "version": "0", "operatingPoint": "typed by the test"},
        "datasets": [{"datasetId": "typed", "synthetic": True, "provenance": "typed into the unit test",
                      "usageRights": "repository test data"}],
        "results": results,
    }


def _parse(data) -> Manifest:
    return Manifest.model_validate_json(json.dumps(data))


# Wilson 95 % limits worked by hand (z^2 = 3.84146): 1/10, 5/10, 0/10 are the usual textbook values.
@pytest.mark.parametrize("errors,total,low,high", [
    (1, 10, 0.0179, 0.4042),
    (5, 10, 0.2366, 0.7634),
    (0, 10, 0.0, 0.2775),     # upper limit = z^2 / (10 + z^2) = 3.84146 / 13.84146
    (10, 10, 0.7225, 1.0),
    (2, 12, 0.0470, 0.4480),
])
def test_wilson_interval(errors, total, low, high):
    assert wilson_interval(errors, total) == pytest.approx((low, high), abs=5e-5)


def test_wilson_interval_without_observations_or_with_nonsense():
    assert wilson_interval(0, 0) is None
    with pytest.raises(ValueError):
        wilson_interval(2, 1)


def test_rates_match_the_hand_computed_values():
    report = evaluate(_parse(_manifest()))
    pais = report["attackInstruments"]
    assert list(pais) == ["PRINT", "REPLAY"]
    assert (pais["PRINT"]["apcer"]["count"], pais["PRINT"]["apcer"]["total"], pais["PRINT"]["apcer"]["rate"]) == (1, 10, 0.1)
    assert (pais["PRINT"]["apnrr"]["count"], pais["PRINT"]["apnrr"]["total"]) == (2, 12)
    assert pais["PRINT"]["apnrr"]["rate"] == pytest.approx(1 / 6)
    assert pais["REPLAY"]["apcer"]["rate"] == 0.5 and pais["REPLAY"]["apnrr"]["rate"] == 0.0
    assert pais["REPLAY"]["apcer"]["ci95"] == pytest.approx([0.2366, 0.7634], abs=5e-5)
    assert report["worstApcer"] == {"attackInstrument": "REPLAY", "rate": 0.5}
    assert (report["bpcer"]["rate"], report["bpcer"]["total"], report["bpnrr"]["rate"]) == (0.0, 10, 0.5)
    assert report["synthetic"] is True and "not an approval" in report["statement"]
    assert report["datasets"][0]["usageRights"] == "repository test data"


def test_a_rate_with_nothing_to_measure_is_null_not_zero():
    report = evaluate(_parse(_manifest(_rows("p", "ATTACK", "PRINT", none=3))))
    assert report["attackInstruments"]["PRINT"]["apcer"] == {"count": 0, "total": 0, "rate": None, "ci95": None}
    assert report["worstApcer"] is None
    assert report["bpcer"]["rate"] is None and report["bpnrr"]["rate"] is None


@pytest.mark.parametrize("section", ["results", "datasets"])
@pytest.mark.parametrize("value", ["absent", False, "true", 1, None])
def test_anything_not_declared_synthetic_is_refused(section, value):
    data = _manifest()
    if value == "absent":
        del data[section][0]["synthetic"]
    else:
        data[section][0]["synthetic"] = value
    with pytest.raises(ValueError, match="synthetic"):
        _parse(data)


@pytest.mark.parametrize("change", [
    lambda d: d["datasets"][0].pop("provenance"),
    lambda d: d["datasets"][0].update(provenance="  "),
    lambda d: d["datasets"][0].pop("usageRights"),
    lambda d: d["datasets"][0].update(usageRights=""),
    lambda d: d["datasets"].append(dict(d["datasets"][0])),
    lambda d: d["results"][0].update(datasetId="undeclared"),
    lambda d: d["results"].append(dict(d["results"][0])),
    lambda d: d["results"][0].pop("attackInstrument"),
    lambda d: d["results"][-1].update(attackInstrument="PRINT"),
    lambda d: d["results"][0].update(decision="PASSED"),
    lambda d: d["results"][0].update(score=0.9),
    lambda d: d.update(results=[]),
    lambda d: d.update(manifestVersion="2.0"),
])
def test_an_unacceptable_manifest_is_refused(change):
    data = _manifest()
    change(data)
    with pytest.raises(ValueError):
        _parse(data)


def test_load_manifest_reads_a_file(tmp_path):
    path = tmp_path / "manifest.json"
    path.write_text(json.dumps(_manifest()), encoding="utf-8")
    assert len(load_manifest(path).results) == 42
