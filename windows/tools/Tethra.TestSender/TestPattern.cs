/// <summary>
/// Draws an NV12 (BT.709 limited range) test frame: moving gradient, a sweeping white bar,
/// color bands, and a large 7-segment millisecond clock. Photograph the phone/PC screens together
/// to read glass-to-glass delay from two clocks.
/// </summary>
sealed class TestPattern(int width, int height)
{
    private readonly byte[] _buf = new byte[width * height * 3 / 2];

    // Segment order: a b c d e f g
    private static readonly byte[] Digits =
    [
        0b1111110, 0b0110000, 0b1101101, 0b1111001, 0b0110011,
        0b1011011, 0b1011111, 0b1110000, 0b1111111, 0b1111011,
    ];

    public byte[] Render(long frame, long captureUs)
    {
        var y = _buf.AsSpan(0, width * height);
        var uv = _buf.AsSpan(width * height);

        // Luma: moving diagonal gradient.
        var shift = (int)(frame * 3);
        for (var row = 0; row < height; row++)
        {
            var line = y.Slice(row * width, width);
            for (var x = 0; x < width; x++) line[x] = (byte)(16 + ((x + row + shift) & 0x7F));
        }

        // Chroma: four color bands along the top, gray elsewhere.
        uv.Fill(128);
        (byte u, byte v)[] bands = [(90, 240), (54, 34), (240, 110), (166, 16)];
        var bandH = height / 12 / 2;
        for (var row = 0; row < bandH; row++)
            for (var x = 0; x < width / 2; x++)
            {
                var (u, v) = bands[x * 4 / (width / 2)];
                uv[row * width + x * 2] = u;
                uv[row * width + x * 2 + 1] = v;
            }

        // Sweeping bar: one full pass every 2 seconds (smoothness check).
        var barW = Math.Max(4, width / 40);
        var barX = (int)(captureUs % 2_000_000 * (width - barW) / 2_000_000);
        for (var row = height / 12; row < height; row++) y.Slice(row * width + barX, barW).Fill(235);

        // Millisecond clock, centered on a black plate.
        var ms = captureUs / 1000 % 100_000;
        var digitH = Math.Min(width, height) / 5;
        var digitW = digitH / 2;
        var gap = digitW / 3;
        var totalW = 5 * digitW + 4 * gap;
        var x0 = (width - totalW) / 2;
        var y0 = (height - digitH) / 2;
        FillRect(y, x0 - gap, y0 - gap, totalW + 2 * gap, digitH + 2 * gap, 16);
        var text = ms.ToString("D5");
        for (var i = 0; i < 5; i++) DrawDigit(y, text[i] - '0', x0 + i * (digitW + gap), y0, digitW, digitH);

        return _buf;
    }

    private void DrawDigit(Span<byte> y, int d, int x, int top, int w, int h)
    {
        var t = Math.Max(2, w / 6);
        var mid = top + h / 2 - t / 2;
        var seg = Digits[d];
        if ((seg & 0b1000000) != 0) FillRect(y, x, top, w, t, 235);              // a
        if ((seg & 0b0100000) != 0) FillRect(y, x + w - t, top, t, h / 2, 235);  // b
        if ((seg & 0b0010000) != 0) FillRect(y, x + w - t, mid, t, h / 2, 235);  // c
        if ((seg & 0b0001000) != 0) FillRect(y, x, top + h - t, w, t, 235);      // d
        if ((seg & 0b0000100) != 0) FillRect(y, x, mid, t, h / 2, 235);          // e
        if ((seg & 0b0000010) != 0) FillRect(y, x, top, t, h / 2, 235);          // f
        if ((seg & 0b0000001) != 0) FillRect(y, x, mid, w, t, 235);              // g
    }

    private void FillRect(Span<byte> y, int x, int top, int w, int h, byte value)
    {
        x = Math.Clamp(x, 0, width); top = Math.Clamp(top, 0, height);
        w = Math.Min(w, width - x); h = Math.Min(h, height - top);
        for (var row = top; row < top + h; row++) y.Slice(row * width + x, w).Fill(value);
    }
}
