"""ONNX 모델을 onnxruntime 으로 직접 실행해 C# 추론 결과와 비교(패리티 검증)할 때 쓴다.
  python infer_check.py --onnx runs/cells/weights/best.onnx --image sample.png [--conf 0.25]
전처리는 C# OnnxDetector 와 동일: 비율 유지 리사이즈 + 중앙 패딩(114), RGB, 0~1, NCHW.
"""
import argparse
import sys

import numpy as np
from PIL import Image

from common import emit, status


def letterbox(im: Image.Image, size: int):
    """Ultralytics 학습/추론과 같은 cv2 INTER_LINEAR(안티앨리어싱 없음) 리사이즈. C# 구현과도 동일 계열이다.
    PIL.resize 는 축소 시 안티앨리어싱을 적용해 경계 점수가 수 % 달라지므로 쓰지 않는다."""
    import cv2
    arr = np.asarray(im)  # RGB
    h, w = arr.shape[:2]
    s = min(size / w, size / h)
    rw, rh = max(1, round(w * s)), max(1, round(h * s))
    resized = cv2.resize(arr, (rw, rh), interpolation=cv2.INTER_LINEAR) if (rw, rh) != (w, h) else arr
    canvas = np.full((size, size, 3), 114, np.uint8)
    px, py = (size - rw) // 2, (size - rh) // 2
    canvas[py:py + rh, px:px + rw] = resized
    x = canvas.astype(np.float32).transpose(2, 0, 1)[None] / 255.0
    return x, s, px, py


def nms(boxes, scores, thr):
    order = scores.argsort()[::-1]
    keep = []
    while order.size:
        i = order[0]; keep.append(i)
        if order.size == 1: break
        xx1 = np.maximum(boxes[i, 0], boxes[order[1:], 0]); yy1 = np.maximum(boxes[i, 1], boxes[order[1:], 1])
        xx2 = np.minimum(boxes[i, 2], boxes[order[1:], 2]); yy2 = np.minimum(boxes[i, 3], boxes[order[1:], 3])
        inter = np.clip(xx2 - xx1, 0, None) * np.clip(yy2 - yy1, 0, None)
        a = (boxes[:, 2] - boxes[:, 0]) * (boxes[:, 3] - boxes[:, 1])
        iou = inter / (a[i] + a[order[1:]] - inter + 1e-9)
        order = order[1:][iou <= thr]
    return keep


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--onnx", required=True)
    p.add_argument("--image", required=True)
    p.add_argument("--conf", type=float, default=0.25)
    p.add_argument("--iou", type=float, default=0.5)
    a = p.parse_args()

    import onnxruntime as ort
    sess = ort.InferenceSession(a.onnx, providers=["CPUExecutionProvider"])
    inp = sess.get_inputs()[0]
    size = inp.shape[2] if isinstance(inp.shape[2], int) else 640
    im = Image.open(a.image).convert("RGB")
    x, s, px, py = letterbox(im, size)
    out = sess.run(None, {inp.name: x})[0]
    status(f"output shape {out.shape}")

    if out.ndim == 3 and out.shape[2] == 6:                      # end-to-end
        o = out[0]; o = o[o[:, 4] >= a.conf]
        boxes, scores, cls = o[:, :4], o[:, 4], o[:, 5].astype(int)
    else:
        o = out[0]
        if o.shape[0] < o.shape[1]: o = o.T                        # [N, 4+nc]
        sc = o[:, 4:]; cls = sc.argmax(1); scores = sc.max(1)
        m = scores >= a.conf
        o, cls, scores = o[m], cls[m], scores[m]
        cx, cy, w, h = o[:, 0], o[:, 1], o[:, 2], o[:, 3]
        boxes = np.stack([cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2], 1)
        k = nms(boxes, scores, a.iou); boxes, scores, cls = boxes[k], scores[k], cls[k]

    boxes[:, [0, 2]] = (boxes[:, [0, 2]] - px) / s
    boxes[:, [1, 3]] = (boxes[:, [1, 3]] - py) / s
    counts = {int(c): int((cls == c).sum()) for c in np.unique(cls)}
    emit("done", detections=len(scores), per_class=counts,
         boxes=[[*map(float, b), float(sc), int(c)] for b, sc, c in zip(boxes[:50], scores[:50], cls[:50])])
    return 0


if __name__ == "__main__":
    sys.exit(main())
