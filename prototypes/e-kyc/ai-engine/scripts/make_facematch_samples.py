"""Writes SYNTHETIC test images for the live face-match check: a fictitious passport data page with a cartoon portrait in the
photo placeholder, the same page without a portrait, a passport back page and a cartoon selfie.
No real person, no biometric sample. Usage: python scripts/make_facematch_samples.py <output-dir>"""
from __future__ import annotations

import io
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from PIL import Image  # noqa: E402

from tests.fixtures.synthetic_cards import card_bytes  # noqa: E402
from tests.fixtures.synthetic_faces import draw_face, face_jpeg  # noqa: E402

PHOTO_BOX = (200, 190, 221, 265)  # x, y, w, h of the placeholder rectangle drawn by the synthetic passport fixture


def with_portrait(raw: bytes) -> bytes:
    img = Image.open(io.BytesIO(raw)).convert("RGB")
    x, y, w, h = PHOTO_BOX
    img.paste(draw_face(w, h), (x, y))
    out = io.BytesIO()
    img.save(out, "JPEG", quality=92)
    return out.getvalue()


def main(out: Path) -> None:
    out.mkdir(parents=True, exist_ok=True)
    front = card_bytes("PASSPORT", "FRONT")
    (out / "passport_front.jpg").write_bytes(with_portrait(front))
    (out / "passport_front_noportrait.jpg").write_bytes(front)
    (out / "passport_back.jpg").write_bytes(card_bytes("PASSPORT", "BACK"))
    (out / "selfie.jpg").write_bytes(face_jpeg())
    (out / "selfie_noface.jpg").write_bytes(face_jpeg(scale=0.01))
    print(f"wrote samples to {out}")


if __name__ == "__main__":
    main(Path(sys.argv[1]))
