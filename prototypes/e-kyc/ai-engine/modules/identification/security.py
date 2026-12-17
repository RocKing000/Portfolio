"""Authentication of identify/1 requests and responses.

The service key already authenticates the caller (middleware in main.py). Identification adds two things on top, because its
answer decides which verification route an applicant is put on:

* a request is bound to its exact body, a timestamp and a single-use nonce, so a captured request cannot be replayed;
* a response carries a MAC under a key derived from the service key, so the caller can tell it was produced by this service
  for this request. An unkeyed hash would prove nothing.

Nothing here invents a security policy value. The freshness window and the nonce-cache size come from configuration
(``IDENTIFY_FRESHNESS_SECONDS``, ``IDENTIFY_NONCE_CACHE_ENTRIES``); zero means "not configured" and the endpoint then refuses
with IDENTIFY_NOT_CONFIGURED. Key rotation is an open owner decision: there is exactly one key.

Limits, stated plainly: plain HTTP on loopback gives no confidentiality; the nonce cache is in memory and is lost on restart
(the durable replay guard is the unique request id that the .NET service stores); the cache never evicts an unexpired nonce, so
a full cache refuses new requests instead of silently forgetting.

Signing string (all parts joined by LF)::

    identify/1 \\n METHOD \\n path \\n timestamp \\n nonce \\n sha256(body) as lowercase hex

Request key  = HMAC-SHA256(service_key, "ekyc-identify/1|request")
Response key = HMAC-SHA256(service_key, "ekyc-identify/1|response")
"""
from __future__ import annotations

import hashlib
import hmac
import json
import re
import threading
import time
from typing import Any, Mapping

TIMESTAMP_HEADER = "X-EKYC-Timestamp"
NONCE_HEADER = "X-EKYC-Nonce"
SIGNATURE_HEADER = "X-EKYC-Signature"

_NONCE = re.compile(r"^[A-Za-z0-9_\-]{16,64}$")
_HEX64 = re.compile(r"^[0-9a-f]{64}$")
_TIMESTAMP = re.compile(r"^[0-9]{1,12}$")


class IdentifyRefused(Exception):
    def __init__(self, status: int, code: str, message: str):
        super().__init__(message)
        self.status, self.code = status, code


def _derive(service_key: str, purpose: str) -> bytes:
    return hmac.new(service_key.encode(), f"ekyc-identify/1|{purpose}".encode(), hashlib.sha256).digest()


def signing_string(method: str, path: str, timestamp: str, nonce: str, body: bytes) -> bytes:
    return "\n".join(["identify/1", method.upper(), path, timestamp, nonce, hashlib.sha256(body).hexdigest()]).encode()


def sign_request(service_key: str, method: str, path: str, timestamp: str, nonce: str, body: bytes) -> str:
    return hmac.new(_derive(service_key, "request"), signing_string(method, path, timestamp, nonce, body),
                    hashlib.sha256).hexdigest()


def canonical_json(payload: Mapping[str, Any]) -> bytes:
    return json.dumps(payload, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode()


def response_mac(service_key: str, payload: Mapping[str, Any]) -> str:
    """MAC over the canonical JSON of the response without its own ``responseMac`` field."""
    body = {k: v for k, v in payload.items() if k != "responseMac"}
    return hmac.new(_derive(service_key, "response"), canonical_json(body), hashlib.sha256).hexdigest()


class NonceCache:
    """Single-use nonces for the freshness window. Never evicts an unexpired entry."""

    def __init__(self, capacity: int, window_seconds: int, clock=time.time):
        self.capacity, self.window, self._clock = capacity, window_seconds, clock
        self._seen: dict[str, float] = {}
        self._lock = threading.Lock()

    def __len__(self) -> int:
        return len(self._seen)

    def claim(self, nonce: str) -> None:
        now = self._clock()
        with self._lock:
            for key in [k for k, expires in self._seen.items() if expires <= now]:
                del self._seen[key]
            if nonce in self._seen:
                raise IdentifyRefused(409, "IDENTIFY_REPLAYED", "This request was already received")
            if len(self._seen) >= self.capacity:
                raise IdentifyRefused(503, "IDENTIFY_REPLAY_CACHE_FULL", "Replay protection is at capacity; retry later")
            # A nonce must outlive the window in which its timestamp is still accepted (before and after "now").
            self._seen[nonce] = now + 2 * self.window


_cache: NonceCache | None = None
_cache_lock = threading.Lock()


def get_nonce_cache(capacity: int, window: int) -> NonceCache:
    global _cache
    with _cache_lock:
        if _cache is None or (_cache.capacity, _cache.window) != (capacity, window):
            _cache = NonceCache(capacity, window)
        return _cache


def reset_nonce_cache() -> None:
    global _cache
    with _cache_lock:
        _cache = None


def verify_request(*, service_key: str, freshness_seconds: int, cache_entries: int, method: str, path: str,
                   headers: Mapping[str, str], body: bytes, now: float | None = None) -> str:
    """Return the nonce of a request that is authentic, fresh and not seen before; raise IdentifyRefused otherwise."""
    if not service_key or freshness_seconds <= 0 or cache_entries <= 0:
        # Even with ALLOW_UNAUTHENTICATED: an unsigned identification answer must not exist.
        raise IdentifyRefused(503, "IDENTIFY_NOT_CONFIGURED",
                              "Identification needs a service key, a freshness window and a replay-cache size")
    timestamp = headers.get(TIMESTAMP_HEADER, "")
    nonce = headers.get(NONCE_HEADER, "")
    signature = headers.get(SIGNATURE_HEADER, "").lower()
    if not _TIMESTAMP.match(timestamp) or not _NONCE.match(nonce) or not _HEX64.match(signature):
        raise IdentifyRefused(401, "IDENTIFY_SIGNATURE_INVALID", "Signature headers are missing or malformed")
    expected = sign_request(service_key, method, path, timestamp, nonce, body)
    if not hmac.compare_digest(expected.encode(), signature.encode()):
        raise IdentifyRefused(401, "IDENTIFY_SIGNATURE_INVALID", "The request signature is not valid")
    current = time.time() if now is None else now
    if abs(current - int(timestamp)) > freshness_seconds:
        raise IdentifyRefused(401, "IDENTIFY_STALE_REQUEST", "The request is outside the accepted time window")
    # Only a request that is authentic and fresh may occupy a cache slot.
    get_nonce_cache(cache_entries, freshness_seconds).claim(nonce)
    return nonce
