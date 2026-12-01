using System.IO.MemoryMappedFiles;
using Microsoft.Extensions.Logging;

namespace OpenFreqAudio.TerrainSampling;

/// <summary>
/// A heightmap cell that BMS levels (flattens) when it loads the terrain,
/// and the cell's height after leveling, in feet.
/// </summary>
/// <param name="X">Heightmap column</param>
/// <param name="Y">Heightmap row</param>
public readonly record struct LevelingRecord(int X, int Y, short HeightFeet);

/// <summary>
/// Memory-maps a BMS map file of int16 samples:
/// the terrain heightmap ("digital elevation map" - DEM), or the water map.
/// We expect the heightmap to be very large (32768^2 Int16),
/// so let the OS page it in and out for us on demand
/// instead of keeping the entire thing resident.
/// </summary>
/// <remarks>
/// We get the view's pointer once, when we open the file, and release it in <see cref="Dispose"/>.
/// So a read takes no handle reference, and costs one bounds check.
/// But a read after Dispose reads unmapped memory, which crashes the process.
/// So do not dispose a reader while another thread can still read it.
/// </remarks>
public unsafe class DEMReader : IDisposable
{
    private readonly MemoryMappedFile mmf;
    private readonly MemoryMappedViewAccessor accessor;
    private readonly Int16* data;
    private readonly long count;
    // 1 while we hold the view's pointer
    private int holdsPointer;
    public readonly int Width;
    public readonly int Height;

    public DEMReader(string path, int width, int height)
    {
        this.Width = width;
        this.Height = height;
        count = (long)width * height;

        mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        try
        {
            accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (accessor.SafeMemoryMappedViewHandle.ByteLength < (ulong)count * 2)
            {
                throw new ArgumentOutOfRangeException($"{path} does not have enough bytes to be {width}x{height}");
            }
            byte* p = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            holdsPointer = 1;
            data = (Int16*)(p + accessor.PointerOffset);
        }
        catch
        {
            accessor?.Dispose();
            mmf.Dispose();
            GC.SuppressFinalize(this);
            throw;
        }
    }

    public Int16 Sample(int x, int y)
    {
        return Sample((long)y * Width + x);
    }

    /// <summary>
    /// Sample by row-major index.
    /// </summary>
    /// <remarks>Helpful for traversing a row without multiplying y * width each time</remarks>
    public Int16 Sample(long offset)
    {
        if ((ulong)offset >= (ulong)count) throw new ArgumentOutOfRangeException(nameof(offset));
        return data[offset];
    }

    /// <summary>
    /// The samples, row by row, for fast bulk reads with no bounds checks (when building the pyramid).
    /// Valid until <see cref="Dispose"/>.
    /// </summary>
    internal Int16* Data => data;

    public void Dispose()
    {
        ReleasePointer();
        accessor.Dispose();
        mmf.Dispose();
        GC.SuppressFinalize(this);
    }

    // While we hold the pointer, the view's own finalizer cannot unmap it.
    // So if nobody disposes this reader, release the pointer here, and let that finalizer unmap the view.
    ~DEMReader() => ReleasePointer();

    private void ReleasePointer()
    {
        if (Interlocked.Exchange(ref holdsPointer, 0) == 1)
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }
}

/// <summary>
/// A level of the pyramid, where each is half the resolution of the previous
/// </summary>
class Level
{
    public int width;
    public int height;
    public Int16[] samples;

    public Level(int w, int h)
    {
        width = w;
        height = h;
        samples = new short[width * height];
    }
}

/// <summary>
/// A max-value quadtree pyramid.
/// 
/// At the bottom is the actual memory-mapped heightmap file from BMS.
/// Each layer above is a lower-res copy of the previous layer.
/// Eventually we reach the top, where we have a single pixel
/// representing the max height of the whole terrain.
/// 
/// This lets us do adaptive sampling! (<see cref="SampleProfile"/>)
/// When both antennas (and the Fresnel zone between them) are far above the terrain,
/// we sample sparsely. But when any of those drops below the max height,
/// we descend a level, 2x larger, so each pixel is split into 4 subpixels.
/// We break our path into the segments that cross those subpixels, and we sample again.
/// The result is a terrain profile that's only detailed where we need it.
/// 
/// A naive implementation would do this all the way down, from the 1 pixel of the base heightmap,
/// growing by a factor of two each time. But the bottom layers start to get real big!
/// Assuming a 32768^2 base heightmap (2 GB), half that size would still be 512 MB,
/// and half that 128 MB. Instead, skip some levels until the first above the base heightmap
/// is 32x smaller. Now it's only 2 MB, and when we subdivide it,
/// we still only have to walk at most 32 pixels of the base heightmap.
///
/// BMS does not use the heights in the heightmap file as they are.
/// "Flattening" or "leveling" terrain (e.g. for airbases) is done from polygons,
/// then sea/river/lakebeds are raised to water level from a separate water map.
/// To represent this compactly (it's the memory, stupid!),
/// - Leveled heights go in a sparse overlay of 32x32 blocks, one for each L1 cell that applies leveling.
/// - The water map stays a separate file, which we map like the heightmap.
/// - Each L1 cell has a 16-bit word that tells us where to find its heights (see <see cref="L1Word"/>).
/// </summary>
/// <seealso cref="https://en.wikipedia.org/wiki/Quadtree"/>
public sealed class HeightPyramid : IDisposable
{
    // Each L1 cell covers 32x32 base cells, and each overlay block covers one L1 cell.
    private const int BlockShift = 5;
    private const int BlockSize = 1 << BlockShift;
    private const int BlockCells = BlockSize * BlockSize;

    private readonly DEMReader map;
    private readonly List<Level> levels;
    private readonly int l1Width;
    private readonly ushort[] l1Words;
    private readonly short[] overlay;
    private readonly DEMReader? water;
    private readonly int waterWidth;
    // Each water map pixel covers waterRatio x waterRatio base cells.
    private readonly int waterRatio;

    /// <summary>
    /// The 16-bit word for each L1 cell.
    /// </summary>
    /// <remarks>
    /// Bits 0-13 hold the overlay block index + 1, or 0 if the cell has no leveling.
    /// Bits 14-15 hold the <see cref="WaterClass"/> of the cell's base cells.
    /// So a zeroed array means "no leveling and dry".
    /// </remarks>
    internal static class L1Word
    {
        public const int BlockMask = 0x3FFF;
        public const int WaterShift = 14;

        public static int Block(ushort word) => word & BlockMask;
        public static WaterClass Water(ushort word) => (WaterClass)(word >> WaterShift);
        public static ushort Pack(int block, WaterClass water) => (ushort)(block | ((int)water << WaterShift));
    }

    /// <summary>
    /// Which base cells of an L1 cell are water.
    /// BMS calls a cell water when its water surface is at or above its leveled ground height.
    /// </summary>
    internal enum WaterClass
    {
        Dry = 0,
        AllWater = 1,
        Mixed = 2,
    }

    /// <summary>
    /// The most overlay blocks that the 14-bit block index in <see cref="L1Word"/> can address.
    /// </summary>
    internal const int MaxOverlayBlocks = L1Word.BlockMask;

    /// <param name="path">The BMS heightmap file, int16 feet</param>
    /// <param name="width">Heightmap columns</param>
    /// <param name="height">Heightmap rows</param>
    /// <param name="waterPath">
    /// The BMS water map file, int16 feet. It must be square,
    /// and the heightmap size must be a multiple of the water map size.
    /// If null, no cell is water.
    /// </param>
    /// <param name="leveling">
    /// Leveled heights to apply over the file, in BMS order.
    /// If a cell has more than one record, the last one wins.
    /// </param>
    /// <param name="logger">Logs problems that let us load the map without leveling</param>
    public static HeightPyramid FromFile(string path, int width, int height,
        string? waterPath = null, IReadOnlyList<LevelingRecord>? leveling = null, ILogger? logger = null)
    {
        return new HeightPyramid(path, width, height, waterPath, leveling, logger);
    }

    // Expensive construction hidden behind a factory method
    private HeightPyramid(string path, int width, int height,
        string? waterPath, IReadOnlyList<LevelingRecord>? leveling, ILogger? logger)
    {
        // Make the first pyramid level 32x smaller.
        // (For the 2 GB BMS heightmaps, this gives us a 2MB map, with each pixel mapping ~1km)
        if (width < BlockSize || height < BlockSize)
        {
            throw new InvalidDataException($"{path} is an absurdly small height map ({width}x{height})");
        }

        map = new DEMReader(path, width, height);
        try
        {
            levels = new List<Level>();
            // We want to round the dimensions up - for a 63-pixel map,
            // we want two subsamples [0, 32) and [32, 63).
            l1Width = (width + BlockSize - 1) / BlockSize;
            var l1h = (height + BlockSize - 1) / BlockSize;
            l1Words = new ushort[l1Width * l1h];

            if (waterPath != null)
            {
                (water, waterWidth, waterRatio) = OpenWaterMap(waterPath, width, height);
            }

            unsafe
            {
                overlay = BuildOverlay(map.Data, leveling, logger);
                levels.Add(BuildL1(map.Data, l1h));
            }
        }
        catch
        {
            water?.Dispose();
            map.Dispose();
            throw;
        }

        // Then for each subsequent level, go down 2x until we have a single pixel
        // that's "the max height of the entire map"
        var prev = levels.Last();
        while (prev.width > 1 || prev.height > 1)
        {
            var pw = prev.width;
            var ph = prev.height;
            var ps = prev.samples;
            // ceil() dimensions again, see above.
            var nw = (pw + 1) / 2;
            var nh = (ph + 1) / 2;

            Level next = new Level(nw, nh);
            int idx = 0;
            for (int blockY = 0; blockY < ph; blockY += 2)
            {
                for (int blockX = 0; blockX < pw; blockX += 2)
                {
                    Int16 acc = Int16.MinValue;
                    for (int y = blockY; y < blockY + 2 && y < ph; ++y)
                    {
                        int yOff = y * pw;
                        for (int x = blockX; x < blockX + 2 && x < pw; ++x)
                        {
                            acc = Math.Max(acc, ps[yOff + x]);
                        }
                    }
                    next.samples[idx++] = acc;
                }
            }
            levels.Add(next);
            prev = next;
        }
    }

    /// <summary>
    /// Opens the water map. BMS stores it at a lower resolution than the heightmap.
    /// </summary>
    private static (DEMReader samples, int width, int ratio) OpenWaterMap(string path, int width, int height)
    {
        long bytes = new FileInfo(path).Length;
        int waterWidth = (int)Math.Sqrt(bytes / 2);
        if (waterWidth == 0 || (long)waterWidth * waterWidth * 2 != bytes)
        {
            throw new InvalidDataException($"{path} is not a square map of int16 samples ({bytes} bytes)");
        }
        if (width != height || width % waterWidth != 0)
        {
            throw new InvalidDataException(
                $"The {width}x{height} heightmap is not a multiple of the {waterWidth}x{waterWidth} water map {path}");
        }

        return (new DEMReader(path, waterWidth, waterWidth), waterWidth, width / waterWidth);
    }

    /// <summary>
    /// Copies each 32x32 block that has leveling from the raw map, then writes the leveled heights over it.
    /// Also writes each block's index into its L1 word.
    /// </summary>
    private unsafe short[] BuildOverlay(Int16* data, IReadOnlyList<LevelingRecord>? leveling, ILogger? logger)
    {
        if (leveling == null || leveling.Count == 0) return [];

        var blockCells = new List<int>();
        foreach (var record in leveling)
        {
            if ((uint)record.X >= (uint)Width || (uint)record.Y >= (uint)Height)
            {
                throw new ArgumentOutOfRangeException(nameof(leveling),
                    $"Leveling record {record} is outside the {Width}x{Height} map");
            }
            int cell = L1Cell(record.X, record.Y);
            if (l1Words[cell] != 0) continue;
            if (blockCells.Count == MaxOverlayBlocks)
            {
                logger?.LogError("Terrain leveling needs more than {MaxBlocks} blocks. Loading terrain without leveling.",
                    MaxOverlayBlocks);
                Array.Clear(l1Words);
                return [];
            }
            blockCells.Add(cell);
            l1Words[cell] = L1Word.Pack(blockCells.Count, WaterClass.Dry);
        }

        var result = new short[blockCells.Count * BlockCells];
        for (int i = 0; i < blockCells.Count; i++)
        {
            int blockX = blockCells[i] % l1Width * BlockSize;
            int blockY = blockCells[i] / l1Width * BlockSize;
            // Blocks on the right and bottom edges can be partial.
            // Nothing reads their cells past the edge, since sampling clamps to the map.
            int rowLength = Math.Min(BlockSize, Width - blockX);
            int yEnd = Math.Min(blockY + BlockSize, Height);
            for (int y = blockY; y < yEnd; y++)
            {
                new ReadOnlySpan<short>(data + (long)y * Width + blockX, rowLength)
                    .CopyTo(result.AsSpan(i * BlockCells + ((y - blockY) << BlockShift)));
            }
        }

        foreach (var record in leveling)
        {
            result[OverlayIndex(l1Words[L1Cell(record.X, record.Y)], record.X, record.Y)] = record.HeightFeet;
        }
        return result;
    }

    /// <summary>
    /// Builds the first pyramid level, and the water class bits of the L1 words.
    /// Each L1 sample is the max of the merged heights (leveled ground, raised to the water surface)
    /// at the corners of the 32x32 heightmap cells in its block.
    /// </summary>
    /// <remarks>
    /// This is the expensive level — it touches every base heightmap sample.
    /// Read through the raw pointers, with no bounds check for each sample,
    /// and parallelize over output rows.
    /// Each (bx,by) cell writes a distinct samples[] and l1Words[] index, so no locking is needed.
    /// A second pass reads the samples of the next blocks, after the first pass writes every L1 word.
    /// Individual lookups elsewhere go through DEMReader.Sample, which checks bounds.
    /// (The coarser levels are tiny and stay serial.)
    /// </remarks>
    private unsafe Level BuildL1(Int16* data, int l1h)
    {
        int width = Width;
        int height = Height;
        int l1w = l1Width;
        var l1 = new Level(l1w, l1h);
        IntPtr basePtr = (IntPtr)data;
        Parallel.For(0, l1h, by =>
        {
            Int16* raw = (Int16*)basePtr;
            // Each water pixel under a block covers columns [segmentEnd[k - 1], segmentEnd[k]) of the block.
            int* segmentEnd = stackalloc int[BlockSize];
            int* segmentWaterX = stackalloc int[BlockSize];
            short* waterPtr = water == null ? null : water.Data;
            fixed (short* overlayPtr = overlay)
            {
                int blockY = by * BlockSize;
                int yEnd = Math.Min(blockY + BlockSize, height);
                for (int bx = 0; bx < l1w; bx++)
                {
                    int cell = by * l1w + bx;
                    int blockX = bx * BlockSize;
                    int rowLength = Math.Min(BlockSize, width - blockX);
                    int block = L1Word.Block(l1Words[cell]);

                    int segments = 0;
                    if (waterPtr != null)
                    {
                        for (int i = 0; i < rowLength; i = segmentEnd[segments++])
                        {
                            int waterX = (blockX + i) / waterRatio;
                            segmentWaterX[segments] = waterX;
                            segmentEnd[segments] = Math.Min(rowLength, (waterX + 1) * waterRatio - blockX);
                        }
                    }

                    // The leveled heights of the square's rows, from the overlay block or the raw map
                    Int16* ground;
                    int stride;
                    if (block == 0)
                    {
                        ground = raw + (long)blockY * width + blockX;
                        stride = width;
                    }
                    else
                    {
                        ground = overlayPtr + (block - 1) * BlockCells;
                        stride = BlockSize;
                    }

                    // Max of the merged heights (max(ground, water), as in BMS)
                    // of the 32x32 heightmap square with corner (blockX, blockY).
                    Int16 acc = Int16.MinValue;
                    bool anyWater = false;
                    bool allWater = true;
                    for (int y = blockY; y < yEnd; ++y, ground += stride)
                    {
                        if (waterPtr == null)
                        {
                            for (int i = 0; i < rowLength; ++i) acc = Math.Max(acc, ground[i]);
                            continue;
                        }

                        short* waterRow = waterPtr + (long)(y / waterRatio) * waterWidth;
                        for (int k = 0, i = 0; k < segments; ++k)
                        {
                            short w = waterRow[segmentWaterX[k]];
                            for (; i < segmentEnd[k]; ++i)
                            {
                                short h = ground[i];
                                bool wet = w >= h;
                                acc = Math.Max(acc, Math.Max(h, w));
                                anyWater |= wet;
                                allWater &= wet;
                            }
                        }
                    }
                    l1.samples[cell] = acc;
                    if (anyWater)
                    {
                        l1Words[cell] = L1Word.Pack(block, allWater ? WaterClass.AllWater : WaterClass.Mixed);
                    }
                }
            }
        });

        // Add the samples of the next blocks that are corners of this block's cells.
        // For example, with 4x4 blocks:
        //
        //   o o o o +      o = samples that the block owns (4×4)
        //   o o o o +      + = samples of the next blocks that are corners
        //   o o o o +          of the block's cells
        //   o o o o +
        //   + + + + +      4×4 cells → 5×5 corner samples
        //
        // SampleNativeFeet is safe to call since all L1 words are written above.
        // Each block writes only its own L1 sample, and reads only heightmap samples.
        Parallel.For(0, l1h, by =>
        {
            int nextY = (by + 1) * BlockSize;
            for (int bx = 0; bx < l1w; bx++)
            {
                int nextX = (bx + 1) * BlockSize;
                int cell = by * l1w + bx;
                short acc = l1.samples[cell];
                if (nextY < height)
                {
                    int xEnd = Math.Min(nextX, width - 1);
                    for (int x = bx * BlockSize; x <= xEnd; x++) acc = Math.Max(acc, SampleNativeFeet(x, nextY));
                }
                if (nextX < width)
                {
                    int yEnd = Math.Min(nextY, height);
                    for (int y = by * BlockSize; y < yEnd; y++) acc = Math.Max(acc, SampleNativeFeet(nextX, y));
                }
                l1.samples[cell] = acc;
            }
        });
        return l1;
    }

    public const double FeetToMeters = 0.3048;

    public int Width => map.Width;
    public int Height => map.Height;

    /// <summary>
    /// Clamped native-resolution sample, int16 feet.
    /// This is the height that BMS uses: the file's height, leveled,
    /// then raised to the water surface where there is water.
    /// </summary>
    public short SampleNativeFeet(int x, int y)
    {
        x = Math.Clamp(x, 0, map.Width - 1);
        y = Math.Clamp(y, 0, map.Height - 1);
        ushort word = l1Words[L1Cell(x, y)];
        WaterClass waterClass = L1Word.Water(word);
        // Every merged height in an all-water cell is the water height, so we can skip the ground read.
        if (waterClass == WaterClass.AllWater) return WaterAt(x, y);
        short ground = LeveledAt(x, y, word);
        return waterClass == WaterClass.Mixed ? Math.Max(ground, WaterAt(x, y)) : ground;
    }

    /// <summary>
    /// The height of the ground at a fractional position, in feet.
    /// <paramref name="x"/> is the column, and <paramref name="y"/> is the row.
    /// </summary>
    /// <remarks>
    /// Like BMS, we run bilinear sampling from the 4 corners of the cell.
    /// Clamp edges.
    /// </remarks>
    public double SampleFeet(double x, double y)
    {
        int col = (int)Math.Floor(x);
        int row = (int)Math.Floor(y);
        return CornersOf(col, row).HeightAt(x - col, y - row);
    }

    /// <summary>The merged heights at the corners of a cell, with the corners clamped to the map</summary>
    private CellCorners CornersOf(int col, int row) => new(
        SampleNativeFeet(col, row), SampleNativeFeet(col + 1, row),
        SampleNativeFeet(col, row + 1), SampleNativeFeet(col + 1, row + 1));

    /// <summary>
    /// The heights, in feet, at the corners of a heightmap cell:
    /// A at (col, row), B at (col + 1, row), C at (col, row + 1), and D at (col + 1, row + 1).
    /// </summary>
    private readonly record struct CellCorners(double A, double B, double C, double D)
    {
        /// <summary>
        /// The bilinear height at fraction <paramref name="s"/> of the cell along its row,
        /// and fraction <paramref name="t"/> along its column
        /// </summary>
        public double HeightAt(double s, double t)
        {
            double top = A + s * (B - A);
            double bottom = C + s * (D - C);
            return top + t * (bottom - top);
        }

        /// <summary>
        /// The highest point of the surface on the line from (s0, t0) to (s1, t1) in this cell.
        /// </summary>
        /// <returns>The fraction r of the way along the line, and the height there</returns>
        /// <remarks>
        /// s and t change linearly along the line, so the height is a quadratic in r.
        /// Its max is at one end of the line, or at the vertex when the quadratic curves down.
        /// </remarks>
        public (double r, double height) MaxOnLine(double s0, double t0, double s1, double t1)
        {
            double ds = s1 - s0;
            double dt = t1 - t0;
            (double r, double height) best = (0.0, HeightAt(s0, t0));
            double end = HeightAt(s1, t1);
            if (end > best.height) best = (1.0, end);

            // The height is A + (B - A)s + (C - A)t + twist·s·t,
            // so along the line it is h(0) + slope·r + twist·ds·dt·r².
            double twist = A - B - C + D;
            double curve = twist * ds * dt;
            if (curve < 0)
            {
                double slope = (B - A) * ds + (C - A) * dt + twist * (s0 * dt + t0 * ds);
                double r = -slope / (2 * curve);
                if (r > 0 && r < 1)
                {
                    double h = HeightAt(s0 + r * ds, t0 + r * dt);
                    if (h > best.height) best = (r, h);
                }
            }
            return best;
        }
    }

    /// <summary>
    /// Tells if the clamped sample at (x, y) is water, and gives the height of the water surface.
    /// </summary>
    /// <remarks>
    /// Like BMS, we call a cell water when the water map is at or above the leveled ground.
    /// That includes the sea, lakes, rivers and lagoons, at any surface height.
    /// Dry land below sea level is not water.
    /// </remarks>
    /// <param name="surfaceFeet">The height of the water surface, or 0 if the cell is not water</param>
    public bool TryGetWaterSurface(int x, int y, out short surfaceFeet)
    {
        x = Math.Clamp(x, 0, map.Width - 1);
        y = Math.Clamp(y, 0, map.Height - 1);
        ushort word = l1Words[L1Cell(x, y)];
        WaterClass waterClass = L1Word.Water(word);
        if (waterClass != WaterClass.Dry)
        {
            short surface = WaterAt(x, y);
            if (waterClass == WaterClass.AllWater || surface >= LeveledAt(x, y, word))
            {
                surfaceFeet = surface;
                return true;
            }
        }
        surfaceFeet = 0;
        return false;
    }

    /// <summary>Tells if the clamped sample at (x, y) is water.</summary>
    /// <seealso cref="TryGetWaterSurface"/>
    public bool IsWater(int x, int y) => TryGetWaterSurface(x, y, out _);

    /// <summary>The ground height after leveling, before the water merge</summary>
    private short LeveledAt(int x, int y, ushort word) =>
        L1Word.Block(word) == 0 ? map.Sample(x, y) : overlay[OverlayIndex(word, x, y)];

    private short WaterAt(int x, int y) => water!.Sample((long)(y / waterRatio) * waterWidth + x / waterRatio);

    private int L1Cell(int x, int y) => (y >> BlockShift) * l1Width + (x >> BlockShift);

    private static int OverlayIndex(ushort word, int x, int y) =>
        (L1Word.Block(word) - 1) * BlockCells + ((y & (BlockSize - 1)) << BlockShift) + (x & (BlockSize - 1));

    /// <summary>How many 32x32 blocks have leveling</summary>
    public int OverlayBlockCount => overlay.Length / BlockCells;

    /// <summary>
    /// The RAM, in bytes, that leveling and water add to the pyramid.
    /// The water map is a mapped file, like the heightmap, so it is not in this count.
    /// </summary>
    public (long Overlay, long L1Words) LevelingAndWaterBytes =>
        ((long)overlay.Length * sizeof(short), (long)l1Words.Length * sizeof(ushort));

    internal int LevelCount => levels.Count;

    /// <summary>
    /// The max ground height, in feet, in the pyramid cell at the given level that covers base cell (x, y).
    /// This includes the corners of its heightmap cells on the next blocks (see <see cref="BuildL1"/>).
    /// </summary>
    internal short MaxAt(int level, int x, int y)
    {
        Level lvl = levels[level];
        int shift = BlockShift + level;
        return lvl.samples[(y >> shift) * lvl.width + (x >> shift)];
    }

    internal WaterClass WaterClassAt(int x, int y) => L1Word.Water(l1Words[L1Cell(x, y)]);

    /// <summary>How many L1 cells have no water, only water, or both</summary>
    public (int dry, int allWater, int mixed) CountWaterClasses()
    {
        int dry = 0, allWater = 0, mixed = 0;
        foreach (ushort word in l1Words)
        {
            switch (L1Word.Water(word))
            {
                case WaterClass.Dry: dry++; break;
                case WaterClass.AllWater: allWater++; break;
                default: mixed++; break;
            }
        }
        return (dry, allWater, mixed);
    }

    /// <summary>
    /// Traverse our max-pyramid. Returns a terrain profile sampled along the path from
    /// (ax, ay) to (bx, by).
    /// Samples are dense (i.e. native heightmap resolution) where terrain nears the first Fresnel zone,
    /// and sparse where it clears.
    ///
    /// The remaining args are used to calculate the Fresnel zone.
    /// Horizontal coordinates (ax,ay) and (bx,by) are native DEM pixels.
    /// The other parameters are used to calculate the Fresnel zone - the *altM give altitude in meters,
    /// wavelength is that of the frequency in meters,
    /// rEffM is the effective radius of the earth in meters
    /// (this changes based on diffraction coefficients, which changes based on altitude!),
    /// and cellSizeM is the width of each heightmap pixel, in meters.
    /// txAltM/rxAltM/wavelength/rEffM/cellSizeM are meters.
    /// </summary>
    /// <returns>
    /// Distances are in horizontal meters from TX, and elevation is meters ASL.
    /// (Curvature is not included; the diffraction model handles this.)
    /// If allClear is set, assume terrain is outside the Fresnel zone.
    /// </returns>
    public (List<(double dist, double elev)> profile, bool allClear) SampleProfile(
        double ax, double ay, double bx, double by,
        double txAltM, double rxAltM, double wavelength, double rEffM, double cellSizeM)
    {
        // An arbitrary small epsilon used to skip line subsegments that just kiss a subpixel.
        const double EPS = 1e-9;
        double dx = bx - ax;
        double dy = by - ay;
        double D = Math.Sqrt(dx * dx + dy * dy) * cellSizeM; // horizontal path length, meters

        var profile = new List<(double dist, double elev)>();

        // Get the elevation at the given location in meters.
        double GroundAt(double px, double py) => SampleFeet(px, py) * FeetToMeters;

        if (D < 1.0)
        {
            profile.Add((0.0, GroundAt(ax, ay)));
            return (profile, true);
        }

        double bulge = D * D / (2.0 * rEffM); // coefficient for below
        // Along our path t = [0, 1],the line-of-sight height from Earth curvature
        // (from 0ft MSL, not AGL)
        double LosHeight(double t) => txAltM + (rxAltM - txAltM) * t - bulge * t * (1.0 - t);
        // Get the lowest point along the LosHeight parabola:
        double tStar = 0.5 - rEffM * (rxAltM - txAltM) / (D * D);
        double LosMin(double t0, double t1) => LosHeight(Math.Clamp(tStar, t0, t1));
        // The fattest first Fresnel zone radius in the [t0, t1] segment of the LosHeight arc.
        double F1Max(double t0, double t1)
        {
            double tc = Math.Clamp(0.5, t0, t1);
            return Math.Sqrt(wavelength * D * tc * (1.0 - tc));
        }

        bool hadNativeDescent = false;

        // Amanatides–Woo DDA over native cells for the [t0, t1] segment.
        // For each cell that the ray crosses, add the highest point of the ground on the ray in that cell.
        void NativeWalk(double t0, double t1)
        {
            hadNativeDescent = true;
            double px0 = ax + t0 * dx, py0 = ay + t0 * dy;
            int ix = (int)Math.Floor(px0), iy = (int)Math.Floor(py0);
            int stepX = dx > 0 ? 1 : (dx < 0 ? -1 : 0);
            int stepY = dy > 0 ? 1 : (dy < 0 ? -1 : 0);
            double tMaxX = dx != 0 ? t0 + ((stepX > 0 ? ix + 1 : ix) - px0) / dx : double.PositiveInfinity;
            double tMaxY = dy != 0 ? t0 + ((stepY > 0 ? iy + 1 : iy) - py0) / dy : double.PositiveInfinity;
            double tDeltaX = dx != 0 ? Math.Abs(1.0 / dx) : double.PositiveInfinity;
            double tDeltaY = dy != 0 ? Math.Abs(1.0 / dy) : double.PositiveInfinity;
            double t = t0;
            var c = CornersOf(ix, iy);
            while (t < t1)
            {
                double tExit = Math.Min(Math.Min(tMaxX, tMaxY), t1);
                var (r, feet) = c.MaxOnLine(
                    ax + t * dx - ix, ay + t * dy - iy,
                    ax + tExit * dx - ix, ay + tExit * dy - iy);
                profile.Add(((t + r * (tExit - t)) * D, feet * FeetToMeters));
                // The next cell shares 2 corners with this one.
                if (tMaxX < tMaxY)
                {
                    ix += stepX;
                    tMaxX += tDeltaX;
                    c = stepX > 0
                        ? new(c.B, SampleNativeFeet(ix + 1, iy), c.D, SampleNativeFeet(ix + 1, iy + 1))
                        : new(SampleNativeFeet(ix, iy), c.A, SampleNativeFeet(ix, iy + 1), c.C);
                }
                else
                {
                    iy += stepY;
                    tMaxY += tDeltaY;
                    c = stepY > 0
                        ? new(c.C, c.D, SampleNativeFeet(ix, iy + 1), SampleNativeFeet(ix + 1, iy + 1))
                        : new(SampleNativeFeet(ix, iy), SampleNativeFeet(ix + 1, iy), c.A, c.B);
                }
                t = tExit;
            }
        }

        // Check the pixel at (cx, cy) at the given level,
        // checking against the max Fresnel zone radius in the arc t = [t0, t1]
        // Recurses if the first Fresnel zone dips below this pixel's height.
        void Visit(int level, int cx, int cy, double t0, double t1)
        {
            Level lvl = levels[level];
            // Get the max altitude of the pixel at the given level.
            double termMax = lvl.samples[cy * lvl.width + cx] * FeetToMeters;
            // Is that terrain below the first Fresnel zone?
            if (LosMin(t0, t1) - F1Max(t0, t1) > termMax)
            {
                // Clear: terrain provably below the first Fresnel zone here.
                // Sample at the midpoint.
                double tmc = 0.5 * (t0 + t1);
                profile.Add((tmc * D, GroundAt(ax + tmc * dx, ay + tmc * dy)));
                return;
            }
            // If not, and we made it all the way down to the heightmap, sample that.
            if (level == 0)
            {
                NativeWalk(t0, t1);
                return;
            }

            // Otherwise, each of our pixels is 4 pixels on the next lower level.
            // (This is a quadtree, after all!)
            int child = level - 1;
            double sParent = 32 << level;
            double sChild = 32 << child;
            double xmid = (cx + 0.5) * sParent;
            double ymid = (cy + 0.5) * sParent;

            // Ignoring kissed corners/edges (see the EPS check below),
            // we'll touch 1 to 3 subpixels.
            // Cut the segment [t0, t1] into the subsegements in each subpixel.
            Span<double> cuts = stackalloc double[4];
            int k = 0;
            cuts[k++] = t0; cuts[k++] = t1;
            if (dx != 0)
            {
                double tx = (xmid - ax) / dx;
                if (tx > t0 && tx < t1) cuts[k++] = tx;
            }
            if (dy != 0)
            {
                double ty = (ymid - ay) / dy;
                if (ty > t0 && ty < t1) cuts[k++] = ty;
            }
            cuts.Slice(0, k).Sort();

            int cw = levels[child].width;
            int ch = levels[child].height;
            for (int j = 0; j < k - 1; j++)
            {
                double ta = cuts[j], tb = cuts[j + 1];
                if (tb - ta < EPS) continue; // Skip, we're just kissing this subpixel.
                double tm = 0.5 * (ta + tb);
                int ccx = Math.Clamp((int)((ax + tm * dx) / sChild), 0, cw - 1);
                int ccy = Math.Clamp((int)((ay + tm * dy) / sChild), 0, ch - 1);
                Visit(child, ccx, ccy, ta, tb);
            }
        }

        // Visit adds its samples in order of distance, so the profile needs no sort.
        profile.Add((0.0, GroundAt(ax, ay)));
        Visit(levels.Count - 1, 0, 0, 0.0, 1.0); // Start our recursive walk!
        profile.Add((D, GroundAt(bx, by)));

        // Deduplicate (keep the higher elevation on collisions).
        // Rounding can put a sample a little before the previous one,
        // but it's within this epsilon and merged here.
        double epsDist = 0.25 * cellSizeM;
        int count = profile.Count;
        int w = 0;
        for (int r = 0; r < count; r++)
        {
            var p = profile[r];
            if (w > 0 && p.dist - profile[w - 1].dist < epsDist)
            {
                if (p.elev > profile[w - 1].elev) profile[w - 1] = (profile[w - 1].dist, p.elev);
            }
            else profile[w++] = p;
        }
        profile.RemoveRange(w, count - w);

        return (profile, !hadNativeDescent);
    }

    public void Dispose()
    {
        map.Dispose();
        water?.Dispose();
    }
}
