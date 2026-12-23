using System.Buffers.Binary;

namespace DoomsMagic;

/// A baseline JPEG encoder for video frames. Windows plays the resulting Motion JPEG
/// clips without extra codecs, and the encoder needs nothing from the system.
static class Jpeg
{
    static readonly byte[] zigzag =
    {
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    };
    static readonly byte[] lumaTable =
    {
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    };
    static readonly byte[] chromaTable =
    {
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99
    };
    static readonly byte[] dcLumaBits = { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 };
    static readonly byte[] dcChromaBits = { 0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0 };
    static readonly byte[] dcValues = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
    static readonly byte[] acLumaBits = { 0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d };
    static readonly byte[] acLumaValues =
    {
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
        0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
        0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa
    };
    static readonly byte[] acChromaBits = { 0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77 };
    static readonly byte[] acChromaValues =
    {
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
        0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa
    };
    static readonly double[] aan = { 1.0, 1.387039845, 1.306562965, 1.175875602, 1.0, 0.785694958, 0.541196100, 0.275899379 };

    static readonly (ushort Code, byte Size)[] dcLuma = Codes(dcLumaBits, dcValues), dcChroma = Codes(dcChromaBits, dcValues),
        acLuma = Codes(acLumaBits, acLumaValues), acChroma = Codes(acChromaBits, acChromaValues);

    static (ushort, byte)[] Codes(byte[] bits, byte[] values)
    {
        var codes = new (ushort, byte)[256];
        int code = 0, at = 0;
        for (int length = 1; length <= 16; length++)
        {
            for (int i = 0; i < bits[length - 1]; i++) codes[values[at++]] = ((ushort)code++, (byte)length);
            code <<= 1;
        }
        return codes;
    }

    /// Encodes red, green, blue, alpha pixels. Alpha is ignored. Quality runs from 1 to 100.
    public static byte[] Encode(byte[] rgba, int width, int height, int quality = 82)
    {
        if (width < 1 || height < 1 || width > 65535 || height > 65535 || rgba.Length < width * height * 4)
            throw new UserIssue("Could not encode video frame.");
        quality = Math.Clamp(quality, 1, 100);
        int factor = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var tables = new[] { lumaTable, chromaTable }.Select(table =>
            table.Select(q => (byte)Math.Clamp((q * factor + 50) / 100, 1, 255)).ToArray()).ToArray();
        // The fast transform leaves a known scale on every coefficient, folded in here.
        var divisors = tables.Select(table => Enumerable.Range(0, 64).Select(i => table[i] * aan[i / 8] * aan[i % 8] * 8).ToArray()).ToArray();

        var output = new MemoryStream(width * height / 4 + 1024);
        void Marker(byte kind, byte[] body)
        {
            output.WriteByte(0xFF);
            output.WriteByte(kind);
            output.WriteByte((byte)((body.Length + 2) >> 8));
            output.WriteByte((byte)(body.Length + 2));
            output.Write(body);
        }
        output.WriteByte(0xFF);
        output.WriteByte(0xD8);
        Marker(0xE0, new byte[] { 0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 });
        for (int t = 0; t < 2; t++)
            Marker(0xDB, new[] { (byte)t }.Concat(zigzag.Select(i => tables[t][i])).ToArray());
        Marker(0xC0, new byte[] { 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1 });
        Marker(0xC4, new byte[] { 0x00 }.Concat(dcLumaBits).Concat(dcValues).ToArray());
        Marker(0xC4, new byte[] { 0x10 }.Concat(acLumaBits).Concat(acLumaValues).ToArray());
        Marker(0xC4, new byte[] { 0x01 }.Concat(dcChromaBits).Concat(dcValues).ToArray());
        Marker(0xC4, new byte[] { 0x11 }.Concat(acChromaBits).Concat(acChromaValues).ToArray());
        Marker(0xDA, new byte[] { 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0 });

        uint held = 0;
        int count = 0;
        void Bits(int value, int size)
        {
            held = (held << size) | (uint)(value & ((1 << size) - 1));
            count += size;
            while (count >= 8)
            {
                byte b = (byte)(held >> (count - 8));
                output.WriteByte(b);
                if (b == 0xFF) output.WriteByte(0);
                count -= 8;
            }
        }
        static int Magnitude(int value)
        {
            int size = 0;
            for (int v = Math.Abs(value); v > 0; v >>= 1) size++;
            return size;
        }

        var blocks = new[] { new double[64], new double[64], new double[64] };
        var quantized = new int[64];
        var previous = new int[3];
        for (int by = 0; by < height; by += 8)
            for (int bx = 0; bx < width; bx += 8)
            {
                for (int y = 0; y < 8; y++)
                {
                    int row = Math.Min(height - 1, by + y) * width;
                    for (int x = 0; x < 8; x++)
                    {
                        int at = (row + Math.Min(width - 1, bx + x)) * 4;
                        double r = rgba[at], g = rgba[at + 1], b = rgba[at + 2];
                        blocks[0][y * 8 + x] = 0.299 * r + 0.587 * g + 0.114 * b - 128;
                        blocks[1][y * 8 + x] = -0.168736 * r - 0.331264 * g + 0.5 * b;
                        blocks[2][y * 8 + x] = 0.5 * r - 0.418688 * g - 0.081312 * b;
                    }
                }
                for (int channel = 0; channel < 3; channel++)
                {
                    var block = blocks[channel];
                    Transform(block);
                    var divisor = divisors[channel == 0 ? 0 : 1];
                    for (int i = 0; i < 64; i++) quantized[i] = (int)Math.Round(block[zigzag[i]] / divisor[zigzag[i]]);
                    var (dc, ac) = channel == 0 ? (dcLuma, acLuma) : (dcChroma, acChroma);
                    int difference = quantized[0] - previous[channel];
                    previous[channel] = quantized[0];
                    int size = Magnitude(difference);
                    Bits(dc[size].Code, dc[size].Size);
                    if (size > 0) Bits(difference < 0 ? difference - 1 : difference, size);
                    int zeros = 0;
                    for (int i = 1; i < 64; i++)
                    {
                        if (quantized[i] == 0) { zeros++; continue; }
                        for (; zeros > 15; zeros -= 16) Bits(ac[0xF0].Code, ac[0xF0].Size);
                        size = Magnitude(quantized[i]);
                        Bits(ac[(zeros << 4) | size].Code, ac[(zeros << 4) | size].Size);
                        Bits(quantized[i] < 0 ? quantized[i] - 1 : quantized[i], size);
                        zeros = 0;
                    }
                    if (zeros > 0) Bits(ac[0].Code, ac[0].Size);
                }
            }
        if (count > 0) Bits(0x7F, 8 - count);
        output.WriteByte(0xFF);
        output.WriteByte(0xD9);
        return output.ToArray();
    }

    /// The forward cosine transform on one 8 by 8 block, rows then columns.
    internal static void Transform(double[] d)
    {
        for (int pass = 0; pass < 2; pass++)
            for (int line = 0; line < 8; line++)
            {
                int o = pass == 0 ? line * 8 : line, s = pass == 0 ? 1 : 8;
                double t0 = d[o] + d[o + 7 * s], t7 = d[o] - d[o + 7 * s], t1 = d[o + s] + d[o + 6 * s], t6 = d[o + s] - d[o + 6 * s];
                double t2 = d[o + 2 * s] + d[o + 5 * s], t5 = d[o + 2 * s] - d[o + 5 * s], t3 = d[o + 3 * s] + d[o + 4 * s], t4 = d[o + 3 * s] - d[o + 4 * s];
                double t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2;
                d[o] = t10 + t11;
                d[o + 4 * s] = t10 - t11;
                double z1 = (t12 + t13) * 0.707106781;
                d[o + 2 * s] = t13 + z1;
                d[o + 6 * s] = t13 - z1;
                t10 = t4 + t5;
                t11 = t5 + t6;
                t12 = t6 + t7;
                double z5 = (t10 - t12) * 0.382683433, z2 = 0.541196100 * t10 + z5, z4 = 1.306562965 * t12 + z5, z3 = t11 * 0.707106781;
                double z11 = t7 + z3, z13 = t7 - z3;
                d[o + 5 * s] = z13 + z2;
                d[o + 3 * s] = z13 - z2;
                d[o + s] = z11 + z4;
                d[o + 7 * s] = z11 - z4;
            }
    }
}

/// Writes and inspects AVI files whose frames are JPEG images.
static class MotionJpeg
{
    /// Builds a complete clip. Every frame must have the given pixel size.
    public static byte[] Write(IReadOnlyList<byte[]> frames, int width, int height, int fps)
    {
        if (frames.Count == 0 || fps < 1) throw new UserIssue("Region recording did not complete.");
        using var movie = new MemoryStream();
        var index = new MemoryStream();
        movie.Write("movi"u8);
        foreach (var frame in frames)
        {
            Number(index, 0x63643030);
            Number(index, 0x10);
            Number(index, (int)movie.Length);
            Number(index, frame.Length);
            movie.Write("00dc"u8);
            Number(movie, frame.Length);
            movie.Write(frame);
            if (frame.Length % 2 == 1) movie.WriteByte(0);
        }
        int largest = frames.Max(f => f.Length);

        using var main = new MemoryStream();
        foreach (int value in new[] { 1_000_000 / fps, largest * fps, 0, 0x10, frames.Count, 0, 1, largest, width, height, 0, 0, 0, 0 })
            Number(main, value);
        using var stream = new MemoryStream();
        stream.Write("vidsMJPG"u8);
        foreach (int value in new[] { 0, 0, 0, 1, fps, 0, frames.Count, largest, -1, 0 }) Number(stream, value);
        stream.Write(new byte[4]);
        stream.Write(BitConverter.GetBytes((short)width));
        stream.Write(BitConverter.GetBytes((short)height));
        using var format = new MemoryStream();
        foreach (int value in new[] { 40, width, height, 1 | 24 << 16, 0x47504A4D, width * height * 3, 0, 0, 0, 0 }) Number(format, value);

        byte[] strl = List("strl", Chunk("strh", stream.ToArray()).Concat(Chunk("strf", format.ToArray())).ToArray());
        byte[] hdrl = List("hdrl", Chunk("avih", main.ToArray()).Concat(strl).ToArray());
        byte[] body = "AVI "u8.ToArray().Concat(hdrl).Concat(Chunk("LIST", movie.ToArray())).Concat(Chunk("idx1", index.ToArray())).ToArray();
        return Chunk("RIFF", body);
    }

    static void Number(Stream output, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        output.Write(bytes);
    }

    static byte[] Chunk(string name, byte[] data)
    {
        var result = new byte[8 + data.Length + data.Length % 2];
        Encoding.ASCII.GetBytes(name, result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), data.Length);
        data.CopyTo(result, 8);
        return result;
    }

    static byte[] List(string kind, byte[] data) => Chunk("LIST", Encoding.ASCII.GetBytes(kind).Concat(data).ToArray());

    /// Reads back what a clip really holds: its frames, rate, size and length in seconds.
    public static (int Frames, double Fps, int Width, int Height, double Duration)? Inspect(byte[] file)
    {
        if (file.Length < 12 || Encoding.ASCII.GetString(file, 0, 4) != "RIFF" || Encoding.ASCII.GetString(file, 8, 4) != "AVI ") return null;
        int interval = 0, width = 0, height = 0, frames = 0;
        void Walk(int from, int to)
        {
            for (int at = from; at + 8 <= to;)
            {
                string name = Encoding.ASCII.GetString(file, at, 4);
                int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 4));
                int end = at + 8 + size;
                if (size < 0 || end > to) return;
                if (name == "LIST" && size >= 4) Walk(at + 12, end);
                else if (name == "avih" && size >= 40)
                {
                    interval = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 8));
                    width = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 40));
                    height = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + 44));
                }
                else if (name == "00dc" && size > 0) frames++;
                at = end + size % 2;
            }
        }
        Walk(12, file.Length);
        if (interval <= 0 || frames == 0) return null;
        return (frames, 1_000_000.0 / interval, width, height, frames * interval / 1_000_000.0);
    }
}
