"""Bounded passport-portrait / selfie measurement benchmark on SYNTHETIC images (no biometric data).

Measures: portrait localisation (rectification + up to four orientations + YuNet), selfie detection, whole-request latency of the
running service at several concurrency levels, and the working set of this process. NOT measured, because no embedding model
exists: model load, first inference, embedding time and comparison time (reported as "not applicable").
Results depend heavily on this (shared, loaded) machine: always quote them with the load figures captured alongside. CPU only.

  python scripts/benchmark_facematch.py --url http://127.0.0.1:8000 --out result.json
"""
from __future__ import annotations

import argparse
import base64
import json
import os
import statistics
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from scripts.benchmark_liveness import http, rss_mb, summary  # noqa: E402
from modules.face_match.portrait import locate_portrait  # noqa: E402
from modules.liveness.engine import FaceEngine, decode_frame, get_engine  # noqa: E402
from scripts.make_facematch_samples import with_portrait  # noqa: E402
from tests.fixtures.synthetic_cards import card_bytes  # noqa: E402
from tests.fixtures.synthetic_faces import face_jpeg  # noqa: E402


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", default="http://127.0.0.1:8000")
    ap.add_argument("--out", default="facematch-benchmark.json")
    ap.add_argument("--requests", type=int, default=12)
    a = ap.parse_args()

    out: dict = {"machine": {"logicalCpus": os.cpu_count(), "gpu": "none assumed or used"},
                 "notApplicableWithoutAModel": ["modelLoadMs", "firstInferenceMs", "embeddingMs", "comparisonMs"]}
    front = with_portrait(card_bytes("PASSPORT", "FRONT"))
    rotated = None
    selfie = face_jpeg()

    rss0 = rss_mb()
    t0 = time.perf_counter()
    FaceEngine()._load()
    out["inProcess"] = {"detectorLoadMs": round((time.perf_counter() - t0) * 1000, 1)}
    get_engine()._load()
    locate_portrait(front)  # warm-up
    times = []
    for _ in range(40):
        s = time.perf_counter()
        o = locate_portrait(front)
        times.append((time.perf_counter() - s) * 1000)
    assert o.portrait_found
    out["inProcess"]["portraitExtraction"] = summary(times)
    t = []
    eng = get_engine()
    for _ in range(40):
        im = decode_frame(selfie)
        s = time.perf_counter()
        eng.analyse(im)
        t.append((time.perf_counter() - s) * 1000)
    out["inProcess"]["selfieDetection"] = summary(t)
    from PIL import Image
    import io
    buf = io.BytesIO()
    Image.open(io.BytesIO(front)).rotate(90, expand=True).save(buf, "JPEG", quality=92)
    rotated = buf.getvalue()
    t = []
    for _ in range(20):
        s = time.perf_counter()
        locate_portrait(rotated)
        t.append((time.perf_counter() - s) * 1000)
    out["inProcess"]["portraitExtractionRotated90"] = summary(t)
    out["inProcess"]["workingSetMbBefore"], out["inProcess"]["workingSetMbAfter"] = rss0, rss_mb()

    body = {"requestId": "bench",
            "passportPages": [{"contentBase64": base64.b64encode(front).decode(), "contentType": "image/jpeg"},
                              {"contentBase64": base64.b64encode(card_bytes("PASSPORT", "BACK")).decode(), "contentType": "image/jpeg"}],
            "selfie": {"contentBase64": base64.b64encode(selfie).decode(), "contentType": "image/jpeg"}}
    health = http(f"{a.url}/health")
    out["service"] = {"detectorReady": health["faceMatch"]["detector"]["ready"], "embedder": health["faceMatch"]["embedder"]}

    def call(_: int) -> float:
        s = time.perf_counter()
        http(f"{a.url}/api/v1/facematch/assess", body)
        return (time.perf_counter() - s) * 1000

    call(0)
    out["requests"] = {}
    for conc in (1, 2, 4):
        wall = time.perf_counter()
        with ThreadPoolExecutor(max_workers=conc) as ex:
            lat = list(ex.map(call, range(a.requests)))
        elapsed = time.perf_counter() - wall
        out["requests"][f"concurrency{conc}"] = {**summary(lat), "pagesPerRequest": 2, "wallSeconds": round(elapsed, 2),
                                                 "requestsPerSecond": round(a.requests / elapsed, 2)}
    Path(a.out).write_text(json.dumps(out, indent=2))
    print(json.dumps(out, indent=2))


if __name__ == "__main__":
    main()
