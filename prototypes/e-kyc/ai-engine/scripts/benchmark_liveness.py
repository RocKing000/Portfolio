"""Bounded liveness benchmark on SYNTHETIC cartoon frames (no biometric data).

Measures: detector load time, first and subsequent per-frame inference, working-set memory of the benchmark process, and
request latency of the running service at several concurrency levels. Results depend heavily on this (shared, loaded)
machine: always quote them with the load figures captured alongside. No GPU is assumed or used. Standard library only.

  python scripts/benchmark_liveness.py --url http://127.0.0.1:8000 --out result.json
"""
from __future__ import annotations

import argparse
import base64
import ctypes
import json
import os
import statistics
import sys
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from modules.liveness.engine import FaceEngine, decode_frame  # noqa: E402
from tests.fixtures.synthetic_faces import face_jpeg  # noqa: E402


def rss_mb() -> float:
    """Working set of this process (Windows) via kernel32; no extra dependency."""
    class PMC(ctypes.Structure):
        _fields_ = [("cb", ctypes.c_ulong), ("PageFaultCount", ctypes.c_ulong), ("PeakWorkingSetSize", ctypes.c_size_t),
                    ("WorkingSetSize", ctypes.c_size_t), ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                    ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                    ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]
    pmc = PMC()
    pmc.cb = ctypes.sizeof(PMC)
    kernel32 = ctypes.windll.kernel32
    kernel32.GetCurrentProcess.restype = ctypes.c_void_p
    kernel32.K32GetProcessMemoryInfo.argtypes = [ctypes.c_void_p, ctypes.POINTER(PMC), ctypes.c_ulong]
    kernel32.K32GetProcessMemoryInfo(kernel32.GetCurrentProcess(), ctypes.byref(pmc), pmc.cb)
    return round(pmc.WorkingSetSize / 2**20, 1)


def http(url: str, body: dict | None = None) -> dict:
    headers = {"Content-Type": "application/json"}
    if key := os.environ.get("EKYC_SERVICE_KEY"):
        headers["X-EKYC-Service-Key"] = key
    req = urllib.request.Request(url, data=None if body is None else json.dumps(body).encode(), headers=headers)
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.loads(r.read())


def pct(v: list[float], p: float) -> float:
    s = sorted(v)
    return round(s[min(len(s) - 1, max(0, int(p * len(s) + 0.9999) - 1))], 1)


def summary(v: list[float]) -> dict:
    return {"n": len(v), "avgMs": round(statistics.mean(v), 1), "p50Ms": pct(v, 0.5), "p95Ms": pct(v, 0.95), "maxMs": round(max(v), 1)}


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", default="http://127.0.0.1:8000")
    ap.add_argument("--out", default="liveness-benchmark.json")
    ap.add_argument("--frames", type=int, default=6)
    ap.add_argument("--requests", type=int, default=12)
    a = ap.parse_args()

    out: dict = {"machine": {"logicalCpus": os.cpu_count(), "gpu": "none assumed or used"}}

    rss0 = rss_mb()
    t0 = time.perf_counter()
    eng = FaceEngine()
    eng._load()
    load_ms = (time.perf_counter() - t0) * 1000
    img = decode_frame(face_jpeg())
    t1 = time.perf_counter()
    eng.analyse(img)
    first_ms = (time.perf_counter() - t1) * 1000
    times = []
    for i in range(60):
        im = decode_frame(face_jpeg(yaw=((i % 5) - 2) * 0.4))
        s = time.perf_counter()
        eng.analyse(im)
        times.append((time.perf_counter() - s) * 1000)
    out["inProcess"] = {"detectorLoadMs": round(load_ms, 1), "firstInferenceMs": round(first_ms, 1), "perFrame": summary(times),
                        "benchmarkProcessWorkingSetMbBefore": rss0, "benchmarkProcessWorkingSetMbAfter": rss_mb()}

    frames = [{"contentBase64": base64.b64encode(face_jpeg(yaw=y)).decode(), "contentType": "image/jpeg"} for y in (0, 0, 0.8, 0.8, -1.2, -1.2)][: a.frames]
    body = {"requestId": "bench", "frames": frames, "expectedChallenge": ["TURN_LEFT", "TURN_RIGHT"]}
    health = http(f"{a.url}/health")
    out["service"] = {"detectorReady": health["liveness"]["detector"]["ready"], "padAvailable": health["liveness"]["pad"]["available"]}

    def call(_: int) -> float:
        s = time.perf_counter()
        http(f"{a.url}/api/v1/liveness/assess", body)
        return (time.perf_counter() - s) * 1000

    call(0)  # warm-up
    out["requests"] = {}
    for conc in (1, 2, 4):
        wall = time.perf_counter()
        with ThreadPoolExecutor(max_workers=conc) as ex:
            lat = list(ex.map(call, range(a.requests)))
        elapsed = time.perf_counter() - wall
        out["requests"][f"concurrency{conc}"] = {**summary(lat), "framesPerRequest": len(frames), "wallSeconds": round(elapsed, 2),
                                                 "requestsPerSecond": round(a.requests / elapsed, 2)}
    Path(a.out).write_text(json.dumps(out, indent=2))
    print(json.dumps(out, indent=2))


if __name__ == "__main__":
    main()
