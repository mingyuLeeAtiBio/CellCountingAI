using System.Runtime.InteropServices;

namespace CellCounting.Services;

/// <summary>
/// 이 PC 의 그래픽 장치 목록(DXGI 순서). DirectML 의 장치 번호가 이 순서를 따른다.
/// 노트북은 0번이 내장 그래픽인 경우가 많아, 번호를 0 으로 고정하면 외장 GPU 를 두고 내장 그래픽으로 추론하게 된다.
/// </summary>
public static class GpuAdapters
{
    public sealed record Adapter(int Index, string Name, long DedicatedMemoryBytes, bool IsSoftware);

    /// <summary>장치 목록. 조회에 실패하면 빈 목록.</summary>
    public static IReadOnlyList<Adapter> List()
    {
        var list = new List<Adapter>();
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var factory) < 0 || factory is null) return list;
            try
            {
                for (uint i = 0; factory.EnumAdapters1(i, out var adapter) >= 0 && adapter != null; i++)
                {
                    try
                    {
                        if (adapter.GetDesc1(out var d) >= 0)
                            list.Add(new Adapter((int)i, d.Description ?? "", (long)(ulong)d.DedicatedVideoMemory, (d.Flags & 2) != 0));
                    }
                    finally { Marshal.ReleaseComObject(adapter); }
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch { /* DXGI 를 쓸 수 없는 환경 → 빈 목록 */ }
        return list;
    }

    /// <summary>
    /// 추론에 쓸 장치를 고른다: 소프트웨어 장치를 빼고 전용 메모리가 가장 큰 것.
    /// 같으면 앞 번호. 고를 것이 없으면 null.
    /// </summary>
    public static Adapter? PickFastest(IReadOnlyList<Adapter> adapters) =>
        adapters.Where(a => !a.IsSoftware).OrderByDescending(a => a.DedicatedMemoryBytes).ThenBy(a => a.Index).FirstOrDefault();

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1? factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    // 메서드 순서가 곧 COM 호출 순서다. 쓰지 않는 자리도 지우면 안 된다.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1? adapter);
        void IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }
}
