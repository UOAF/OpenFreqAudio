using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenFreqAudio.TerrainSampling;

namespace OpenFreqAudio.Tests;

/// <summary>
/// Tests for <see cref="DEMReader"/>, which holds a pointer into the mapped file.
/// </summary>
/// <remarks>
/// Other tests must not map files while these run, or Windows could map one at the address that we check.
/// </remarks>
[Collection(nameof(DEMReaderTests))]
public unsafe class DEMReaderTests
{
    /// <summary>Writes a 4x4 map whose samples are 0 to 15, row by row</summary>
    private static string WriteMap(TempDir dir)
    {
        string path = Path.Combine(dir.Path, "map.raw");
        short[] samples = Enumerable.Range(0, 16).Select(i => (short)i).ToArray();
        File.WriteAllBytes(path, MemoryMarshal.AsBytes(samples.AsSpan()).ToArray());
        return path;
    }

    [Fact]
    public void Sample_ReadsRowMajor_AndChecksBounds()
    {
        using var dir = new TempDir();
        using var reader = new DEMReader(WriteMap(dir), 4, 4);

        Assert.Equal(6, reader.Sample(2, 1));
        Assert.Equal(15, reader.Sample(15L));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Sample(16L));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Sample(-1L));
    }

    [Fact]
    public void Dispose_UnmapsTheView()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        var reader = new DEMReader(WriteMap(dir), 4, 4);
        nint address = (nint)reader.Data;
        Assert.True(IsMapped(address));

        reader.Dispose();

        Assert.False(IsMapped(address));
    }

    [Fact]
    public void WithoutDispose_TheFinalizerUnmapsTheView()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        nint address = OpenAndDrop(WriteMap(dir));
        Assert.True(IsMapped(address));

        // The first collection runs our finalizer, which releases the pointer.
        // Then the view's own finalizer can unmap the view.
        for (int i = 0; i < 2; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(IsMapped(address));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint OpenAndDrop(string path) => (nint)new DEMReader(path, 4, 4).Data;

    // File deletes cannot show that a view is unmapped.
    // Windows lets us delete a file whose view is still mapped, once its handles are closed.
    private static bool IsMapped(nint address)
    {
        const uint memMapped = 0x40000;
        VirtualQuery(address, out var info, (nuint)Marshal.SizeOf<MemoryBasicInformation>());
        return info.Type == memMapped;
    }

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint address, out MemoryBasicInformation info, nuint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }
}

[CollectionDefinition(nameof(DEMReaderTests), DisableParallelization = true)]
public class DEMReaderTestsCollection;
