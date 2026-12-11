# Start the stack with Liveness__Enabled=false and FaceMatch__Enabled=false (both on by default): this script uses the
# plain selfie and expects a clean run to pass automatically.
"""OCR MVP demonstration against a running ISOLATED stack, using SYNTHETIC cards with fictitious data only.

Each scenario is a new session driven over HTTP (Angular dev-server proxy -> ASP.NET Core -> Python OCR -> SQL Server).
It makes reviewer decisions, which purge that session's images and unmasked text, so never point it at a stack that holds
real applicant data. It proves workflow behaviour on rendered text, not OCR accuracy on real documents.

    set EKYC_BASE_URL=http://localhost:4300
    set EKYC_ADMIN_USER=admin & set EKYC_ADMIN_PASSWORD=...
    ai-engine\\.venv\\Scripts\\python tests\\integration\\ocr_mvp_demo.py
"""
from __future__ import annotations

import io
import os
import re
import sys
from pathlib import Path

import httpx
from PIL import Image, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "ai-engine"))
from tests.fixtures import synthetic_cards as cards  # noqa: E402

BASE = os.environ["EKYC_BASE_URL"].rstrip("/")  # no default: this must be pointed at a stack deliberately
USER, PASSWORD = os.environ["EKYC_ADMIN_USER"], os.environ["EKYC_ADMIN_PASSWORD"]


def card(doc_type: str, side: str = "FRONT", *, drop=(), replace=None, add=(), mrz: bool = True) -> bytes:
    """A synthetic card with some printed items removed, changed or added."""
    colour, items, mono = cards.layout(doc_type, side)
    items = [((replace or {}).get(t, t), x, y, s) for t, x, y, s in items if t not in drop] + list(add)
    image = Image.new("RGB", (cards.CARD_W, cards.CARD_H), colour)
    draw = ImageDraw.Draw(image)
    for text, x, y, size in items:
        draw.text((x, y), text, fill=(20, 20, 30), font=cards._font(size))
    for text, x, y, size in mono if mrz else []:
        draw.text((x, y), text, fill=(10, 10, 10), font=cards._font(size, mono=True))
    out = io.BytesIO()
    cards._place(image).save(out, "JPEG", quality=90)
    return out.getvalue()


def selfie() -> bytes:
    image = Image.new("RGB", (960, 600), (225, 228, 235))
    draw = ImageDraw.Draw(image)
    draw.rectangle([60, 60, 900, 540], outline=(20, 50, 120), width=6)
    draw.ellipse([120, 160, 340, 420], fill=(150, 120, 100))
    for i in range(6):
        draw.rectangle([380, 170 + i * 50, 800 - i * 30, 190 + i * 50], fill=(30, 30, 60))
    out = io.BytesIO()
    image.save(out, "JPEG", quality=88)
    return out.getvalue()


DOB_VIZ = ("Date of Birth", "14/08/1990")
PAN = card("PAN")
FRONT, BACK = card("PASSPORT"), card("PASSPORT", "BACK")

# name -> (front, back, expected case status, expected {field: (status, reconciliation or None)}, review reason, note)
SCENARIOS = {
    "PAN readable": (PAN, PAN, "COMPLETED", {"panNumber": ("USABLE", None), "dateOfBirth": ("USABLE", None)}, None, None),
    "PAN date of birth not printed": (card("PAN", drop=DOB_VIZ), card("PAN", drop=DOB_VIZ), "MANUAL_REVIEW",
                                      {"dateOfBirth": ("UNAVAILABLE", None)}, "DATEOFBIRTH", None),
    "Aadhaar readable (English)": (card("AADHAAR"), card("AADHAAR", "BACK"), "COMPLETED",
                                   {"aadhaarNumber": ("USABLE", None)}, None, None),
    "Aadhaar date of birth not printed": (card("AADHAAR", drop=("DOB: 14/08/1990",)), card("AADHAAR", "BACK"), "MANUAL_REVIEW",
                                          {"dateOfBirth": ("UNAVAILABLE", None)}, "DATEOFBIRTH", None),
    "Passport both pages, sources agree": (FRONT, BACK, "COMPLETED",
                                           {"passportNumber": ("USABLE", "AGREEMENT"), "dateOfBirth": ("USABLE", "AGREEMENT"),
                                            "address": ("USABLE", None)}, None, None),
    "Passport without MRZ (printed zone only)": (card("PASSPORT", mrz=False), BACK, None,
                                                 {"passportNumber": ("USABLE", "SINGLE_SOURCE_VIZ"),
                                                  "dateOfBirth": ("USABLE", "SINGLE_SOURCE_VIZ")}, None, None),
    "Passport birth date in MRZ only": (card("PASSPORT", drop=DOB_VIZ), BACK, None,
                                        {"dateOfBirth": ("USABLE", "SINGLE_SOURCE_MRZ")}, None, None),
    "Passport printed zone and MRZ differ": (card("PASSPORT", replace={"14/08/1990": "15/08/1990"}), BACK, "MANUAL_REVIEW",
                                             {"dateOfBirth": ("AMBIGUOUS", "CONFLICT")}, "DATEOFBIRTH_VIZ_MRZ_CONFLICT", None),
    "Passport birth date in neither source": (card("PASSPORT", drop=DOB_VIZ, mrz=False), BACK, "MANUAL_REVIEW",
                                              {"dateOfBirth": ("UNAVAILABLE", None)}, "DATEOFBIRTH", None),
    "Passport optional spouse name not printed": (FRONT, card("PASSPORT", "BACK", drop=("Name of Spouse", "SAMPLE SPOUSE")),
                                                  "COMPLETED", {"spouseName": ("UNAVAILABLE", None)}, None, "SPOUSENAME"),
}
FULL_IDS = ("ABCPD1234E", "234567890124", "T9876543", "N1234567", "MU1234567890123")


def compact(text: str) -> str:
    return re.sub(r"[\s\-/.]", "", text).upper()


def run(client: httpx.Client, admin: dict, name: str, case: tuple, decide: str | None) -> list[str]:
    front, back, case_status, expected, reason, note = case
    session = client.post("/api/kyc/sessions").json()
    sid, h = session["session"]["id"], {"X-KYC-Session-Token": session["accessToken"]}
    client.post(f"/api/kyc/sessions/{sid}/start", headers=h, json={}).raise_for_status()
    for kind, content in (("DOCUMENT_FRONT", front), ("DOCUMENT_BACK", back), ("SELFIE", selfie())):
        r = client.post(f"/api/kyc/sessions/{sid}/capture", headers=h, data={"captureType": kind},
                        files={"file": (f"{kind}.jpg", content, "image/jpeg")})
        assert r.status_code == 200, f"{kind}: {r.status_code} {r.text}"
    state = r.json()
    ocr = client.get(f"/api/admin/sessions/{sid}/ocr", headers=admin).json()[0]
    problems = []
    if case_status and state["status"] != case_status:
        problems.append(f"case status {state['status']}, expected {case_status} ({ocr['reviewReasons']})")
    fields = {f["name"]: f for f in ocr["fields"]}
    for field, (status, reconciliation) in expected.items():
        f = fields.get(field, {})
        if f.get("status") != status or (reconciliation and f.get("reconciliation") != reconciliation):
            problems.append(f"{field}: {f.get('status')}/{f.get('reconciliation')}, expected {status}/{reconciliation}")
    if reason and not any(reason in r for r in ocr["reviewReasons"]):
        problems.append(f"review reason {reason} missing: {ocr['reviewReasons']}")
    if note and not any(note in n for n in ocr["fieldNotes"] or []):
        problems.append(f"field note {note} missing: {ocr['fieldNotes']}")

    text_url = f"/api/admin/sessions/{sid}/ocr/{ocr['id']}/text"
    bodies = [client.get(url, headers=admin).text for url in (f"/api/admin/sessions/{sid}", f"/api/admin/sessions/{sid}/ocr", text_url)]
    bodies += [client.get(f"/api/kyc/sessions/{sid}/ocr", headers=h).text]
    leaked = [i for i in FULL_IDS if any(i in compact(b) for b in bodies)]
    if leaked:
        problems.append(f"unmasked identifier in an ordinary response ({len(leaked)})")
    if not client.get(text_url, headers=admin).json()["pages"]:
        problems.append("no full text")

    if decide and state["status"] == "MANUAL_REVIEW":
        url = f"/api/reviews/{sid}/actions"
        if client.post(url, headers=admin, json={"action": decide, "comment": ""}).status_code != 400:
            problems.append("a decision without a comment was not refused")
        client.post(url, headers=admin, json={"action": decide, "comment": f"Synthetic demo: {decide.lower()}"}).raise_for_status()
        after = client.get(f"/api/admin/sessions/{sid}/ocr", headers=admin).json()[0]
        if [(f["name"], f["status"], f["value"]) for f in after["fields"]] != [(f["name"], f["status"], f["value"]) for f in ocr["fields"]]:
            problems.append("the decision changed OCR readings")
        detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
        if not all(e["deletedAt"] for e in detail["evidence"]) or after["canUnmaskText"]:
            problems.append("images or unmasked text not purged after the final decision")
        print(f"      decided {decide}: readings unchanged, images and unmasked text purged")
    elif state["status"] == "MANUAL_REVIEW" and not after_pending_ok(client, admin, sid, ocr):
        problems.append("pending case lost its images or unmasked text")
    print(f"      case {state['status']}; review reasons {ocr['reviewReasons']}; notes {ocr['fieldNotes']}; reference {state['reference']}")
    return problems


def after_pending_ok(client: httpx.Client, admin: dict, sid: str, ocr: dict) -> bool:
    detail = client.get(f"/api/admin/sessions/{sid}", headers=admin).json()
    return ocr["canUnmaskText"] and all(e["deletedAt"] is None for e in detail["evidence"])


def main() -> int:
    failed = 0
    with httpx.Client(base_url=BASE, timeout=120) as client:
        login = client.post("/api/auth/login", json={"userName": USER, "password": PASSWORD})
        login.raise_for_status()
        admin = {"Authorization": f"Bearer {login.json()['accessToken']}"}
        # Alternate approve and reject on review cases; leave the last one pending to show retention.
        decisions = iter(["APPROVE", "REJECT", "APPROVE", None])
        for name, case in SCENARIOS.items():
            print(f"  {name}")
            problems = run(client, admin, name, case, next(decisions, None) if case[2] == "MANUAL_REVIEW" else None)
            failed += bool(problems)
            for p in problems:
                print(f"      FAIL {p}")
    print(f"\n{len(SCENARIOS) - failed}/{len(SCENARIOS)} synthetic scenarios behaved as expected")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
