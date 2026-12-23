namespace CellCounting.Services;

/// <summary>
/// 파일·폴더 선택 창의 용도별 식별자. Windows 는 이 값마다 마지막으로 연 폴더를 따로 기억한다.
/// 지정하지 않으면 앱의 모든 선택 창이 한 폴더를 공유해서, 이미지를 추가한 뒤 프로젝트를 열면 이미지 폴더가 뜬다.
/// </summary>
public static class DialogIds
{
    public static readonly Guid Project = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a01");        // 프로젝트 열기·저장
    public static readonly Guid LabelImages = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a02");    // 모델 만들기: 학습 이미지 추가
    public static readonly Guid MeasureImages = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a03");  // 측정: 이미지·폴더 추가
    public static readonly Guid Model = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a04");          // ONNX 모델 선택
    public static readonly Guid Dataset = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a05");        // 데이터셋 내보내기 폴더, data.yaml
    public static readonly Guid TrainOutput = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a06");    // 학습 결과 폴더
    public static readonly Guid Python = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a07");         // python.exe
    public static readonly Guid Capture = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a09");        // 촬영 이미지 저장 폴더
    public static readonly Guid Results = new("6f1c2a54-8f0b-4d57-9a31-2b6f6f0c1a08");        // 측정 결과 CSV 저장
}
