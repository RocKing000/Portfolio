"""Ground-truth-preserving augmentations. Geometric operations transform the annotation polygons with the same
homography; photometric operations leave them unchanged. Every operation is recorded for lineage."""
from __future__ import annotations

import io
from typing import Any

import cv2
import numpy as np
from PIL import Image

BG = (70, 62, 55)


def place(card: Image.Image, canvas_size: tuple[int, int], offset: tuple[int, int]) -> np.ndarray:
    canvas = Image.new("RGB", canvas_size, BG)
    canvas.paste(card, offset)
    return np.asarray(canvas)[:, :, ::-1].copy()  # BGR


def _warp(img: np.ndarray, H: np.ndarray) -> np.ndarray:
    return cv2.warpPerspective(img, H, (img.shape[1], img.shape[0]), flags=cv2.INTER_CUBIC, borderMode=cv2.BORDER_CONSTANT,
                               borderValue=BG[::-1])


def _transform(polys: list[list[list[float]]], H: np.ndarray) -> list[list[list[float]]]:
    out = []
    for p in polys:
        pts = np.array(p, dtype=np.float32).reshape(-1, 1, 2)
        out.append(cv2.perspectiveTransform(pts, H).reshape(-1, 2).tolist())
    return out


def rotate_h(img, deg: float) -> np.ndarray:
    h, w = img.shape[:2]
    M = cv2.getRotationMatrix2D((w / 2, h / 2), deg, 1.0)
    return np.vstack([M, [0, 0, 1]])


def perspective_h(img, strength: float, rng) -> np.ndarray:
    h, w = img.shape[:2]
    src = np.float32([[0, 0], [w, 0], [w, h], [0, h]])
    jit = rng.uniform(-strength, strength, (4, 2)) * np.array([w, h])
    return cv2.getPerspectiveTransform(src, (src + jit).astype(np.float32))


def jpeg(img, q: int) -> np.ndarray:
    ok, buf = cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, q])
    return cv2.imdecode(buf, cv2.IMREAD_COLOR)


def glare(img, rng, strength=230.0) -> np.ndarray:
    h, w = img.shape[:2]
    cx, cy = rng.uniform(0.3, 0.7) * w, rng.uniform(0.3, 0.7) * h
    yy, xx = np.mgrid[0:h, 0:w]
    spot = np.exp(-(((xx - cx) ** 2) + ((yy - cy) ** 2)) / (2 * (0.14 * w) ** 2))
    return np.clip(img.astype(np.float32) + spot[..., None] * strength, 0, 255).astype(np.uint8)


def shadow(img, rng) -> np.ndarray:
    h, w = img.shape[:2]
    grad = np.linspace(rng.uniform(0.55, 0.8), 1.0, w, dtype=np.float32)[None, :, None]
    return np.clip(img.astype(np.float32) * grad, 0, 255).astype(np.uint8)


def augment(base: np.ndarray, polys: list, quality: str, seed: int) -> tuple[np.ndarray, list, dict[str, Any]]:
    """Returns (image BGR, transformed polygons, lineage record). quality: clean | moderate | severe."""
    rng = np.random.default_rng(seed)
    ops: list[dict] = []
    img = base
    if quality == "clean":
        return img, polys, {"ops": ops, "seed": seed, "adversarial": False}
    mod = quality == "moderate"
    deg = float(rng.uniform(-4, 4) if mod else rng.choice([-1, 1]) * rng.uniform(9, 15))
    H = rotate_h(img, deg) @ np.eye(3)
    ops.append({"op": "rotate", "deg": round(deg, 2)})
    P = perspective_h(img, 0.02 if mod else 0.06, rng)
    ops.append({"op": "perspective", "strength": 0.02 if mod else 0.06})
    H = P @ H
    img = _warp(img, H)
    polys = _transform(polys, H)
    adversarial = False
    if mod:
        a, b = float(rng.uniform(0.85, 1.15)), float(rng.uniform(-18, 18))
        img = np.clip(img.astype(np.float32) * a + b, 0, 255).astype(np.uint8)
        ops.append({"op": "brightness_contrast", "alpha": round(a, 2), "beta": round(b, 1)})
        style = rng.choice(["mobile", "webcam", "scan", "pdf_render"])
        ops.append({"op": "capture_style", "style": str(style)})
        if style in ("mobile", "webcam"):
            img = cv2.GaussianBlur(img, (0, 0), 0.9); ops.append({"op": "blur", "sigma": 0.9})
            img = shadow(img, rng); ops.append({"op": "shadow"})
        if style == "webcam":
            img = cv2.resize(img, None, fx=0.7, fy=0.7, interpolation=cv2.INTER_AREA); ops.append({"op": "downscale", "factor": 0.7})
            polys = [[[x * 0.7, y * 0.7] for x, y in p] for p in polys]
        n = rng.normal(0, 7, img.shape).astype(np.float32)
        img = np.clip(img.astype(np.float32) + n, 0, 255).astype(np.uint8); ops.append({"op": "noise", "sigma": 7})
        q = 60 if style != "pdf_render" else 85
        img = jpeg(img, q); ops.append({"op": "jpeg", "quality": q})
    else:
        adversarial = True
        kind = str(rng.choice(["glare", "dark", "blur", "lowres", "fade"]))
        ops.append({"op": "severe_condition", "kind": kind})
        if kind == "glare":
            img = glare(img, rng)
        elif kind == "dark":
            img = (img.astype(np.float32) * 0.28).astype(np.uint8)
        elif kind == "blur":
            img = cv2.GaussianBlur(img, (0, 0), 3.0)
        elif kind == "lowres":
            f = 0.3
            img = cv2.resize(img, None, fx=f, fy=f, interpolation=cv2.INTER_AREA)
            polys = [[[x * f, y * f] for x, y in p] for p in polys]
        elif kind == "fade":
            img = np.clip(128 + (img.astype(np.float32) - 128) * 0.4 + 40, 0, 255).astype(np.uint8)
        img = shadow(img, rng); ops.append({"op": "shadow"})
        img = jpeg(img, 18); ops.append({"op": "jpeg", "quality": 18})
    return img, polys, {"ops": ops, "seed": seed, "adversarial": adversarial}
