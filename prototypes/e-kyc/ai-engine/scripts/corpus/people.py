"""Fictitious people for the synthetic corpus. Nothing here is a real person or a real identifier.

Surnames are invented (they end in clearly artificial stems) and every image carries a SPECIMEN mark.
Identifiers use reserved-looking synthetic prefixes (ZZZ...) and are not issued numbers; Aadhaar numbers are
never generated in full (masked forms show four arbitrary digits only).
"""
from __future__ import annotations

import random
from datetime import date, timedelta

from modules.ocr.synthetic import _mrz_td3

# (English, Devanagari)
GIVEN_F = [("MEERA", "मीरा"), ("KAVITA", "कविता"), ("SUNITA", "सुनीता"), ("ANITA", "अनीता"), ("POOJA", "पूजा"), ("LATA", "लता")]
GIVEN_M = [("ARUN", "अरुण"), ("RAJESH", "राजेश"), ("VIKRAM", "विक्रम"), ("SURESH", "सुरेश"), ("MOHAN", "मोहन"), ("DEEPAK", "दीपक")]
SURNAMES = [("NAMUNA", "नमूना"), ("DEMOWALA", "डेमोवाला"), ("TESTKAR", "टेस्टकर"), ("JANCHWAL", "जाँचवाल"),
            ("MISALPUR", "मिसालपुर"), ("PRATIKRAO", "प्रतीकराव")]
CITIES = [("TESTCITY", "MAHARASHTRA", "400001"), ("DEMOPUR", "KARNATAKA", "560001"), ("NAMUNANAGAR", "GUJARAT", "380001"),
          ("SAMPLEGANJ", "UTTAR PRADESH", "226001"), ("MISALGAON", "TAMIL NADU", "600001")]
STATE_CODES = ["MH", "KA", "GJ", "UP", "TN", "DL", "RJ", "WB"]


def _d(rng: random.Random, y0: int, y1: int) -> date:
    return date(rng.randint(y0, y1), rng.randint(1, 12), rng.randint(1, 28))


def make_person(seed: int) -> dict:
    rng = random.Random(seed)
    female = rng.random() < 0.5
    given = rng.choice(GIVEN_F if female else GIVEN_M)
    sur = rng.choice(SURNAMES)
    rel_given = rng.choice(GIVEN_M)
    city, state, pin = rng.choice(CITIES)
    dob = _d(rng, 1955, 2004)
    issue = _d(rng, 2018, 2025)
    expiry = date(issue.year + 10, issue.month, issue.day) - timedelta(days=1)
    nt_valid = date(2041 + rng.randint(0, 20), dob.month, min(dob.day, 28))  # DL validity up to age 50 (NT), fictitious
    tr_valid = issue.replace(year=issue.year + 3) if rng.random() < 0.5 else None  # TR validity is blank when not applicable
    p = {
        "seed": seed, "female": female,
        "given": given[0], "given_hi": given[1], "surname": sur[0], "surname_hi": sur[1],
        "rel_given": rel_given[0], "rel_given_hi": rel_given[1],
        "gender": "FEMALE" if female else "MALE", "sex": "F" if female else "M",
        "dob": dob, "age": 2026 - dob.year, "issue": issue, "expiry": expiry, "nt_valid": nt_valid, "tr_valid": tr_valid,
        "city": city, "state": state, "pin": pin,
        "house": f"{rng.randint(1, 99)} DEMO STREET", "area": f"{rng.choice(['SAMPLE', 'TEST', 'MISAL'])} NAGAR",
        "blood": rng.choice(["A+", "B+", "O+", "AB+"]),
        "last4": f"{rng.randint(0, 9999):04d}",
        "pan": f"ZZZP{sur[0][0]}{rng.randint(1000, 9999)}{chr(65 + rng.randint(0, 25))}",
        "passport": f"Z{rng.randint(1000000, 9999999)}",
        "dl": f"{rng.choice(STATE_CODES)}{rng.randint(1, 60):02d}{issue.year}9{rng.randint(100000, 999999)}",
        "epic": f"ZZZ{rng.randint(1000000, 9999999)}",
        "rto": f"RTO {city}",
    }
    p["name"] = f"{p['given']} {p['surname']}"
    p["name_hi"] = f"{p['given_hi']} {p['surname_hi']}"
    p["relative"] = f"{p['rel_given']} {p['surname']}"
    p["relative_hi"] = f"{p['rel_given_hi']} {p['surname_hi']}"
    p["address"] = f"{p['house']}, {p['area']}, {city}, {state} {pin}"
    p["mrz"] = _mrz_td3(p["surname"], p["given"], p["passport"], dob.strftime("%y%m%d"), p["sex"], expiry.strftime("%y%m%d"))
    return p


def ddmmyyyy(d: date) -> str:
    return d.strftime("%d/%m/%Y")
