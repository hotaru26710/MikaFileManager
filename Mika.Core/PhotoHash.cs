using System.Numerics;

namespace Mika.Core;

public static class PhotoHash
{
    public static ulong Compute(ReadOnlySpan<byte> gray)
    {
        if (gray.Length != 72) throw new ArgumentException("需要 9 × 8 灰度像素");
        ulong value = 0;
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
        {
            int i = y * 9 + x;
            if (gray[i] > gray[i+1]) value |= 1UL << (y*8+x);
        }
        return value;
    }

    public static double Similarity(ulong a, ulong b) => (64 - BitOperations.PopCount(a ^ b)) / 64d;
}
