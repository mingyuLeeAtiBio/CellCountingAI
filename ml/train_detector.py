"""YOLO 검출기 학습 + ONNX 내보내기 (Ultralytics).

사용 예:
  python train_detector.py --data D:/ds/data.yaml --model yolo11n.pt --epochs 100 --imgsz 640 --batch 16 \
                           --project runs --name cells

출력(JSON-lines): epoch 마다 loss/mAP, 종료 시 ONNX 경로.
주의: Ultralytics 는 AGPL-3.0. 상용 배포 시 라이선스 검토 필요.
"""
import argparse
import sys
from pathlib import Path

from common import emit, fail, status, to_float


def parse() -> argparse.Namespace:
    p = argparse.ArgumentParser()
    p.add_argument("--data", required=True, help="data.yaml")
    p.add_argument("--model", default="yolo11n.pt")
    p.add_argument("--epochs", type=int, default=100)
    p.add_argument("--imgsz", type=int, default=640)
    p.add_argument("--batch", type=int, default=16)
    p.add_argument("--project", default="runs")
    p.add_argument("--name", default="cells")
    p.add_argument("--device", default=None, help="0 / cpu / None(auto)")
    p.add_argument("--patience", type=int, default=30)
    p.add_argument("--no-export", action="store_true")
    p.add_argument("--opset", type=int, default=17)
    return p.parse_args()


def main() -> int:
    a = parse()
    try:
        import torch
        from ultralytics import YOLO
    except Exception as e:  # noqa: BLE001
        fail(f"import 실패: {e}. README 의 설치 절차를 확인하세요.", e)
        return 2

    device = a.device if a.device is not None else ("0" if torch.cuda.is_available() else "cpu")
    status(f"device={device}, model={a.model}, data={a.data}")

    try:
        model = YOLO(a.model)
    except Exception as e:  # noqa: BLE001
        fail(f"모델 로드 실패: {e}", e)
        return 2

    # ---- 에폭 콜백: trainer.metrics 에서 loss / mAP 추출 ----
    def on_fit_epoch_end(trainer):
        # final_eval() 이 best.pt 로 한 번 더 이 콜백을 호출한다 (epoch == epochs+1) → 무시
        if int(trainer.epoch) + 1 > int(trainer.epochs):
            return
        m = trainer.metrics or {}
        # tloss: 8.4+ 는 {"box_loss":..,"cls_loss":..,"dfl_loss":..} dict, 구버전은 텐서
        loss = None
        tl = getattr(trainer, "tloss", None)
        if tl is not None:
            try:
                if isinstance(tl, dict):
                    loss = float(sum(float(v) for v in tl.values()))
                elif hasattr(tl, "sum"):
                    loss = float(tl.sum().item())
                else:
                    loss = float(sum(tl))
            except Exception:  # noqa: BLE001
                loss = None
        emit(
            "epoch",
            epoch=int(trainer.epoch) + 1,
            epochs=int(trainer.epochs),
            loss=loss,
            map50=to_float(m.get("metrics/mAP50(B)")),
            map5095=to_float(m.get("metrics/mAP50-95(B)")),
            precision=to_float(m.get("metrics/precision(B)")),
            recall=to_float(m.get("metrics/recall(B)")),
            val_box_loss=to_float(m.get("val/box_loss")),
            lr=to_float((trainer.lr or {}).get("lr/pg0")) if hasattr(trainer, "lr") else None,
        )

    model.add_callback("on_fit_epoch_end", on_fit_epoch_end)

    # 세포 이미지 특성에 맞춘 증강: 상하/좌우 뒤집기 모두 허용(방향성 없음), 색상 변화는 보수적으로(염색 색이 라벨 신호)
    project_dir = str(Path(a.project).resolve())   # 상대경로를 주면 ultralytics 가 runs/detect/ 아래에 중첩시킨다
    train_kw = dict(
        data=a.data, epochs=a.epochs, imgsz=a.imgsz, batch=a.batch, device=device,
        project=project_dir, name=a.name, exist_ok=True, patience=a.patience,
        flipud=0.5, fliplr=0.5, degrees=180.0, hsv_h=0.005, hsv_s=0.3, hsv_v=0.3,
        mosaic=1.0, scale=0.3, plots=True, verbose=False, workers=0,
    )
    status("학습 시작")
    try:
        model.train(**train_kw)
    except Exception as e:  # noqa: BLE001
        fail(f"학습 실패: {e}", e)
        return 1

    save_dir = Path(model.trainer.save_dir) if getattr(model, "trainer", None) else Path(project_dir) / a.name
    best = save_dir / "weights" / "best.pt"
    status(f"best: {best}")

    metrics = {}
    try:
        r = YOLO(str(best)).val(data=a.data, imgsz=a.imgsz, device=device, plots=False, verbose=False)
        metrics = {k: to_float(v) for k, v in (r.results_dict or {}).items()}
    except Exception as e:  # noqa: BLE001
        status(f"검증 생략: {e}")

    onnx_path = None
    if not a.no_export:
        status("ONNX 내보내기")
        try:
            # dynamic=True: 배치 차원이 가변이라 C# 추론기가 타일 여러 장을 한 번에 실행한다(GPU 에서 약 2배 빠름).
            # 입력 크기는 ONNX 메타데이터(imgsz)에 남고 C# 쪽이 거기서 읽는다.
            # YOLO26 은 기본 end-to-end([1,N,6]) 로 export 된다. YOLO11 은 [1,4+nc,N] 이며 C# 에서 NMS 수행.
            onnx_path = YOLO(str(best)).export(format="onnx", imgsz=a.imgsz, opset=a.opset, simplify=True, dynamic=True, half=False)
        except Exception as e:  # noqa: BLE001
            fail(f"ONNX 내보내기 실패: {e}", e)

    emit("done", onnx=str(onnx_path) if onnx_path else None, best=str(best), metrics=metrics)
    return 0


if __name__ == "__main__":
    sys.exit(main())
