using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

public class GpuAdapterTests
{
    private static GpuAdapters.Adapter A(int i, string name, long mb, bool soft = false) => new(i, name, mb * 1024 * 1024, soft);

    [Fact]
    public void PickFastest_PrefersLargestDedicatedMemory_NotTheFirstAdapter()
    {
        var picked = GpuAdapters.PickFastest([A(0, "Intel UHD", 128), A(1, "RTX", 8000), A(2, "Microsoft Basic Render Driver", 0, soft: true)]);
        Assert.Equal(1, picked!.Index);
    }

    [Fact]
    public void PickFastest_SkipsSoftwareAdapter_AndKeepsFirstOnTie()
    {
        Assert.Equal(0, GpuAdapters.PickFastest([A(0, "A", 4000), A(1, "B", 4000)])!.Index);
        Assert.Null(GpuAdapters.PickFastest([A(0, "Microsoft Basic Render Driver", 9000, soft: true)]));
        Assert.Null(GpuAdapters.PickFastest([]));
    }

    [Fact]
    public void List_DoesNotThrow()
    {
        var list = GpuAdapters.List();
        Assert.All(list, a => Assert.True(a.Index >= 0));
    }
}
