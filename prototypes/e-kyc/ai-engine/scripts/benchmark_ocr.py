"""OCR performance and accuracy benchmark on the synthetic cards (fictitious data; nothing is written to disk).

    cd ai-engine
    .venv\\Scripts\\python -m scripts.benchmark_ocr [--repeat 3] [--variants clean,blur,...] [--json OUT.json]

Runs the real engine in-process (same code path as POST /api/v1/document/analyze, without HTTP) and prints, per
document type and variant: the decision, whether every expected field was read correctly, and the stage timings
(preprocessing, OCR, extraction, total) from the pipeline's own timers. Memory is the process working set (Windows)
or max RSS (elsewhere). Results depend heavily on the machine and its load: always report the load with them.
"""
from __future__ import annotations

import argparse
import json
import os
import statistics
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from modules.catalogue import load_catalogue  # noqa: E402
from modules.ocr.engines import RapidOcrEngine  # noqa: E402
from modules.ocr.pipeline import SideInput, analyse  # noqa: E402
from tests.fixtures.expected import EXPECTED, EXPECTED_BACK, normalise  # noqa: E402
from tests.fixtures.synthetic_cards import VARIANTS, card_bytes  # noqa: E402

TYPES = ("AADHAAR", "PAN", "PASSPORT", "DRIVING_LICENSE", "VOTER_ID")


def memory_mb() -> tuple[float, float]:
    """(current, peak) working set in MiB."""
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes

        class PMC(ctypes.Structure):
            _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                        ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                        ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                        ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                        ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]

        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.GetCurrentProcess.restype = wintypes.HANDLE
        k32.K32GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(PMC), wintypes.DWORD]
        k32.K32GetProcessMemoryInfo.restype = wintypes.BOOL
        pmc = PMC()
        pmc.cb = ctypes.sizeof(PMC)
        if not k32.K32GetProcessMemoryInfo(k32.GetCurrentProcess(), ctypes.byref(pmc), pmc.cb):
            raise OSError(ctypes.get_last_error(), "GetProcessMemoryInfo failed")
        return pmc.WorkingSetSize / 2**20, pmc.PeakWorkingSetSize / 2**20
    import resource

    peak = resource.getrusage(resource.RUSAGE_SELF).ru_maxrss / 1024
    return peak, peak


def cpu_load() -> str:
    if os.name != "nt":
        return f"loadavg {os.getloadavg()}"
    import subprocess

    try:
        out = subprocess.run(["powershell", "-NoProfile", "-Command", "(Get-CimInstance Win32_Processor).LoadPercentage"],
                             capture_output=True, text=True, timeout=60).stdout.strip()
        return f"{out}% CPU (whole machine, sampled before the run)"
    except Exception:  # noqa: BLE001 - informational only
        return "unknown"


def compare(doc_type: str, result, with_back: bool) -> tuple[list[str], list[str]]:
    """(fields read with a WRONG value, expected fields NOT read). Only names are returned, never values."""
    expected = dict(EXPECTED[doc_type])
    if with_back:
        expected.update(EXPECTED_BACK.get(doc_type, {}))
    got = {f.name: f.value for f in result.fields}
    wrong = [k for k, v in expected.items() if got.get(k) and normalise(got[k]) != normalise(v)]
    missing = [k for k in expected if not got.get(k)]
    return wrong, missing


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--repeat", type=int, default=3)
    ap.add_argument("--variants", default="clean")
    ap.add_argument("--json")
    args = ap.parse_args()
    variants = VARIANTS if args.variants == "all" else tuple(args.variants.split(","))

    print(f"machine load before the run: {cpu_load()}; cpus: {os.cpu_count()}")
    cat = load_catalogue()
    m0 = memory_mb()[0]
    t = time.perf_counter()
    engine = RapidOcrEngine(threads=int(os.environ.get("EKYC_OCR_THREADS", "4")), pool_size=1)
    engine.initialise()  # includes the warm-up inference
    init_ms = (time.perf_counter() - t) * 1000
    m1 = memory_mb()[0]
    print(f"engine {engine.name} {engine.version}: init + warm-up {init_ms:.0f} ms; memory {m0:.0f} -> {m1:.0f} MiB")

    rows = []
    for doc in TYPES:
        sides = ("FRONT",) if doc == "PAN" else ("FRONT", "BACK")
        for variant in variants:
            images = [SideInput(s, card_bytes(doc, s, variant)) for s in sides]
            runs = []
            for _ in range(args.repeat):
                w = time.perf_counter()
                r = analyse(images, engine, cat, hint=None)
                runs.append((r, (time.perf_counter() - w) * 1000))
            r = runs[-1][0]
            wrong, missing = compare(doc, r, len(images) == 2)
            row = {
                "type": doc, "variant": variant, "images": len(images), "decision": r.recommended_action,
                "classified": r.document_type, "allFieldsCorrect": not wrong and not missing, "wrongValues": wrong,
                "notRead": missing,
                "preprocessMs": statistics.median(x.timings["preprocessMs"] for x, _ in runs),
                "ocrMs": statistics.median(x.timings["ocrMs"] for x, _ in runs),
                "extractionMs": statistics.median(x.timings["extractionMs"] for x, _ in runs),
                "totalMs": statistics.median(x.timings["totalMs"] for x, _ in runs),
                "wallMsMax": max(ms for _, ms in runs),
            }
            rows.append(row)
            print(f"{doc:16} {variant:12} {row['decision']:13} class={str(row['classified']):16} wrong={','.join(wrong) or '-':14} notRead={','.join(missing) or '-':22} "
                  f"pre={row['preprocessMs']:5.0f} ocr={row['ocrMs']:6.0f} ext={row['extractionMs']:4.0f} "
                  f"total={row['totalMs']:6.0f} ms (median of {args.repeat}; max wall {row['wallMsMax']:.0f})")
    unsafe = [f"{x['type']}/{x['variant']}" for x in rows if x["decision"] == "PROCEED" and x["wrongValues"]]
    print(f"PROCEED with a wrong value: {len(unsafe)} {unsafe}")
    cur, peak = memory_mb()
    print(f"memory: current {cur:.0f} MiB, peak {peak:.0f} MiB (one engine instance; the service holds one per concurrency slot)")
    if args.json:
        Path(args.json).write_text(json.dumps({"initMs": init_ms, "memoryMiB": {"current": cur, "peak": peak}, "rows": rows,
                                               "load": cpu_load()}, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
