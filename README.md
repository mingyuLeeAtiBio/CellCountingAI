# CellCounting

배관(플로우 셀)을 흐르는 세포 이미지를 학습해 **세포 수와 생/사(viability)** 를 판정하는 도구.
WPF 앱 하나에 라벨링 → 학습 → 추론/카운팅 워크플로를 담고, 학습은 Python(PyTorch), 추론은 ONNX Runtime 으로 수행한다.

```
CellCounting/              WPF 앱 (.NET 10)
  Models/                  LabelProject, ImageItem, BoxAnnotation, Detection, TrainingConfig
  Services/
    ProjectStore           project.json 저장/로드
    YoloExporter           YOLO 데이터셋 내보내기 (샘플 단위 train/val 분할, 전처리본 저장)
    Preprocessor           채널 ROI 검출, 배경(플랫필드/프레임 중앙값) 보정, 표시용 대비, 후보 박스
    PreprocessPipeline     위 알고리즘을 프로젝트 설정대로 묶음. 라벨링·내보내기·추론이 공유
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
dotnet run --project CellCounting.Cli -- preprocess --image frame.png --out frame.pre.png [--bg none|flat|median --dir frames\] [--margin 12] [--diameter 20] [--k 4] [--contrast 2]
```

`preprocess` 는 채널 ROI 크롭 + 배경 보정 결과에 후보 박스를 그려 PNG 로 저장한다(전처리 파라미터를 눈으로 점검할 때).
`detect` 는 기본적으로 원본을 그대로 넣어 Python 과 패리티를 유지하고, `--preprocess` 를 주면 WPF 앱과 같은 전처리를 거친다.

추론 성능: 타일 텐서 준비와 전처리(배경 보정 등)는 CPU 코어에 병렬로 나뉘고, 동적 배치로 내보낸 모델은 타일을 한 번에 묶어 실행한다.
2448×2048 프레임(타일 10장) 기준 RTX 5080 DirectML 에서 프레임당 181 ms → 42 ms. 예전에 내보낸 배치 1 고정 모델도 그대로 동작하며(약 61 ms),
`python ml/export_onnx.py --weights <best.pt>` 로 다시 내보내면 묶음 실행이 된다. CLI 의 `timing` 필드가 단계별 시간을 보여 준다.

`ml/infer_check.py` 와 같은 이미지를 넣으면 Python(onnxruntime) 결과와 비교할 수 있다. 합성 데이터 기준으로
640px 원본 입력은 점수 오차 0, 768px(축소) 입력은 점수 오차 1% 이내로 일치한다(cv2 INTER_LINEAR 기준).

WPF 앱도 시작 인수를 받는다: `CellCounting.exe --model best.onnx [--classifier cls.onnx] [--image frame.png]`
→ 모델을 미리 불러오고 이미지를 추론 탭에서 바로 실행한다.

## 1-2. 테스트

```powershell
dotnet test CellCounting.slnx
```

핵심 서비스(YOLO 내보내기, 프로젝트 저장, NMS, 농도 환산, 텐서 전처리, 채널 ROI/배경 보정/후보 박스)의 단위 테스트가 `CellCounting.Tests` 에 있다.

## 2. 워크플로

### 라벨링 탭
- **폴더 추가**: 하위 폴더명이 **샘플 ID** 가 된다. train/val 분할은 이미지가 아니라 샘플 단위로 하므로(누수 방지) 샘플(런)별로 폴더를 나눠 두는 것이 좋다.
- 선택한 박스는 변이나 모서리를 끌어 크기를 바꾼다(`Ctrl+Z` 로 되돌림, 작게 보이면 확대해야 손잡이가 나온다).
- 드래그로 박스를 그리고 `1~5` 키로 클래스를 바꾼다. 기본 클래스: `0 live`, `1 dead`, `2 cluster`, `3 debris`.
- `Space` 로 이미지 완료 표시(박스가 없는 음성 이미지도 학습에 포함됨).
- **전처리**(우측 패널, 프로젝트에 저장): 라벨링 화면·YOLO 내보내기·추론 탭이 같은 파이프라인을 쓴다.
  - *채널 ROI 자동 검출*: 행/열 밝기 프로파일에서 어두운 벽 두 줄을 찾아 그 안쪽(+여백)만 쓴다. 이미지별 ROI 는 프로젝트에 저장되며
    **ROI 재검출** / **ROI 전체로** 로 고칠 수 있다. 박스 좌표는 항상 원본 기준이므로 ROI 를 바꿔도 라벨은 그대로다.
  - *배경 보정*: `FlatField`(한 장에서 저해상도 배경 추정 후 나눔) 또는 `SampleMedian`(같은 샘플 프레임들의 픽셀별 중앙값, 정지 프레임 촬영에 권장).
    채널별로 나누므로 조명 기울기·얼룩은 사라지고 트리판블루 색은 남는다.
  - *대비*: 표시 전용. 학습/추론 이미지에는 적용되지 않는다.
  - **후보 박스(C)**: 모델 없이 배경 편차 블롭으로 점선 박스를 제안한다. 박스는 세포 윤곽에 맞춘다(여백은 "박스 여백 px", 기본 1, 경계는 밝기가 급격히 변하는 곳이라 세포 둘레의 완만한 그림자는 빠진다). 크기로 debris/cluster, 어두운 고리 대비 중심 밝기로 live/dead 를 추정.
    세포 지름(px)과 감도를 맞춘 뒤 틀린 것을 지우고 `Enter` 로 확정한다.
- **자동 라벨(P)**: 우측 패널에서 고른 모델로 점선 박스를 제안한다(추론 탭과 별개이며 경로와 신뢰도는 프로젝트에 저장). 후보 박스(C)와 자동 라벨(P) 모두 기존 점선 박스를 새것으로 바꾸고 이미 판정한 세포는 건너뛴다. 틀린 것을 지우고 `Enter` 로 확정 → 능동학습 루프.
- **YOLO 데이터셋 내보내기** → `data.yaml` 이 학습 탭에 자동 입력된다.
- **키보드 라벨링(통합 갤러리)**: 후보 박스(C)는 클래스 없이 '미확정'(흰 점선)으로 추가되고 사람이 판정한다. 캔버스나 갤러리에서
  `1~4` 로 판정하면 다음 미확정 박스로 넘어간다. `Tab`/`Shift+Tab` 다음/이전 박스(끝에서는 다음/이전 프레임), `0`/`Backspace` 미확정으로,
  `Delete` 삭제, `Ctrl+Z` 되돌리기, `F1` 단축키 도움말. 갤러리 위에 프레임·프로젝트 통계(클래스별 수, 생존율, 진행률, 1차 모델 목표 대비)가 나온다.
  캔버스는 선택한 세포를 확대해 따라가며 `F` 로 프레임 전체 보기와 오간다. 확대 중에 맞춘 배율은 다음 세포에도 유지된다.
  규칙의 추정은 `SuggestedClassId` 로 숨겨 저장하고 "추정과 다른 것만" 으로 검수할 수 있다. 미확정 박스는 내보내지 않는다.
  "클래스별 보기"를 켜면 아래의 클래스별 칸(드래그 이동)으로 바뀐다.
- **하단 갤러리 스트립**: 현재 이미지의 박스를 클래스별 썸네일 ListBox 로 보여준다. 썸네일을 다른 클래스 칸으로 드래그하면
  클래스가 바뀌고(미확정 예측은 확정됨), 클릭은 캔버스 선택과 연동되며 더블클릭은 그 세포로 확대한다. `Ctrl+Z` 로 클래스 변경을 되돌린다.
  구성 요소는 재사용을 전제로 나뉘어 있다: `BoxThumbnailer`(박스 → 독립 썸네일), `ClassBinSet`/`ClassBin`(원본 컬렉션을 클래스별로 유지),
  `BoxDragDrop`(첨부 동작: 어떤 ListBox 든 드래그 원본, 어떤 요소든 드롭 대상), `ClassGallery`(클래스 한 칸), `ClassGalleryStrip`(가로 배치).
  프로젝트 전체 박스를 세로 열로 보는 정렬 보드는 `ClassBinSet` 에 전체 박스 컬렉션을 넣고 `ClassGallery` 를 세로로 배치하면 된다. 전처리가 켜져 있으면 ROI 크롭·배경 보정본을 PNG 로 저장하고 라벨을 ROI 기준으로 변환한다.

### 학습 탭
- **환경 점검** 으로 Python/PyTorch/GPU 를 확인한다.
- **검출기 학습**: Ultralytics YOLO. 끝나면 `best.onnx` 경로가 표시되고 **추론 탭에서 사용** 으로 바로 로드하거나 **자동 라벨에 사용** 으로 라벨링 탭 모델로 지정한다.
- **분류기 학습**(선택): 같은 데이터셋의 박스를 32×32 패치로 잘라 live/dead 소형 CNN 을 학습한다(ViabiLens 구조).
  검출기는 위치만, 분류기는 생사만 담당하므로 새 세포주/조명에서는 분류기만 재학습하면 된다.

### 추론 / 카운팅 탭
- 검출기(+분류기) ONNX 를 불러와 이미지 한 장 또는 폴더 전체를 카운트한다. 프로젝트의 전처리 설정이 그대로 적용되고(폴더 추론은 그 폴더 프레임으로 중앙값 배경),
  농도 환산의 프레임 면적은 ROI 크기를 쓴다.
- 농도 환산: `cells/mL = (live+dead) / 프레임부피(µL) × 1000 × 희석배수`,
  `프레임부피 = 가로µm × 세로µm × 챔버깊이µm × 1e-9`. µm/pixel, 챔버 깊이, 희석배수는 프로젝트에 저장된다.
- CSV 내보내기로 프레임별 결과와 합계를 저장한다.

## 3. 설계 메모

- **촬영 모드 (확정)**: *정지 프레임(StopFlow)*. 펌프를 멈춘 상태에서 프레임을 찍고 프레임별로 독립 카운트, 농도는 프레임 평균. 프레임 간 유체 이동량이 시야보다 커야 같은 세포를 두 번 세지 않는다. `CaptureMode.Continuous` 는 enum 에만 남겨 두었고 추적기는 구현하지 않았다.
- **염색 (확정)**: 트리판블루. 검출기가 `live`/`dead` 2클래스를 직접 출력하는 것을 1차 모델로 하고, 2단계 패치 분류기는 생사 경계가 애매한 샘플(저생존율, 약한 염색)에서 정밀도를 올리는 선택 사항으로 둔다.
- **합성 데이터**: `ml/make_synthetic.py` 로 트리판블루 모사 이미지와 YOLO 라벨을 만들어 실제 데이터 전에 학습→ONNX→WPF 추론 루프를 점검할 수 있다.
- **타일 단위 학습 (실제 샘플 기준 필수)**: 2000px 프레임에서 세포 지름이 약 13px 라 프레임을 640 으로 축소하면 4px 가 되어 검출이 불가능하다.
  내보내기는 ROI 를 `TileSizePx`(기본 640, 겹침 20%) 원본 해상도 타일로 잘라 저장하고(`Tiling` 격자, 마지막 타일은 끝에 정렬),
  박스는 타일에 50% 이상 보일 때만 그 타일의 라벨이 된다. 추론 타일링은 모델 입력 크기로 같은 격자를 쓰므로 학습/추론 스케일이 같다.
  내보내기 시 학습 탭의 입력 크기도 타일 크기로 맞춰진다.
- **후보 박스 생/사 색 규칙**: 실제 샘플에서 산 세포도 배경보다 어두워(어두운 고리 + 회색 중심) 밝기 규칙은 전부 dead 로 판정했다.
  중심의 파랑 비율 B/(R+G) 이 국소 배경보다 `DeadBlueRatioDelta`(0.04) 이상 높고 R 채널이 `DeadRedDrop`(10%) 이상 떨어지면 dead.
  샘플 측정값: 산 세포 Δ비율 −0.08~+0.03, 죽은 세포 +0.06~+0.24. 값을 0 으로 두면 밝기(고리 회복) 규칙으로 돌아간다.
- **벽 여백과 배율 자동 보정**: 벽 띠가 끝난 뒤에도 그림자가 이어져 가짜 후보가 생기므로 벽 안쪽 밝기가 채널 내부 수준에 도달한 지점을 안쪽 가장자리로 삼고
  여기에 `RoiMarginPx`(기본 28) 를 더한다. 안쪽 가장자리 사이 거리(`ChannelSpanPx`)를 `CaptureSettings.ChannelHeightMicrons`(채널 설계 높이) 로 나누면
  프레임마다 µm/px 가 나오며, 0 보다 크게 설정하면 수동 µm/px 대신 쓰인다. 농도의 프레임 면적은 항상 ROI 면적이다.
- **라이선스**: Ultralytics 가중치/코드는 AGPL-3.0. 상용 배포 시 Ultralytics 상용 라이선스 또는 Apache-2.0 계열(RF-DETR, D-FINE/DEIM, YOLOX, torchvision Faster R-CNN)로 교체. `OnnxDetector` 는 `[1,4+nc,N]`/`[1,N,6]` 출력만 맞으면 백본과 무관하게 동작한다.
- **정답 라벨 편향**: 트리판블루는 저생존율 샘플에서 죽은 세포를 흐리게 만들어 과대평가 보고가 있다. 일부 샘플은 AO/PI 형광으로 교차 검증 권장.
- **검증 지표**: ISO 20391-2 기준 희석 계열 선형성, 반복 %CV, 참조 장비 대비 Bland-Altman.
