using System.Buffers.Binary;
using System.IO.Compression;

namespace DoomsMagic;

/// Reads and writes PNG pixels without a graphics library, so that captured frames can be
/// measured, cropped and encoded on any system.
static class Png
{
    static readonly byte[] signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    static readonly uint[] table = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// Pixels are four bytes each: red, green, blue, alpha, top row first.
    public static byte[] Encode(byte[] rgba, int width, int height)
    {
        if (width < 1 || height < 1 || rgba.Length < width * height * 4) throw new UserIssue("Could not render visual to PNG.");
        using var output = new MemoryStream();
        output.Write(signature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 6;
        Chunk(output, "IHDR", header);
        using var packed = new MemoryStream();
        using (var deflate = new ZLibStream(packed, CompressionLevel.Fastest, true))
            for (int y = 0; y < height; y++)
            {
                deflate.WriteByte(0);
                deflate.Write(rgba, y * width * 4, width * 4);
            }
        Chunk(output, "IDAT", packed.ToArray());
        Chunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    static void Chunk(Stream output, string type, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        output.Write(number);
        var name = Encoding.ASCII.GetBytes(type);
        output.Write(name);
        output.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (byte b in name) crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data) crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(number, crc ^ 0xFFFFFFFF);
        output.Write(number);
    }

    /// The pixel size in the header, or null when the bytes are not a PNG.
    public static (int Width, int Height)? Size(byte[] png)
    {
        if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(signature)) return null;
        return (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    }

    /// Decodes 8- and 16-bit PNGs that are not interlaced into red, green, blue, alpha bytes.
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] png)
    {
        if (Size(png) is not var (width, height) || width < 1 || height < 1 || (long)width * height > 1 << 28)
            throw new UserIssue("Could not read the captured image.");
        int depth = png[24], kind = png[25];
        int channels = kind switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0 || depth is not (8 or 16) || kind == 3 && depth != 8 || png[28] != 0)
            throw new UserIssue("Could not read the captured image.");
        byte[]? palette = null, clear = null;
        using var packed = new MemoryStream();
        for (int at = 8; at + 12 <= png.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            string type = Encoding.ASCII.GetString(png, at + 4, 4);
            if (length < 0 || at + 12 + (long)length > png.Length) break;
            var data = png.AsSpan(at + 8, length);
            if (type == "IDAT") packed.Write(data);
            else if (type == "PLTE") palette = data.ToArray();
            else if (type == "tRNS") clear = data.ToArray();
            else if (type == "IEND") break;
            at += 12 + length;
        }
        int unit = channels * depth / 8, stride = width * unit;
        var raw = new byte[(stride + 1) * height];
        packed.Position = 0;
        try
        {
            using var inflate = new ZLibStream(packed, CompressionMode.Decompress);
            int read = 0;
            while (read < raw.Length)
            {
                int n = inflate.Read(raw, read, raw.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < raw.Length) throw new UserIssue("Could not read the captured image.");
        }
        catch (InvalidDataException) { throw new UserIssue("Could not read the captured image."); }

        var rgba = new byte[width * height * 4];
        var previous = new byte[stride];
        var line = new byte[stride];
        for (int y = 0; y < height; y++)
        {
            int filter = raw[y * (stride + 1)];
            Buffer.BlockCopy(raw, y * (stride + 1) + 1, line, 0, stride);
            for (int i = 0; i < stride; i++)
            {
                int left = i >= unit ? line[i - unit] : 0, up = previous[i], corner = i >= unit ? previous[i - unit] : 0;
                int add = filter switch
                {
                    0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2, 4 => Paeth(left, up, corner),
                    _ => throw new UserIssue("Could not read the captured image.")
                };
                line[i] = (byte)(line[i] + add);
            }
            int step = depth / 8;
            for (int x = 0; x < width; x++)
            {
                int from = x * unit, to = (y * width + x) * 4;
                switch (kind)
                {
                    case 0: rgba[to] = rgba[to + 1] = rgba[to + 2] = line[from]; rgba[to + 3] = 255; break;
                    case 2: rgba[to] = line[from]; rgba[to + 1] = line[from + step]; rgba[to + 2] = line[from + 2 * step]; rgba[to + 3] = 255; break;
                    case 3:
                        int index = line[from];
                        if (palette == null || index * 3 + 2 >= palette.Length) throw new UserIssue("Could not read the captured image.");
                        rgba[to] = palette[index * 3]; rgba[to + 1] = palette[index * 3 + 1]; rgba[to + 2] = palette[index * 3 + 2];
                        rgba[to + 3] = clear != null && index < clear.Length ? clear[index] : (byte)255;
                        break;
                    case 4: rgba[to] = rgba[to + 1] = rgba[to + 2] = line[from]; rgba[to + 3] = line[from + step]; break;
                    default: rgba[to] = line[from]; rgba[to + 1] = line[from + step]; rgba[to + 2] = line[from + 2 * step]; rgba[to + 3] = line[from + 3 * step]; break;
                }
            }
            (previous, line) = (line, previous);
        }
        return (rgba, width, height);
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    /// Cuts a pixel rectangle out of a decoded image.
    public static byte[] Crop(byte[] rgba, int width, int x, int y, int cropWidth, int cropHeight)
    {
        var result = new byte[cropWidth * cropHeight * 4];
        for (int row = 0; row < cropHeight; row++)
            Buffer.BlockCopy(rgba, ((y + row) * width + x) * 4, result, row * cropWidth * 4, cropWidth * 4);
        return result;
    }
}
