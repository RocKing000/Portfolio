"""MRZ builder for test fixtures (ICAO 9303 TD3, check digits computed)."""
from modules.ocr.synthetic import _mrz_td3


def td3(surname: str, given: str, number: str, dob: str, sex: str, expiry: str) -> tuple[str, str]:
    return _mrz_td3(surname, given, number, dob, sex, expiry)
