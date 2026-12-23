namespace CellCounting.Services;

/// <summary>연결할 수 있는 카메라 한 대.</summary>
public sealed record CameraDevice(string Name, string Serial);

/// <summary>
/// 측정 화면이 쓰는 카메라. 실제 구현은 <see cref="BaslerCamera"/> 이고, 테스트에서는 가짜로 바꿔 끼운다.
/// 열려 있는 동안 계속 촬영하며, 프레임은 BGR24 버퍼로 넘긴다.
/// </summary>
public interface ICameraSource : IDisposable
{
    /// <summary>지금 연결할 수 있는 카메라 목록. 드라이버가 없거나 찾지 못하면 빈 목록.</summary>
    IReadOnlyList<CameraDevice> Find();
    bool IsOpen { get; }
    /// <summary>열려 있는 카메라의 이름(모델명과 일련번호).</summary>
    string Name { get; }
    /// <summary>카메라를 열고 연속 촬영을 시작한다. serial 이 null 이면 처음 찾은 카메라.</summary>
    void Open(string? serial = null);
    void Close();

    /// <summary>
    /// 미리보기용 프레임을 만들지 묻는다(촬영 스레드에서 호출). false 를 돌려주면 그 프레임은 변환하지 않고 버린다.
    /// 화면이 앞 프레임을 아직 그리는 중일 때 쓸데없는 변환을 건너뛰기 위한 것이다.
    /// </summary>
    Func<bool>? PreviewWanted { get; set; }
    /// <summary>미리보기 프레임(촬영 스레드에서 호출).</summary>
    event Action<ImageUtils.RgbBuffer>? FrameArrived;
    /// <summary>케이블이 빠지는 등 연결이 끊겼을 때(촬영 스레드에서 호출).</summary>
    event Action? ConnectionLost;

    /// <summary>호출한 뒤에 찍힌 첫 프레임을 돌려준다.</summary>
    Task<ImageUtils.RgbBuffer> CaptureAsync(int timeoutMs = 5000);

    /// <summary>
    /// 주기 촬영을 시작한다. intervalMs 간격으로 찍힌 프레임을 하나도 빼지 않고 순서대로 onFrame 에 넘긴다(촬영 스레드에서 호출).
    /// 넘긴 프레임 버퍼는 받는 쪽 것이다(프레임마다 다른 버퍼이며, 다 쓰면 FrameBuffers.Return 으로 돌려줄 수 있다).
    /// 주기 촬영 중에는 미리보기 프레임을 보내지 않는다. onFrame 은 빨리 돌아와야 한다(오래 붙잡으면 다음 프레임을 놓친다).
    /// 반환값은 카메라가 실제로 찍는 주기(ms). 카메라가 프레임 속도를 직접 맞추지 못하면 NaN 이고,
    /// 그때는 들어오는 프레임 중 주기에 맞는 것만 골라 넘긴다(주기가 카메라 프레임 간격만큼 흔들린다).
    /// </summary>
    double StartSequence(double intervalMs, Action<ImageUtils.RgbBuffer> onFrame);
    /// <summary>주기 촬영을 끝내고 평소의 연속 촬영으로 돌아간다.</summary>
    void StopSequence();
    /// <summary>마지막 주기 촬영에서 카메라 쪽에서 놓친 프레임 수(전송 오류, 버퍼 넘침).</summary>
    int LostFrames { get; }

    /// <summary>노출 시간(µs). 읽을 수 없으면 NaN. 쓰면 카메라가 허용하는 값으로 맞춰진다.</summary>
    double ExposureUs { get; set; }
    /// <summary>게인(카메라 단위, 보통 dB). 읽을 수 없으면 NaN.</summary>
    double Gain { get; set; }
}
