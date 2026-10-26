# CellCounting

배관(플로우 셀)을 흐르는 세포 이미지를 학습해 **세포 수와 생/사(viability)** 를 판정하는 도구.
WPF 앱 하나에 라벨링 → 학습 → 추론/카운팅 워크플로를 담고, 학습은 Python(PyTorch), 추론은 ONNX Runtime 으로 수행한다.

```
CellCounting/              WPF 앱 (.NET 10)
  Models/                  LabelProject, ImageItem, BoxAnnotation, Detection, TrainingConfig
  Services/
    ProjectStore           project.json 저장/로드
    YoloExporter           YOLO 데이터셋 내보내기 (샘플 단위 train/val 분할)
    OnnxDetector           YOLO ONNX 추론 (타일링 + NMS, YOLO11/26 출력 자동 인식)
    OnnxPatchClassifier    2단계 생/사 패치 분류기
    CountingService        카운트 → 생존율 / cells/mL 환산
    PythonRunner           학습 스크립트 실행 + JSON-lines 이벤트 수신
  Controls/AnnotationCanvas  박스 라벨링 캔버스 (드래그 생성, 클릭 선택, Del 삭제, Ctrl+휠 확대)
  Controls/MetricChart       학습 곡선
  ViewModels/, Views/        라벨링 / 학습 / 추론 탭
ml/                        Python 학습 스크립트
  setup_env.ps1            가상환경 + PyTorch(CUDA 12.8) 설치
  check_env.py             환경 점검
  train_detector.py        YOLO 검출기 학습 + ONNX export
  train_classifier.py      패치 CNN 생/사 분류기 학습 + ONNX export
  export_onnx.py, infer_check.py
```

## 1. 환경 준비

1. **Python 3.11 또는 3.12** 설치 (python.org). Microsoft Store 의 python 스텁은 쓸 수 없다.
2. PowerShell 에서:
   ```powershell
   cd ml
   .\setup_env.ps1
   ```
   RTX 50xx(Blackwell) 는 CUDA 12.8 이상 빌드의 PyTorch 가 필요하며 스크립트가 `cu128` 휠을 설치한다.
   마지막에 `check_env.py` 가 GPU 인식 여부를 출력한다.
3. WPF 앱 빌드/실행:
   ```powershell
   dotnet run --project CellCounting
   ```
   학습 탭은 `ml\.venv\Scripts\python.exe` 가 있으면 자동으로 사용한다.

추론은 `Microsoft.ML.OnnxRuntime.DirectML` 을 써서 CUDA 설치 없이 GPU 로 동작한다.
CUDA/TensorRT 로 바꾸려면 패키지를 `Microsoft.ML.OnnxRuntime.Gpu` 로 교체하고 `OnnxDetector.CreateSession` 의 프로바이더를 바꾼다.

## 1-1. CLI (GUI 없이 같은 추론 코드 실행)

```powershell
dotnet run --project CellCounting.Cli -- detect --model best.onnx --image frame.png [--classifier cls.onnx] [--conf 0.25] [--iou 0.5] [--cpu] [--no-tile]
dotnet run --project CellCounting.Cli -- detect --model best.onnx --dir frames\ --um-per-px 0.5 --depth-um 100 --dilution 2
```

`ml/infer_check.py` 와 같은 이미지를 넣으면 Python(onnxruntime) 결과와 비교할 수 있다. 합성 데이터 기준으로
640px 원본 입력은 점수 오차 0, 768px(축소) 입력은 점수 오차 1% 이내로 일치한다(cv2 INTER_LINEAR 기준).

WPF 앱도 시작 인수를 받는다: `CellCounting.exe --model best.onnx [--classifier cls.onnx] [--image frame.png]`
→ 모델을 미리 불러오고 이미지를 추론 탭에서 바로 실행한다.

## 1-2. 테스트

```powershell
dotnet test CellCounting.slnx
```

핵심 서비스(YOLO 내보내기, 프로젝트 저장, NMS, 농도 환산, 텐서 전처리)의 단위 테스트가 `CellCounting.Tests` 에 있다.

## 2. 워크플로

### 라벨링 탭
- **폴더 추가**: 하위 폴더명이 **샘플 ID** 가 된다. train/val 분할은 이미지가 아니라 샘플 단위로 하므로(누수 방지) 샘플(런)별로 폴더를 나눠 두는 것이 좋다.
- 드래그로 박스를 그리고 `1~5` 키로 클래스를 바꾼다. 기본 클래스: `0 live`, `1 dead`, `2 cluster`, `3 debris`.
- `Space` 로 이미지 완료 표시(박스가 없는 음성 이미지도 학습에 포함됨).
- **자동 라벨(P)**: 추론 탭에서 모델을 불러두면 점선 박스를 제안한다. 틀린 것을 지우고 `Enter` 로 확정 → 능동학습 루프.
- **YOLO 데이터셋 내보내기** → `data.yaml` 이 학습 탭에 자동 입력된다.

### 학습 탭
- **환경 점검** 으로 Python/PyTorch/GPU 를 확인한다.
- **검출기 학습**: Ultralytics YOLO. 끝나면 `best.onnx` 경로가 표시되고 **추론 탭에서 사용** 으로 바로 로드한다.
- **분류기 학습**(선택): 같은 데이터셋의 박스를 32×32 패치로 잘라 live/dead 소형 CNN 을 학습한다(ViabiLens 구조).
  검출기는 위치만, 분류기는 생사만 담당하므로 새 세포주/조명에서는 분류기만 재학습하면 된다.

### 추론 / 카운팅 탭
- 검출기(+분류기) ONNX 를 불러와 이미지 한 장 또는 폴더 전체를 카운트한다.
- 농도 환산: `cells/mL = (live+dead) / 프레임부피(µL) × 1000 × 희석배수`,
  `프레임부피 = 가로µm × 세로µm × 챔버깊이µm × 1e-9`. µm/pixel, 챔버 깊이, 희석배수는 프로젝트에 저장된다.
- CSV 내보내기로 프레임별 결과와 합계를 저장한다.

## 3. 설계 메모

- **촬영 모드 (확정)**: *정지 프레임(StopFlow)*. 펌프를 멈춘 상태에서 프레임을 찍고 프레임별로 독립 카운트, 농도는 프레임 평균. 프레임 간 유체 이동량이 시야보다 커야 같은 세포를 두 번 세지 않는다. `CaptureMode.Continuous` 는 enum 에만 남겨 두었고 추적기는 구현하지 않았다.
- **염색 (확정)**: 트리판블루. 검출기가 `live`/`dead` 2클래스를 직접 출력하는 것을 1차 모델로 하고, 2단계 패치 분류기는 생사 경계가 애매한 샘플(저생존율, 약한 염색)에서 정밀도를 올리는 선택 사항으로 둔다.
- **합성 데이터**: `ml/make_synthetic.py` 로 트리판블루 모사 이미지와 YOLO 라벨을 만들어 실제 데이터 전에 학습→ONNX→WPF 추론 루프를 점검할 수 있다.
- **라이선스**: Ultralytics 가중치/코드는 AGPL-3.0. 상용 배포 시 Ultralytics 상용 라이선스 또는 Apache-2.0 계열(RF-DETR, D-FINE/DEIM, YOLOX, torchvision Faster R-CNN)로 교체. `OnnxDetector` 는 `[1,4+nc,N]`/`[1,N,6]` 출력만 맞으면 백본과 무관하게 동작한다.
- **정답 라벨 편향**: 트리판블루는 저생존율 샘플에서 죽은 세포를 흐리게 만들어 과대평가 보고가 있다. 일부 샘플은 AO/PI 형광으로 교차 검증 권장.
- **검증 지표**: ISO 20391-2 기준 희석 계열 선형성, 반복 %CV, 참조 장비 대비 Bland-Altman.
