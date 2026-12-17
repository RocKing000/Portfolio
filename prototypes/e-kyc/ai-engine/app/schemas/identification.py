"""Internal document-identification contract ``identify/1`` (hand-written; not part of the generated programme contracts).

The caller is the .NET service. Everything that decides what may be accepted (candidate types, permitted roles, page-order
policy, the expected page) is derived there from the immutable workflow snapshot and the route catalogue and arrives here
as data. There is deliberately no field for an applicant-supplied type, role or hint, and unknown fields are refused.

Two kinds of result are kept apart:

* a completed identification: an ``outcome`` in :class:`Outcome` (the answer may be "I cannot tell");
* a technical failure: ``UNAVAILABLE`` in the body, or an HTTP error (not ready, timeout, refused request). A technical
  failure is never an identification result and never creates a route.
"""
from __future__ import annotations

import uuid
from enum import Enum
from typing import Literal, Optional

from pydantic import BaseModel, ConfigDict, Field, field_validator, model_validator
from pydantic.alias_generators import to_camel

CONTRACT_VERSION = "identify/1"
HEX64 = r"^[0-9a-fA-F]{64}$"
ROLES = ("FRONT", "BACK", "INFO_PAGE", "ADDRESS_PAGE")


class IdentifyModel(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, populate_by_name=True, extra="forbid", frozen=True)


class Operation(str, Enum):
    INTAKE = "INTAKE"
    ADDITIONAL_PAGE = "ADDITIONAL_PAGE"
    REPLACEMENT = "REPLACEMENT"


class PageOrderPolicy(str, Enum):
    PRIMARY_FIRST = "PRIMARY_FIRST"
    ANY_ORDER = "ANY_ORDER"  # accepted by the schema so that it can be refused by name: it is not evaluated or approved


class Outcome(str, Enum):
    IDENTIFIED = "IDENTIFIED"
    UNSUPPORTED_DOCUMENT = "UNSUPPORTED_DOCUMENT"            # the text matches no catalogue document
    NOT_ACCEPTED_BY_WORKFLOW = "NOT_ACCEPTED_BY_WORKFLOW"    # a known document type the workflow does not accept
    UNCERTAIN_TYPE = "UNCERTAIN_TYPE"                        # tie, near tie, low confidence or no readable text
    UNCERTAIN_ROLE = "UNCERTAIN_ROLE"                        # the type is known but the page cannot be told
    ROLE_NOT_IN_ROUTE = "ROLE_NOT_IN_ROUTE"                  # the page found is not one the route permits
    PRIMARY_PAGE_REQUIRED = "PRIMARY_PAGE_REQUIRED"          # a valid non-primary page offered first (PRIMARY_FIRST)
    PAGE_TYPE_MISMATCH = "PAGE_TYPE_MISMATCH"                # additional page of another document type
    PAGE_ROLE_MISMATCH = "PAGE_ROLE_MISMATCH"                # additional page that is not the page asked for
    UNAVAILABLE = "UNAVAILABLE"                              # technical: nothing could be read (simulated engine)


class EvidenceRef(IdentifyModel):
    evidence_id: str
    sha256: str = Field(pattern=HEX64)
    content_type: str = Field(min_length=1, max_length=64)
    size_bytes: int = Field(ge=1)

    @field_validator("evidence_id")
    @classmethod
    def _guid(cls, v: str) -> str:
        return str(uuid.UUID(v))


class ImagePayload(IdentifyModel):
    content_base64: str = Field(min_length=4)


class ExpectedPage(IdentifyModel):
    document_type: str = Field(min_length=2, max_length=32)
    role: str


class Binding(IdentifyModel):
    snapshot_hash: str = Field(pattern=HEX64)
    route_catalogue_version: str = Field(min_length=1, max_length=64)
    route_catalogue_hash: str = Field(pattern=HEX64)
    policy_version: str = Field(min_length=1, max_length=64)
    expected_rule_set_version: Optional[str] = Field(default=None, max_length=64)


class IdentifyRequest(IdentifyModel):
    contract_version: Literal["identify/1"]
    request_id: str
    operation: Operation
    evidence: EvidenceRef
    image: ImagePayload
    candidate_types: list[str] = Field(min_length=1, max_length=8)
    # type -> roles, the primary page first. Derived by .NET from the snapshot route table.
    permitted_roles: dict[str, list[str]]
    page_order_policy: PageOrderPolicy
    expected_for_additional_page: Optional[ExpectedPage] = None
    binding: Binding

    @field_validator("request_id")
    @classmethod
    def _request_guid(cls, v: str) -> str:
        return str(uuid.UUID(v))

    @model_validator(mode="after")
    def _consistent(self) -> "IdentifyRequest":
        types = self.candidate_types
        if len(set(types)) != len(types):
            raise ValueError("candidateTypes must be unique")
        if set(self.permitted_roles) != set(types):
            raise ValueError("permittedRoles must list exactly the candidate types")
        for roles in self.permitted_roles.values():
            if not roles or len(set(roles)) != len(roles) or any(r not in ROLES for r in roles):
                raise ValueError("permittedRoles must hold unique, known roles per type")
        expected = self.expected_for_additional_page
        if (self.operation is Operation.ADDITIONAL_PAGE) != (expected is not None):
            raise ValueError("expectedForAdditionalPage is required for, and only for, ADDITIONAL_PAGE")
        if expected is not None and expected.role not in self.permitted_roles.get(expected.document_type, []):
            raise ValueError("expectedForAdditionalPage must name a permitted page of a candidate type")
        return self


class PolicyInfo(IdentifyModel):
    version: str
    calibrated: bool
    threshold_source: str


class Versions(IdentifyModel):
    catalogue: str
    registry: str
    rule_set: str
    provider: str
    policy: PolicyInfo


class Echo(IdentifyModel):
    snapshot_hash: str
    route_catalogue_version: str
    route_catalogue_hash: str
    policy_version: str
    candidate_types: list[str]


class IdentifyResponse(IdentifyModel):
    contract_version: Literal["identify/1"] = CONTRACT_VERSION
    request_id: str
    request_nonce: str
    evidence_sha256: str
    outcome: Outcome
    document_type: Optional[str] = None
    page_role: Optional[str] = None
    type_basis: Optional[str] = None          # CLASSIFIER | PAGE_RULE
    role_basis: Optional[str] = None          # PAGE_RULE | IMPLIED_SINGLE_PAGE_ROUTE
    confidence: Optional[float] = None
    scores: dict[str, float] = Field(default_factory=dict)
    versions: Versions
    echo: Echo
    warnings: list[str] = Field(default_factory=list)
    is_simulated: bool = False
    # HMAC-SHA256 under a key derived from the service key; see modules/identification/security.py. The only field that
    # authenticates the response.
    response_mac: Optional[str] = None
