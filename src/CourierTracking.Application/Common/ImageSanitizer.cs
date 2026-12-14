using System.Buffers.Binary;

namespace CourierTracking.Application.Common;

/// <summary>A validated image with its metadata removed.</summary>
public sealed record SanitizedImage(byte[] Content, string ContentType, string Extension, int Width, int Height);

/// <summary>
/// Accepts only JPEG and PNG files whose structure parses, and rewrites them without metadata: EXIF (which can hold
/// the GPS position where a delivery photo was taken), XMP, IPTC, comments and PNG text chunks. Image data is copied
/// unchanged, so there is no re-encoding and no image library dependency. Anything after the end-of-image marker is
/// dropped. The file extension and client-supplied content type are ignored: the bytes decide.
/// </summary>
public static class ImageSanitizer
{
    public const int MaxDimension = 10_000;

    /// <summary>Returns the cleaned image, or null with a reason when the bytes are not an acceptable JPEG or PNG.</summary>
    public static SanitizedImage? TrySanitize(ReadOnlySpan<byte> data, out string? error)
    {
        error = null;
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return Jpeg(data, out error);
        if (data.Length >= 8 && data[..8].SequenceEqual(PngSignature)) return Png(data, out error);
        error = "Only JPEG and PNG images are accepted.";
        return null;
    }

    // ------------------------------------------------------------------ JPEG

    private static SanitizedImage? Jpeg(ReadOnlySpan<byte> data, out string? error)
    {
        error = "The JPEG file is damaged or incomplete.";
        using var output = new MemoryStream(data.Length);
        output.Write([0xFF, 0xD8]);
        var position = 2;
        int width = 0, height = 0;

        while (true)
        {
            // Markers may be preceded by any number of 0xFF fill bytes.
            if (position >= data.Length || data[position] != 0xFF) return null;
            while (position < data.Length && data[position] == 0xFF) position++;
            if (position >= data.Length) return null;
            var marker = data[position++];

            if (marker == 0xD9) return null; // end of image before any scan data
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) { output.Write([0xFF, marker]); continue; } // standalone markers
            if (position + 2 > data.Length) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[position..]);
            if (length < 2 || position + length > data.Length) return null;
            var segment = data.Slice(position, length);

            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC) // start of frame
            {
                if (length < 7) return null;
                height = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(segment[5..]);
            }

            if (marker == 0xDA) // start of scan: copy the rest up to and including the last end-of-image marker
            {
                if (width == 0 || height == 0) return null;
                var rest = data[(position - 2)..];
                var end = LastIndexOfEoi(rest);
                if (end < 0) return null;
                output.Write(rest[..(end + 2)]);
                break;
            }

            // Drop APP1 (EXIF/XMP), APP12, APP13 (IPTC/Photoshop) and comments; keep everything needed to decode,
            // including APP0 (JFIF), APP2 (ICC colour profile) and APP14 (Adobe colour transform).
            if (marker is not (0xE1 or 0xEC or 0xED or 0xFE))
            {
                output.Write([0xFF, marker]);
                output.Write(segment);
            }
            position += length;
        }

        if (!DimensionsOk(width, height, out error)) return null;
        error = null;
        return new SanitizedImage(output.ToArray(), "image/jpeg", "jpg", width, height);
    }

    private static int LastIndexOfEoi(ReadOnlySpan<byte> data)
    {
        for (var i = data.Length - 2; i >= 0; i--)
            if (data[i] == 0xFF && data[i + 1] == 0xD9) return i;
        return -1;
    }

    // ------------------------------------------------------------------ PNG

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Chunks needed to display the image correctly. Text, time, EXIF and unknown chunks are dropped.</summary>
    private static readonly HashSet<string> KeptPngChunks = ["IHDR", "PLTE", "IDAT", "IEND", "tRNS", "gAMA", "cHRM", "sRGB", "iCCP", "sBIT", "pHYs", "bKGD"];

    private static SanitizedImage? Png(ReadOnlySpan<byte> data, out string? error)
    {
        error = "The PNG file is damaged or incomplete.";
        using var output = new MemoryStream(data.Length);
        output.Write(PngSignature);
        var position = 8;
        int width = 0, height = 0;
        var first = true;
        var sawData = false;

        while (true)
        {
            if (position + 12 > data.Length) return null;
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            if (length > int.MaxValue || position + 12 + (long)length > data.Length) return null;
            var typeBytes = data.Slice(position + 4, 4);
            foreach (var b in typeBytes) if (!char.IsAsciiLetter((char)b)) return null;
            var type = System.Text.Encoding.ASCII.GetString(typeBytes);
            var chunk = data.Slice(position, 12 + (int)length);
            var crcStored = BinaryPrimitives.ReadUInt32BigEndian(chunk[(8 + (int)length)..]);
            if (Crc32(chunk.Slice(4, 4 + (int)length)) != crcStored) return null;

            if (first)
            {
                if (type != "IHDR" || length != 13) return null;
                width = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(chunk[8..]), int.MaxValue);
                height = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(chunk[12..]), int.MaxValue);
                first = false;
            }
            if (type == "IDAT") sawData = true;
            if (KeptPngChunks.Contains(type)) output.Write(chunk);
            position += chunk.Length;
            if (type == "IEND") break; // anything after the end chunk is dropped
        }

        if (!sawData) return null;
        if (!DimensionsOk(width, height, out error)) return null;
        error = null;
        return new SanitizedImage(output.ToArray(), "image/png", "png", width, height);
    }

    private static bool DimensionsOk(int width, int height, out string? error)
    {
        error = width is > 0 and <= MaxDimension && height is > 0 and <= MaxDimension
            ? null
            : $"Images must be between 1 and {MaxDimension:N0} pixels on each side.";
        return error is null;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
