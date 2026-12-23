using System.Collections.Concurrent;

namespace CellCounting.Services;

/// <summary>
/// 카메라 프레임용 큰 버퍼(한 장 약 15MB)를 돌려 쓴다. 주기 촬영은 초당 수백 MB 를 새로 잡게 되는데,
/// 큰 배열은 가비지 수집이 늦게 치워서 그대로 두면 프로그램 메모리가 몇 GB 까지 부풀어 오른다.
/// 빌려 간 쪽이 다 쓴 뒤 돌려주면 다음 프레임이 그 버퍼를 다시 쓴다. 돌려주지 않아도 문제는 없다(가비지 수집이 치운다).
/// </summary>
public static class FrameBuffers
{
    private const int MaxKept = 24;
    private static readonly ConcurrentBag<byte[]> Free = [];

    public static byte[] Rent(int size)
    {
        while (Free.TryTake(out var b))
            if (b.Length == size) return b;   // 크기가 다른 것(해상도를 바꾼 뒤 남은 것)은 버린다
        return GC.AllocateUninitializedArray<byte>(size);
    }

    /// <summary>다 쓴 버퍼를 돌려준다. 돌려준 뒤에는 그 버퍼를 읽거나 쓰면 안 된다.</summary>
    public static void Return(byte[] buffer)
    {
        if (Free.Count < MaxKept) Free.Add(buffer);
    }
}
