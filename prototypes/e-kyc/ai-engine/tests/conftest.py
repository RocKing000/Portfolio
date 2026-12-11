"""Test configuration. The API contract tests run the service with the mock OCR engine; tests that exercise the
real engine build their own OcrService (see test_ocr_engine.py) so they never depend on process-wide settings."""
import os

os.environ.setdefault("EKYC_AI_SIMULATED_LATENCY_MS", "0")
os.environ.setdefault("EKYC_OCR_ENGINE", "mock")
