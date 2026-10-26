"""2단계 생/사 패치 분류기 학습 (ViabiLens 구조, arXiv 2610.10473 참고).

YOLO 데이터셋(data.yaml)의 박스를 잘라 P×P 패치로 만들고, 소형 CNN(≈0.6M 파라미터)을
live/dead 로 학습한다. 검출기는 "세포 위치"만, 분류기는 "생사"만 담당하므로
새 세포주/조명 조건에서는 분류기만 빠르게 재학습할 수 있다.

사용 예:
  python train_classifier.py --data D:/ds/data.yaml --epochs 50 --patch 32 --project runs --name cells_cls

클래스 매핑: data.yaml 의 names 중 'live'/'dead' 를 각각 0/1 로 쓴다(--live-ids/--dead-ids 로 재정의 가능).
출력 ONNX: 입력 [1,3,P,P] RGB 0~1, 출력 [1,2] 로짓.
"""
import argparse
import random
import sys
from pathlib import Path

from common import emit, fail, status


def parse() -> argparse.Namespace:
    p = argparse.ArgumentParser()
    p.add_argument("--data", required=True)
    p.add_argument("--epochs", type=int, default=50)
    p.add_argument("--patch", type=int, default=32)
    p.add_argument("--margin", type=float, default=0.25, help="박스 주변 여유 비율 (C# OnnxPatchClassifier.Margin 과 동일해야 함)")
    p.add_argument("--batch", type=int, default=256)
    p.add_argument("--lr", type=float, default=1e-3)
    p.add_argument("--project", default="runs")
    p.add_argument("--name", default="cells_cls")
    p.add_argument("--live-ids", default=None, help="예: 0")
    p.add_argument("--dead-ids", default=None, help="예: 1")
    p.add_argument("--seed", type=int, default=42)
    return p.parse_args()


def load_yaml(path: Path) -> dict:
    import yaml
    with open(path, "r", encoding="utf-8") as f:
        return yaml.safe_load(f)


def resolve_ids(names, arg, keyword):
    if arg:
        return {int(x) for x in arg.split(",")}
    items = names.items() if isinstance(names, dict) else enumerate(names)
    return {int(i) for i, n in items if keyword in str(n).lower()}


def collect_patches(ds_root: Path, split_dir: str, live_ids, dead_ids, patch: int, margin: float):
    """YOLO 라벨을 읽어 (patch_array[N,3,P,P] float32, labels[N]) 반환."""
    import numpy as np
    from PIL import Image

    img_dir = ds_root / split_dir
    lbl_dir = ds_root / split_dir.replace("images", "labels")
    xs, ys = [], []
    for img_path in sorted(img_dir.glob("*")):
        if img_path.suffix.lower() not in {".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"}:
            continue
        lbl = lbl_dir / (img_path.stem + ".txt")
        if not lbl.exists():
            continue
        im = Image.open(img_path).convert("RGB")
        W, H = im.size
        for line in lbl.read_text(encoding="utf-8").splitlines():
            parts = line.split()
            if len(parts) < 5:
                continue
            c = int(float(parts[0]))
            if c in live_ids:
                y = 0
            elif c in dead_ids:
                y = 1
            else:
                continue
            cx, cy, w, h = (float(v) for v in parts[1:5])
            bw, bh = w * W, h * H
            mw, mh = bw * margin, bh * margin
            x1 = max(0, int(cx * W - bw / 2 - mw)); y1 = max(0, int(cy * H - bh / 2 - mh))
            x2 = min(W, int(cx * W + bw / 2 + mw)); y2 = min(H, int(cy * H + bh / 2 + mh))
            if x2 - x1 < 2 or y2 - y1 < 2:
                continue
            crop = im.crop((x1, y1, x2, y2)).resize((patch, patch), Image.BILINEAR)
            arr = np.asarray(crop, dtype=np.float32) / 255.0  # HWC RGB
            xs.append(arr.transpose(2, 0, 1))
            ys.append(y)
    if not xs:
        return np.zeros((0, 3, patch, patch), np.float32), np.zeros((0,), np.int64)
    return np.stack(xs), np.asarray(ys, np.int64)


def build_model(patch: int):
    import torch.nn as nn

    def block(i, o):
        return nn.Sequential(nn.Conv2d(i, o, 3, padding=1, bias=False), nn.BatchNorm2d(o), nn.ReLU(inplace=True),
                             nn.Conv2d(o, o, 3, padding=1, bias=False), nn.BatchNorm2d(o), nn.ReLU(inplace=True), nn.MaxPool2d(2))

    return nn.Sequential(
        block(3, 32), block(32, 64), block(64, 128),           # P → P/8
        nn.AdaptiveAvgPool2d(1), nn.Flatten(),
        nn.Dropout(0.3), nn.Linear(128, 64), nn.ReLU(inplace=True), nn.Linear(64, 2),
    )


def main() -> int:
    a = parse()
    random.seed(a.seed)
    try:
        import numpy as np
        import torch
        import torch.nn as nn
        import torch.nn.functional as F
    except Exception as e:  # noqa: BLE001
        fail(f"import 실패: {e}", e)
        return 2
    torch.manual_seed(a.seed)

    data_yaml = Path(a.data)
    cfg = load_yaml(data_yaml)
    root = Path(cfg.get("path", data_yaml.parent))
    if not root.is_absolute():
        root = (data_yaml.parent / root).resolve()
    names = cfg.get("names", {})
    live_ids = resolve_ids(names, a.live_ids, "live")
    dead_ids = resolve_ids(names, a.dead_ids, "dead")
    if not live_ids or not dead_ids:
        fail(f"live/dead 클래스를 찾지 못했습니다. names={names}. --live-ids/--dead-ids 를 지정하세요.")
        return 2
    status(f"live ids={sorted(live_ids)}, dead ids={sorted(dead_ids)}, patch={a.patch}, margin={a.margin}")

    status("패치 추출 중 (train)")
    xtr, ytr = collect_patches(root, cfg["train"], live_ids, dead_ids, a.patch, a.margin)
    status("패치 추출 중 (val)")
    xva, yva = collect_patches(root, cfg["val"], live_ids, dead_ids, a.patch, a.margin)
    status(f"train {len(ytr)} (dead {int(ytr.sum())}), val {len(yva)} (dead {int(yva.sum())})")
    if len(ytr) < 10:
        fail("학습 패치가 너무 적습니다(<10).")
        return 2

    device = "cuda" if torch.cuda.is_available() else "cpu"
    model = build_model(a.patch).to(device)
    n_params = sum(p.numel() for p in model.parameters())
    status(f"device={device}, params={n_params:,}")

    # 클래스 불균형(보통 dead 가 소수) → 가중 교차엔트로피
    counts = np.bincount(ytr, minlength=2).astype(np.float32)
    weights = torch.tensor(counts.sum() / (2 * np.maximum(counts, 1)), dtype=torch.float32, device=device)
    status(f"class weights={weights.tolist()}")

    xtr_t = torch.from_numpy(xtr); ytr_t = torch.from_numpy(ytr)
    xva_t = torch.from_numpy(xva).to(device); yva_t = torch.from_numpy(yva).to(device)
    opt = torch.optim.AdamW(model.parameters(), lr=a.lr, weight_decay=1e-4)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=a.epochs)

    def augment(x):
        # 세포 패치는 방향성이 없으므로 뒤집기/90도 회전, 약한 밝기 변화
        if random.random() < 0.5: x = x.flip(-1)
        if random.random() < 0.5: x = x.flip(-2)
        k = random.randint(0, 3)
        if k: x = torch.rot90(x, k, dims=(-2, -1))
        x = x * (1 + (torch.rand(x.size(0), 1, 1, 1, device=x.device) - 0.5) * 0.2)
        return x.clamp(0, 1)

    out_dir = Path(a.project) / a.name
    out_dir.mkdir(parents=True, exist_ok=True)
    best_acc, best_state = -1.0, None
    n = len(ytr_t)
    for ep in range(1, a.epochs + 1):
        model.train()
        perm = torch.randperm(n)
        tot, seen = 0.0, 0
        for i in range(0, n, a.batch):
            idx = perm[i:i + a.batch]
            xb = augment(xtr_t[idx].to(device)); yb = ytr_t[idx].to(device)
            loss = F.cross_entropy(model(xb), yb, weight=weights)
            opt.zero_grad(set_to_none=True); loss.backward(); opt.step()
            tot += loss.item() * len(idx); seen += len(idx)
        sched.step()

        model.eval()
        with torch.no_grad():
            acc, dead_recall, dead_prec = float("nan"), float("nan"), float("nan")
            if len(yva_t) > 0:
                logits = torch.cat([model(xva_t[i:i + 1024]) for i in range(0, len(yva_t), 1024)])
                pred = logits.argmax(1)
                acc = (pred == yva_t).float().mean().item()
                tp = ((pred == 1) & (yva_t == 1)).sum().item()
                dead_recall = tp / max(1, (yva_t == 1).sum().item())
                dead_prec = tp / max(1, (pred == 1).sum().item())
        emit("epoch", epoch=ep, epochs=a.epochs, loss=tot / max(1, seen), val_acc=acc, dead_recall=dead_recall, dead_precision=dead_prec)
        score = acc if acc == acc else -tot  # val 없으면 train loss 기준
        if score > best_acc:
            best_acc = score
            best_state = {k: v.detach().cpu().clone() for k, v in model.state_dict().items()}

    if best_state is not None:
        model.load_state_dict(best_state)
    pt_path = out_dir / "classifier_best.pt"
    torch.save({"state_dict": model.state_dict(), "patch": a.patch, "margin": a.margin, "classes": ["live", "dead"]}, pt_path)

    status("ONNX 내보내기")
    model.eval().cpu()
    onnx_path = out_dir / "classifier_cls.onnx"
    try:
        dummy = torch.zeros(1, 3, a.patch, a.patch)
        torch.onnx.export(model, dummy, str(onnx_path), input_names=["images"], output_names=["logits"], opset_version=17, dynamo=False)
    except TypeError:
        torch.onnx.export(model, dummy, str(onnx_path), input_names=["images"], output_names=["logits"], opset_version=17)
    except Exception as e:  # noqa: BLE001
        fail(f"ONNX 내보내기 실패: {e}", e)
        emit("done", onnx=None, best=str(pt_path), metrics={"val_acc": best_acc})
        return 1

    emit("done", onnx=str(onnx_path), best=str(pt_path), metrics={"val_acc": best_acc, "params": n_params})
    return 0


if __name__ == "__main__":
    sys.exit(main())
