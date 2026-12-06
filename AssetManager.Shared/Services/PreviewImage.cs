using System.Buffers.Binary;

namespace AssetManager.Shared.Services;

/// <summary>
/// Spec "Small images shown enlarged" (design D9): every preview image fills its box (<c>.preview-image</c>), and one
/// smaller than the box is drawn with nearest-neighbour sampling (<c>.preview-pixelated</c>) so its pixels stay sharp.
/// The natural size comes from the image header inside the data URL, so no round trip to the WebView is needed.
/// </summary>
public static class PreviewImage
{
    public const string Fill = "preview-image";
    public const string Pixelated = "preview-image preview-pixelated";

    /// <summary>The classes for an image shown in a box of <paramref name="boxWidth"/>×<paramref name="boxHeight"/> CSS pixels.</summary>
    public static string Class(string? dataUrl, double boxWidth, double boxHeight) =>
        Size(dataUrl) is { } s && Math.Min(boxWidth / s.Width, boxHeight / s.Height) > 1 ? Pixelated : Fill;

    /// <summary>The pixel size of a PNG, GIF, BMP, WebP or JPEG data URL; null when it cannot be read.</summary>
    public static (int Width, int Height)? Size(string? dataUrl)
    {
        if (dataUrl is null || !dataUrl.StartsWith("data:", StringComparison.Ordinal)) return null;
        var comma = dataUrl.IndexOf(',');
        if (comma < 0 || !dataUrl.AsSpan(0, comma).EndsWith(";base64")) return null;
        // The header is near the start, except a JPEG's frame header can follow large metadata.
        var length = Math.Min(dataUrl.Length - comma - 1, 96 * 1024) / 4 * 4;
        var bytes = new byte[length / 4 * 3];
        if (!Convert.TryFromBase64Chars(dataUrl.AsSpan(comma + 1, length), bytes, out var n)) return null;
        var size = Read(bytes.AsSpan(0, n));
        return size is { Width: > 0, Height: > 0 } ? size : null;
    }

    /// <summary>The pixel size of a PNG, GIF, BMP, WebP or JPEG file's bytes; null when it cannot be read.</summary>
    public static (int Width, int Height)? Size(ReadOnlySpan<byte> bytes) => Read(bytes) is { Width: > 0, Height: > 0 } s ? s : null;

    private static (int Width, int Height)? Read(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 24 && b[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
            return (BinaryPrimitives.ReadInt32BigEndian(b[16..]), BinaryPrimitives.ReadInt32BigEndian(b[20..]));
        if (b.Length >= 10 && b[..3].SequenceEqual("GIF"u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));
        if (b.Length >= 26 && b[..2].SequenceEqual("BM"u8))
            return (Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(b[18..])), Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(b[22..])));
        if (b.Length >= 30 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8))
        {
            var chunk = b[12..16];
            if (chunk.SequenceEqual("VP8X"u8))
                return (1 + (b[24] | b[25] << 8 | b[26] << 16), 1 + (b[27] | b[28] << 8 | b[29] << 16));
            if (chunk.SequenceEqual("VP8L"u8))
            {
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(b[21..]);
                return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
            }
            if (chunk.SequenceEqual("VP8 "u8))
                return (BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) & 0x3FFF);
            return null;
        }
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < b.Length)
            {
                if (b[i] != 0xFF) { i++; continue; }
                var marker = b[i + 1];
                if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7) or 0xFF) { i += marker == 0xFF ? 1 : 2; continue; }
                var len = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]);
                // Start-of-frame markers (not DHT C4, JPG C8, DAC CC) hold height then width.
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    return (BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]));
                i += 2 + len;
            }
        }
        return null;
    }
}
