"""Writes SYNTHETIC test images for the live liveness check: fictitious PAN card sides and cartoon faces.
No real person, no biometric sample. Usage: python scripts/make_liveness_samples.py <output-dir>"""
from __future__ import annotations

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from tests.fixtures.synthetic_cards import card_bytes  # noqa: E402
from tests.fixtures.synthetic_faces import face_jpeg  # noqa: E402


def main(out: Path) -> None:
    out.mkdir(parents=True, exist_ok=True)
    (out / "card_front.jpg").write_bytes(card_bytes("AADHAAR", "FRONT"))
    (out / "card_back.jpg").write_bytes(card_bytes("AADHAAR", "BACK"))
    (out / "face_noface.jpg").write_bytes(face_jpeg(scale=0.01))
    # Cartoon head turned toward image-right = "subject's left" in the engine's convention.
    for name, kw in {"centre": {}, "closed": {"eyes_closed": True}, "left": {"yaw": 1.1}, "right": {"yaw": -1.2}}.items():
        (out / f"face_{name}.jpg").write_bytes(face_jpeg(scale=0.85, **kw))
    print(f"wrote samples to {out}")


if __name__ == "__main__":
    main(Path(sys.argv[1]))
