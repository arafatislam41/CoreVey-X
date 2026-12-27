using System.Runtime.InteropServices;

namespace CoreVeyX.App.Services;

// Three by five digits remain legible at the native 16px notification size, including three-digit values.
internal static class TrayMetricIcon
{
    private static readonly int[] Digits =
    [
        0b111_101_101_101_111, 0b010_110_010_010_111, 0b111_001_111_100_111,
        0b111_001_111_001_111, 0b101_101_111_001_001, 0b111_100_111_001_111,
        0b111_100_111_101_111, 0b111_001_010_010_010, 0b111_101_111_101_111,
        0b111_101_111_001_111
    ];

    internal static uint[] Pixels(string text, int severity, int size)
    {
        uint background = severity switch { 2 => 0xFF991B1Eu, 1 => 0xFF874700u, _ => 0xFF124563u };
        var result = Enumerable.Repeat(background, size * size).ToArray();
        int width = 4 * text.Length - 1;
        int scaleX = Math.Max(1, (size - 2) / width);
        int scaleY = Math.Max(1, Math.Min(scaleX + 1, (size - 2) / 5));
        int left = (size - scaleX * width) / 2, top = (size - 5 * scaleY) / 2;
        for (int i = 0; i < text.Length; i++)
        {
            int glyph = text[i] == '-' ? 0b000_000_111_000_000 : Digits[text[i] - '0'];
            for (int y = 0; y < 5 * scaleY; y++)
            for (int x = 0; x < 3 * scaleX; x++)
                if ((glyph & (1 << (14 - 3 * (y / scaleY) - x / scaleX))) != 0)
                    result[(size - 1 - top - y) * size + left + i * 4 * scaleX + x] = 0xFFFFFFFF;
        }
        return result;
    }

    internal static IntPtr Create(string text, int severity, int size)
    {
        if (size is < 16 or > 96 || text.Length is < 1 or > 3 ||
            text.Any(c => !char.IsAsciiDigit(c) && c != '-')) return IntPtr.Zero;
        return CreateIcon(IntPtr.Zero, size, size, 1, 32,
            new byte[((size + 15) / 16) * 2 * size], Pixels(text, severity, size));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateIcon(IntPtr instance, int width, int height, byte planes,
        byte bitsPerPixel, byte[] andBits, uint[] xorBits);
}
