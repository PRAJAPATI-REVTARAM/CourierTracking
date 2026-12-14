using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CourierTracking.Application.Common;

namespace CourierTracking.UnitTests.Shipments;

public sealed class ImageSanitizerTests
{
    // ------------------------------------------------------------------ builders

    /// <summary>A structurally valid baseline JPEG with JFIF, EXIF (with a GPS marker string), a comment and trailing bytes.</summary>
    internal static byte[] Jpeg(int width = 2, int height = 3, bool withExif = true)
    {
        var b = new List<byte> { 0xFF, 0xD8 };
        Segment(b, 0xE0, [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        if (withExif) Segment(b, 0xE1, [.. "Exif\0\0GPSLatitude=28.4595"u8]);
        Segment(b, 0xFE, [.. "Taken at 12 MG Road"u8]);
        Segment(b, 0xDB, [0, .. Enumerable.Repeat((byte)1, 64)]);
        Segment(b, 0xC0, [8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 1, 0x11, 0]);
        Segment(b, 0xDA, [1, 1, 0, 0, 63, 0]);
        b.AddRange([0x12, 0x34, 0xFF, 0x00, 0x56]); // entropy-coded data with a stuffed byte
        b.AddRange([0xFF, 0xD9]);
        b.AddRange("TRAILING-PAYLOAD"u8.ToArray());
        return [.. b];

        static void Segment(List<byte> b, byte marker, byte[] payload)
        {
            b.Add(0xFF); b.Add(marker);
            b.Add((byte)((payload.Length + 2) >> 8)); b.Add((byte)(payload.Length + 2));
            b.AddRange(payload);
        }
    }

    /// <summary>A valid 1x1 PNG with a tEXt chunk holding a location and an eXIf chunk.</summary>
    internal static byte[] Png(uint width = 1, uint height = 1)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; ihdr[9] = 2; // 8-bit RGB
        Chunk(ms, "IHDR", ihdr);
        Chunk(ms, "tEXt", Encoding.ASCII.GetBytes("Location\0Gurugram 28.45N"));
        Chunk(ms, "eXIf", [0x4D, 0x4D, 0, 42]);
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true)) z.Write([0, 255, 0, 0]);
            Chunk(ms, "IDAT", raw.ToArray());
        }
        Chunk(ms, "IEND", []);
        ms.Write("junk"u8);
        return ms.ToArray();

        static void Chunk(Stream s, string type, byte[] data)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
            s.Write(len);
            var typed = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            s.Write(typed);
            BinaryPrimitives.WriteUInt32BigEndian(len, Crc(typed));
            s.Write(len);
        }
    }

    private static uint Crc(byte[] bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFFu;
    }

    private static bool Contains(byte[] haystack, string text) => haystack.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;

    // ------------------------------------------------------------------ tests

    [Fact]
    public void Jpeg_metadata_comments_and_trailing_bytes_are_removed()
    {
        var input = Jpeg();
        var result = ImageSanitizer.TrySanitize(input, out var error);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal("image/jpeg", result.ContentType);
        Assert.Equal("jpg", result.Extension);
        Assert.Equal((2, 3), (result.Width, result.Height));
        Assert.False(Contains(result.Content, "GPSLatitude"));
        Assert.False(Contains(result.Content, "MG Road"));
        Assert.False(Contains(result.Content, "TRAILING"));
        Assert.True(Contains(result.Content, "JFIF"));
        Assert.Equal([0xFF, 0xD9], result.Content[^2..]);
        Assert.True(result.Content.Length < input.Length);
    }

    [Fact]
    public void Png_text_and_exif_chunks_are_removed()
    {
        var result = ImageSanitizer.TrySanitize(Png(), out var error);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal("image/png", result.ContentType);
        Assert.Equal((1, 1), (result.Width, result.Height));
        Assert.False(Contains(result.Content, "Gurugram"));
        Assert.False(Contains(result.Content, "eXIf"));
        Assert.False(Contains(result.Content, "junk"));
        Assert.True(Contains(result.Content, "IDAT"));
        Assert.True(Contains(result.Content, "IEND"));
    }

    [Fact]
    public void Sanitizing_twice_gives_the_same_bytes()
    {
        var once = ImageSanitizer.TrySanitize(Jpeg(), out _)!;
        var twice = ImageSanitizer.TrySanitize(once.Content, out _)!;
        Assert.Equal(once.Content, twice.Content);
    }

    [Theory]
    [InlineData("GIF89a....")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")]
    [InlineData("%PDF-1.7")]
    [InlineData("")]
    public void Other_formats_are_rejected(string content)
    {
        Assert.Null(ImageSanitizer.TrySanitize(Encoding.ASCII.GetBytes(content), out var error));
        Assert.Equal("Only JPEG and PNG images are accepted.", error);
    }

    [Fact]
    public void Truncated_jpeg_is_rejected()
    {
        var jpeg = Jpeg();
        Assert.Null(ImageSanitizer.TrySanitize(jpeg.AsSpan(0, 30), out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Png_with_a_corrupted_checksum_is_rejected()
    {
        var png = Png();
        png[20] ^= 0xFF; // inside IHDR data
        Assert.Null(ImageSanitizer.TrySanitize(png, out _));
    }

    [Fact]
    public void Oversized_dimensions_are_rejected()
    {
        Assert.Null(ImageSanitizer.TrySanitize(Png(ImageSanitizer.MaxDimension + 1, 1), out var error));
        Assert.Contains("pixels", error);
    }
}
