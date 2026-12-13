"""WS9 / decision D11: service-to-service authentication, correlation id and the request body limit."""
from dataclasses import replace

import pytest
from fastapi.testclient import TestClient

import main
from app.core.config import Settings, settings

client = TestClient(main.app)

KEY = "ws9-synthetic-service-key"
PROTECTED = ["/api/v1/capabilities", "/api/v1/document/types", "/openapi.json", "/docs", "/redoc", "/health/", "/nothing-here"]


def configure(monkeypatch, **values):
    monkeypatch.setattr(main, "settings", replace(settings, **{"service_key": "", "allow_unauthenticated": False, **values}))


def test_settings_read_the_environment_and_default_to_closed(monkeypatch):
    monkeypatch.delenv("EKYC_SERVICE_KEY")
    monkeypatch.delenv("EKYC_ALLOW_UNAUTHENTICATED")
    assert (Settings().service_key, Settings().allow_unauthenticated) == ("", False)
    monkeypatch.setenv("EKYC_SERVICE_KEY", f"  {KEY}\n")
    monkeypatch.setenv("EKYC_ALLOW_UNAUTHENTICATED", "TRUE")
    assert (Settings().service_key, Settings().allow_unauthenticated) == (KEY, True)
    assert KEY not in repr(Settings())
    monkeypatch.setenv("EKYC_ALLOW_UNAUTHENTICATED", "1")  # only the word "true"
    assert Settings().allow_unauthenticated is False


@pytest.mark.parametrize("path", PROTECTED)
def test_a_configured_key_is_required_on_everything_but_health(monkeypatch, path):
    configure(monkeypatch, service_key=KEY, allow_unauthenticated=True)  # the opt-out never overrides a configured key
    for headers in ({}, {"X-EKYC-Service-Key": "wrong"}, {"X-EKYC-Service-Key": KEY + "x"}, {"X-EKYC-Service-Key": b"\xff\xfe"}):
        r = client.get(path, headers=headers)
        assert r.status_code == 401 and r.json()["code"] == "UNAUTHENTICATED" and r.json()["retryable"] is False
        assert KEY not in r.text
    assert client.get(path, headers={"X-EKYC-Service-Key": KEY}).status_code not in (401, 503)


@pytest.mark.parametrize("path", PROTECTED)
def test_with_no_key_only_health_is_served(monkeypatch, path):
    configure(monkeypatch)
    r = client.get(path, headers={"X-EKYC-Service-Key": ""})
    assert r.status_code == 503 and r.json()["code"] == "UNAVAILABLE"
    assert client.post("/api/v1/document/analyze", json={}).status_code == 503


@pytest.mark.parametrize("values", [{}, {"service_key": KEY}])
def test_health_and_readiness_need_no_key(monkeypatch, values):
    configure(monkeypatch, **values)
    assert client.get("/health").status_code == 200
    assert client.get("/api/v1/ocr/readiness").status_code in (200, 503)
    assert "code" not in client.get("/api/v1/ocr/readiness").json()


def test_the_explicit_opt_out_serves_without_a_key(monkeypatch):
    configure(monkeypatch, allow_unauthenticated=True)
    assert client.get("/api/v1/capabilities").status_code == 200


def test_the_correlation_id_is_returned_and_an_unsafe_one_is_dropped(monkeypatch):
    configure(monkeypatch, service_key=KEY)
    r = client.get("/api/v1/capabilities", headers={"X-Correlation-ID": "case-42:abc"})
    assert r.headers["X-Correlation-ID"] == "case-42:abc" and r.json()["correlationId"] == "case-42:abc"
    ok = client.get("/api/v1/capabilities", headers={"X-EKYC-Service-Key": KEY, "X-Correlation-ID": "case-43"})
    assert ok.status_code == 200 and ok.headers["X-Correlation-ID"] == "case-43"
    for unsafe in ("x" * 65, "a b", "{inject}"):
        r = client.get("/health", headers={"X-Correlation-ID": unsafe})
        assert "X-Correlation-ID" not in r.headers


def test_a_body_over_the_limit_is_refused_whether_or_not_its_length_is_declared(monkeypatch):
    configure(monkeypatch, allow_unauthenticated=True, max_request_bytes=1000)
    url, headers = "/api/v1/document/detect", {"Content-Type": "application/json"}
    declared = client.post(url, content=b" " * 1001, headers=headers)
    chunked = client.post(url, content=iter([b" " * 600, b" " * 600]), headers=headers)
    assert "content-length" not in chunked.request.headers
    for r in (declared, chunked):
        assert r.status_code == 413 and r.json()["error"] == "PAYLOAD_TOO_LARGE"
    # Within the limit, sent in pieces: the whole body reaches the route.
    r = client.post(url, content=iter([b'{"scenario":', b'"SUCCESS"}']), headers=headers)
    assert r.status_code == 422 and "image" in r.json()["message"] and "scenario" not in r.json()["message"]


def test_an_unauthenticated_body_is_refused_before_it_is_measured(monkeypatch):
    configure(monkeypatch, service_key=KEY, max_request_bytes=10)
    assert client.post("/api/v1/document/detect", content=b" " * 100).status_code == 401
