using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OpenFreqAudio.TerrainSampling;

namespace BMSAudioSim.Views;

/// <summary>
/// Draws a small image of the terrain.
/// Water is blue. Land goes from green (lowest) through brown to white (highest).
/// </summary>
public static class TerrainPreview
{
    private static readonly uint WaterColor = Color(40, 100, 180);

    // Each stop is a position from 0 (the lowest land in the image) to 1 (the highest), and its color.
    private static readonly (float At, byte R, byte G, byte B)[] LandStops =
    [
        (0.0f, 60, 130, 60),
        (0.5f, 140, 100, 60),
        (1.0f, 250, 250, 250),
    ];

    /// <summary>
    /// Samples the terrain at size x size points, and gives each point a color.
    /// </summary>
    /// <returns>The pixels, row by row, as 0xAARRGGBB</returns>
    public static uint[] Render(HeightPyramid pyramid, int size)
    {
        var heights = new short[size * size];
        var isWater = new bool[size * size];
        Parallel.For(0, size, py =>
        {
            int y = (int)((long)py * (pyramid.Height - 1) / (size - 1));
            for (int px = 0; px < size; px++)
            {
                int x = (int)((long)px * (pyramid.Width - 1) / (size - 1));
                int i = py * size + px;
                isWater[i] = pyramid.IsWater(x, y);
                if (!isWater[i]) heights[i] = pyramid.SampleNativeFeet(x, y);
            }
        });

        // Spread the land colors over the land that the image shows.
        int minLand = short.MaxValue, maxLand = short.MinValue;
        for (int i = 0; i < heights.Length; i++)
        {
            if (isWater[i]) continue;
            minLand = Math.Min(minLand, heights[i]);
            maxLand = Math.Max(maxLand, heights[i]);
        }
        float range = Math.Max(1, maxLand - minLand);

        var pixels = new uint[size * size];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = isWater[i] ? WaterColor : LandColor((heights[i] - minLand) / range);
        }
        return pixels;
    }

    /// <param name="pixels">The pixels from <see cref="Render"/></param>
    public static unsafe Bitmap ToBitmap(uint[] pixels, int size)
    {
        fixed (uint* data = pixels)
        {
            // In memory, 0xAARRGGBB is B, G, R, A on little-endian CPUs.
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, (IntPtr)data,
                new PixelSize(size, size), new Vector(96, 96), size * sizeof(uint));
        }
    }

    private static uint LandColor(float t)
    {
        int stop = 1;
        while (stop < LandStops.Length - 1 && t > LandStops[stop].At) stop++;
        var (at0, r0, g0, b0) = LandStops[stop - 1];
        var (at1, r1, g1, b1) = LandStops[stop];
        float f = Math.Clamp((t - at0) / (at1 - at0), 0, 1);
        return Color(Lerp(r0, r1, f), Lerp(g0, g1, f), Lerp(b0, b1, f));
    }

    private static byte Lerp(byte a, byte b, float f) => (byte)MathF.Round(a + (b - a) * f);

    private static uint Color(byte r, byte g, byte b) => 0xFF000000u | (uint)r << 16 | (uint)g << 8 | b;
}
