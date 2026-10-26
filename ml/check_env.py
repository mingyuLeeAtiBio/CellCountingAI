"""Python / PyTorch / CUDA / ultralytics / onnxruntime 가용성 점검."""
import importlib
import platform
import sys

from common import emit, status


def main() -> int:
    status(f"Python {sys.version.split()[0]} ({platform.machine()}), {sys.executable}")
    ok = True

    try:
        import torch  # noqa: F401
        status(f"PyTorch {torch.__version__}, CUDA 사용 가능: {torch.cuda.is_available()}")
        if torch.cuda.is_available():
            name = torch.cuda.get_device_name(0)
            cap = torch.cuda.get_device_capability(0)
            status(f"GPU: {name}, compute capability {cap[0]}.{cap[1]}, torch CUDA {torch.version.cuda}")
            if cap[0] >= 12 and (torch.version.cuda or "0") < "12.8":
                status("경고: Blackwell(RTX 50xx) 는 CUDA 12.8+ 빌드의 PyTorch 가 필요합니다. README 의 설치 명령을 확인하세요.")
            # 실제 커널 실행 테스트
            x = torch.randn(256, 256, device="cuda")
            _ = (x @ x).sum().item()
            status("CUDA 커널 실행 OK")
        else:
            status("경고: CUDA 를 쓸 수 없습니다. CPU 학습은 매우 느립니다.")
    except Exception as e:  # noqa: BLE001
        ok = False
        status(f"PyTorch 없음/오류: {e}")

    for mod in ("ultralytics", "onnx", "onnxruntime", "numpy", "PIL", "yaml"):
        try:
            m = importlib.import_module(mod)
            status(f"{mod} {getattr(m, '__version__', '')}")
        except Exception as e:  # noqa: BLE001
            ok = False
            status(f"{mod} 없음: {e}")

    emit("done", ok=ok)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
