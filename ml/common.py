"""WPF 앱과의 통신 규약: stdout 에 한 줄짜리 JSON 이벤트를 출력한다.

이벤트 종류
  {"event": "status", "message": "..."}
  {"event": "epoch", "epoch": 3, "epochs": 100, "loss": 1.23, "map50": 0.81, "map5095": 0.55}
  {"event": "epoch", "epoch": 3, "epochs": 50, "loss": 0.4, "val_acc": 0.93}      # 분류기
  {"event": "done", "onnx": "...", "best": "...", "metrics": {...}}
  {"event": "error", "message": "..."}
"""
import json
import sys
import traceback

# 콘솔 코드페이지(cp949)와 무관하게 항상 UTF-8 JSON 을 내보낸다 (WPF PythonRunner 는 UTF-8 로 읽는다)
for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding="utf-8", errors="replace")
    except Exception:  # noqa: BLE001
        pass


def emit(event: str, **kw) -> None:
    kw["event"] = event
    sys.stdout.write(json.dumps(kw, ensure_ascii=False, default=str) + "\n")
    sys.stdout.flush()


def status(msg: str) -> None:
    emit("status", message=msg)


def fail(msg: str, exc: BaseException | None = None) -> None:
    emit("error", message=msg, trace=traceback.format_exc() if exc else None)


def to_float(v, default=None):
    try:
        import math
        f = float(v)
        return default if math.isnan(f) else f
    except Exception:
        return default
