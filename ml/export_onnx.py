"""기존 .pt 가중치를 ONNX 로 내보낸다.
  python export_onnx.py --weights runs/cells/weights/best.pt --imgsz 640
"""
import argparse
import sys

from common import emit, fail, status


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--weights", required=True)
    p.add_argument("--imgsz", type=int, default=640)
    p.add_argument("--opset", type=int, default=17)
    p.add_argument("--nms", action="store_true", help="NMS 를 그래프에 포함([1,N,6] 출력)")
    p.add_argument("--static", action="store_true", help="배치 1 고정으로 내보낸다(기본은 동적 배치: 타일 묶음 실행 가능)")
    a = p.parse_args()
    try:
        from ultralytics import YOLO
        status(f"export {a.weights}")
        path = YOLO(a.weights).export(format="onnx", imgsz=a.imgsz, opset=a.opset, simplify=True, dynamic=not a.static, nms=a.nms)
        emit("done", onnx=str(path))
        return 0
    except Exception as e:  # noqa: BLE001
        fail(str(e), e)
        return 1


if __name__ == "__main__":
    sys.exit(main())
