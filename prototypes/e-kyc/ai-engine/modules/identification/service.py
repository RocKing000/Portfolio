"""Run one identify/1 request: check the evidence, read the text, decide, and authenticate the answer.

Protocol failures (bad hash, wrong size, rule-set mismatch, unreadable image) are HTTP errors, never identification outcomes:
they say nothing about the document. The only technical result carried in the body is UNAVAILABLE for a simulated engine.
"""
from __future__ import annotations

import base64
import binascii
import hashlib
from typing import Optional

from app.core.config import Settings
from app.schemas.identification import (
    CONTRACT_VERSION, Echo, IdentifyRequest, IdentifyResponse, Outcome, PolicyInfo, Versions,
)
from modules.identification.decision import POLICY_VERSION, RULE_SET_VERSION, THRESHOLD_SOURCE, Decision, decide
from modules.identification.security import IdentifyRefused, response_mac
from modules.image_preprocessing.preprocess import ImageRejected, PreprocessOptions, preprocess
from modules.ocr.service import OcrService

PROVIDER = "ocr-identify"


def check_request(req: IdentifyRequest, max_bytes: int) -> bytes:
    """Decode the image and prove it is the evidence the request names."""
    if req.binding.expected_rule_set_version not in (None, RULE_SET_VERSION):
        raise IdentifyRefused(409, "RULESET_MISMATCH", "The identification rule set differs from the one the caller expects")
    try:
        raw = base64.b64decode(req.image.content_base64, validate=True)
    except (binascii.Error, ValueError) as exc:
        raise ImageRejected("INVALID_BASE64", "Image is not valid base64") from exc
    if len(raw) != req.evidence.size_bytes:
        raise IdentifyRefused(422, "EVIDENCE_SIZE_MISMATCH", "The image size differs from the evidence record")
    if hashlib.sha256(raw).hexdigest() != req.evidence.sha256.lower():
        raise IdentifyRefused(422, "EVIDENCE_HASH_MISMATCH", "The image does not match the evidence hash")
    if len(raw) > max_bytes:
        raise ImageRejected("IMAGE_TOO_LARGE", "Image exceeds the size limit")
    return raw


def read_texts(raw: bytes, ocr: OcrService, max_bytes: int) -> Optional[list[str]]:
    """Recognised lines, [] for an image too dark to read, None when the engine is simulated (nothing real was read)."""
    opts = PreprocessOptions(max_bytes=max_bytes)
    if ocr.engine.is_mock:  # synthetic text is derived from the request, so it can never be an identification
        preprocess(raw, opts)
        return None
    try:
        image = preprocess(raw, opts).image
    except ImageRejected as exc:
        if exc.code != "IMAGE_TOO_DARK":
            raise
        return []
    return [line.text for line in ocr.engine.recognise(image, side="FRONT").lines]


def identify(req: IdentifyRequest, raw: bytes, ocr: OcrService, settings: Settings, nonce: str) -> IdentifyResponse:
    """Runs on an OCR worker thread (see the route)."""
    texts = read_texts(raw, ocr, settings.max_image_bytes)
    if texts is None:
        decision = Decision(Outcome.UNAVAILABLE, warnings=["OCR_ENGINE_SIMULATED"])
        simulated = True
    else:
        expected = req.expected_for_additional_page
        decision = decide(texts, catalogue=ocr.catalogue, permitted_roles=req.permitted_roles,
                          operation=req.operation, expected=expected)
        simulated = False
    response = IdentifyResponse(
        contract_version=CONTRACT_VERSION, request_id=req.request_id, request_nonce=nonce,
        evidence_sha256=req.evidence.sha256.lower(), outcome=decision.outcome,
        document_type=decision.document_type, page_role=decision.page_role,
        type_basis=decision.type_basis, role_basis=decision.role_basis, confidence=decision.confidence,
        scores=decision.scores,
        versions=Versions(catalogue=ocr.catalogue.version, registry=ocr.catalogue.registry_version,
                          rule_set=RULE_SET_VERSION, provider=f"{PROVIDER}/{ocr.engine.name}/{ocr.engine.version}",
                          policy=PolicyInfo(version=POLICY_VERSION, calibrated=False, threshold_source=THRESHOLD_SOURCE)),
        echo=Echo(snapshot_hash=req.binding.snapshot_hash, route_catalogue_version=req.binding.route_catalogue_version,
                  route_catalogue_hash=req.binding.route_catalogue_hash, policy_version=req.binding.policy_version,
                  candidate_types=list(req.candidate_types)),
        warnings=decision.warnings, is_simulated=simulated)
    unsigned = response.model_dump(by_alias=True, mode="json", exclude={"response_mac"})
    return response.model_copy(update={"response_mac": response_mac(settings.service_key, unsigned)})
