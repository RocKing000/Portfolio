"""QR decode rate on the corpus (decode-only; the synthetic payload is compared in memory, never written to a report)."""
from __future__ import annotations

import json
import sys
from collections import defaultdict
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from modules.qr_barcode.provider import _decode_qr  # noqa: E402


def main() -> None:
    data = ROOT / "datasets"
    splits = sys.argv[1:] or ["validation", "test"]
    stats = defaultdict(lambda: [0, 0, 0])  # decoded-correct, decoded-wrong, total
    for s in splits:
        for m in json.loads((data / s / "manifest.json").read_text(encoding="utf-8")):
            ann = json.loads((data / m["dir"] / "annotation.json").read_text(encoding="utf-8"))
            for side in ann["sides"]:
                for q in side["qr"]:
                    img = cv2.imdecode(np.fromfile(str(data / m["dir"] / side["file"]), np.uint8), cv2.IMREAD_COLOR)
                    got = _decode_qr(img)
                    k = (ann["layoutFamily"], ann["qualityClass"])
                    stats[k][2] += 1
                    if got == q["payload"]:
                        stats[k][0] += 1
                    elif got is not None:
                        stats[k][1] += 1
    print("| family | quality | decoded correctly | decoded wrongly | images with QR |\n|---|---|---|---|---|")
    tot = [0, 0, 0]
    for k in sorted(stats):
        a = stats[k]
        print(f"| {k[0]} | {k[1]} | {a[0]} | {a[1]} | {a[2]} |")
        tot = [x + y for x, y in zip(tot, a)]
    print(f"| all | all | {tot[0]} | {tot[1]} | {tot[2]} |")


if __name__ == "__main__":
    main()
