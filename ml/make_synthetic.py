"""트리판블루 염색 명시야 이미지를 모사한 합성 데이터셋 생성기.

실제 데이터가 준비되기 전에 라벨링 → YOLO 내보내기 → 학습 → ONNX → WPF 추론 루프를
끝까지 점검하기 위한 용도다. 실제 성능 평가에는 쓰지 않는다.

  python make_synthetic.py --out ../datasets/synthetic --samples 6 --frames 20 --size 1024

출력:
  <out>/raw/<sample_XX>/frame_YYY.png    WPF 라벨링 탭 '폴더 추가' 용 (폴더명 = 샘플 ID)
  <out>/yolo/images/{train,val}/...      바로 학습 가능한 YOLO 데이터셋
  <out>/yolo/labels/{train,val}/...
  <out>/yolo/data.yaml

모사 규칙 (트리판블루 명시야):
  live  : 밝은 중심 + 어두운 얇은 외곽(굴절 할로), 지름 10~22px
  dead  : 짙은 파랑으로 채워진 원, 테두리 번짐, 살짝 작거나 불규칙
  cluster: live/dead 2~4개가 붙은 덩어리 (별도 클래스)
  debris : 작은 어두운 점/조각
"""
import argparse
import math
import random
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

CLASSES = {0: "live", 1: "dead", 2: "cluster", 3: "debris"}


def draw_live(d: ImageDraw.ImageDraw, cx, cy, r, bg):
    d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=tuple(max(0, c - 70) for c in bg))          # 할로
    r2 = r * 0.72
    d.ellipse((cx - r2, cy - r2, cx + r2, cy + r2), fill=tuple(min(255, c + 18) for c in bg))    # 밝은 세포질
    r3 = r * 0.3
    d.ellipse((cx - r3 + 2, cy - r3 - 1, cx + r3 + 2, cy + r3 - 1), fill=tuple(max(0, c - 25) for c in bg))


def draw_dead(d: ImageDraw.ImageDraw, cx, cy, r, bg):
    blue = (random.randint(20, 60), random.randint(30, 80), random.randint(120, 190))
    pts = []
    for k in range(14):
        a = 2 * math.pi * k / 14
        rr = r * random.uniform(0.85, 1.08)
        pts.append((cx + rr * math.cos(a), cy + rr * math.sin(a)))
    d.polygon(pts, fill=blue, outline=tuple(max(0, c - 30) for c in blue))


def draw_debris(d: ImageDraw.ImageDraw, cx, cy, r, bg):
    dark = tuple(max(0, c - random.randint(60, 120)) for c in bg)
    d.ellipse((cx - r, cy - r * 0.6, cx + r, cy + r * 0.6), fill=dark)


def make_frame(size, viability, density, bg, rng) -> tuple[Image.Image, list]:
    im = Image.new("RGB", (size, size), bg)
    d = ImageDraw.Draw(im)
    # 조명 비네팅
    yy, xx = np.mgrid[0:size, 0:size]
    vign = 1 - 0.18 * (((xx - size / 2) ** 2 + (yy - size / 2) ** 2) / (size / 2) ** 2)
    labels = []
    placed = []
    n = int(density * (size / 1024) ** 2)

    def free(cx, cy, r):
        return all((cx - px) ** 2 + (cy - py) ** 2 > (r + pr + 3) ** 2 for px, py, pr in placed)

    for _ in range(n):
        for _try in range(20):
            r = rng.uniform(5, 11)
            cx, cy = rng.uniform(r + 2, size - r - 2), rng.uniform(r + 2, size - r - 2)
            if free(cx, cy, r):
                break
        else:
            continue
        u = rng.random()
        if u < 0.06:                                  # cluster
            k = rng.randint(2, 4)
            xs, ys, rs = [], [], []
            for j in range(k):
                a = 2 * math.pi * j / k + rng.uniform(-0.4, 0.4)
                ccx, ccy, rr = cx + math.cos(a) * r * 0.9, cy + math.sin(a) * r * 0.9, r * rng.uniform(0.8, 1.0)
                (draw_live if rng.random() < viability else draw_dead)(d, ccx, ccy, rr, bg)
                xs += [ccx - rr, ccx + rr]; ys += [ccy - rr, ccy + rr]; rs.append(rr)
            x1, y1, x2, y2 = min(xs), min(ys), max(xs), max(ys)
            labels.append((2, x1, y1, x2, y2)); placed.append((cx, cy, r * 2))
        elif u < 0.12:                                # debris
            rr = rng.uniform(2, 4)
            draw_debris(d, cx, cy, rr, bg)
            labels.append((3, cx - rr, cy - rr * 0.6, cx + rr, cy + rr * 0.6)); placed.append((cx, cy, rr))
        else:
            if rng.random() < viability:
                draw_live(d, cx, cy, r, bg); c = 0
            else:
                r *= rng.uniform(0.85, 1.0); draw_dead(d, cx, cy, r, bg); c = 1
            labels.append((c, cx - r, cy - r, cx + r, cy + r)); placed.append((cx, cy, r))

    im = im.filter(ImageFilter.GaussianBlur(rng.uniform(0.6, 1.2)))
    arr = np.asarray(im, np.float32) * vign[..., None]
    arr += rng.normal(0, 4, arr.shape)
    im = Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8))
    return im, labels


def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--out", default="../datasets/synthetic")
    p.add_argument("--samples", type=int, default=6, help="샘플(런) 수. 샘플마다 생존율/배경이 다르다")
    p.add_argument("--frames", type=int, default=20, help="샘플당 프레임 수")
    p.add_argument("--size", type=int, default=1024)
    p.add_argument("--val-samples", type=int, default=1)
    p.add_argument("--seed", type=int, default=0)
    a = p.parse_args()

    rng = random.Random(a.seed)
    nrng = np.random.default_rng(a.seed)

    class R:  # random + numpy normal 을 한 객체로
        uniform = rng.uniform; random = rng.random; randint = rng.randint
        @staticmethod
        def normal(m, s, shape): return nrng.normal(m, s, shape)

    out = Path(a.out)
    raw = out / "raw"; yolo = out / "yolo"
    for s in ("train", "val"):
        (yolo / "images" / s).mkdir(parents=True, exist_ok=True)
        (yolo / "labels" / s).mkdir(parents=True, exist_ok=True)

    total = {c: 0 for c in CLASSES}
    for si in range(a.samples):
        sample = f"sample_{si:02d}"
        split = "val" if si < a.val_samples else "train"
        viability = rng.choice([0.97, 0.9, 0.8, 0.65, 0.5])      # 저생존율 샘플 포함 (dead 클래스 확보)
        density = rng.randint(60, 220)
        bg = (rng.randint(165, 200), rng.randint(165, 200), rng.randint(170, 205))
        (raw / sample).mkdir(parents=True, exist_ok=True)
        for fi in range(a.frames):
            im, labels = make_frame(a.size, viability, density, bg, R)
            name = f"{sample}_frame_{fi:03d}"
            im.save(raw / sample / f"frame_{fi:03d}.png")
            im.save(yolo / "images" / split / f"{name}.png")
            with open(yolo / "labels" / split / f"{name}.txt", "w", encoding="utf-8") as f:
                for c, x1, y1, x2, y2 in labels:
                    x1, y1 = max(0, x1), max(0, y1); x2, y2 = min(a.size, x2), min(a.size, y2)
                    f.write(f"{c} {(x1 + x2) / 2 / a.size:.6f} {(y1 + y2) / 2 / a.size:.6f} {(x2 - x1) / a.size:.6f} {(y2 - y1) / a.size:.6f}\n")
                    total[c] += 1
        print(f"{sample}: split={split} viability={viability} density={density}")

    with open(yolo / "data.yaml", "w", encoding="utf-8") as f:
        f.write(f"path: {yolo.resolve().as_posix()}\ntrain: images/train\nval: images/val\nnames:\n")
        for c, n in CLASSES.items():
            f.write(f"  {c}: {n}\n")
    print("boxes:", {CLASSES[c]: n for c, n in total.items()})
    print("data.yaml:", (yolo / "data.yaml").resolve())


if __name__ == "__main__":
    main()
