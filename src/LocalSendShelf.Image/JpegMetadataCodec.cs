using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace LocalSendShelf.Image;

internal static class JpegMetadataCodec
{
    private const byte MarkerPrefix = 0xFF;
    private const byte SoiMarker = 0xD8;
    private const byte EoiMarker = 0xD9;
    private const byte SosMarker = 0xDA;
    private const byte App0Marker = 0xE0;
    private const byte ComMarker = 0xFE;

    /// <summary>
    /// Insert a standard JPEG COM (0xFF 0xFE) UTF-8 comment segment immediately after SOI
    /// (and after any leading JFIF APP0 segment to preserve strict JFIF compatibility).
    /// </summary>
    public static byte[] InjectComment(byte[] jpegBytes, string comment)
    {
        if (jpegBytes.Length < 4 || jpegBytes[0] != MarkerPrefix || jpegBytes[1] != SoiMarker)
            throw new InvalidDataException("Encoded data is not a valid JPEG stream.");

        byte[] payload = Encoding.UTF8.GetBytes(comment);
        int segmentLength = payload.Length + 2;
        if (segmentLength > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(comment), "JPEG COM payload exceeds maximum segment size.");

        int insertAt = 2;
        if (jpegBytes.Length >= 6 && jpegBytes[2] == MarkerPrefix && jpegBytes[3] == App0Marker)
        {
            int app0Len = BinaryPrimitives.ReadUInt16BigEndian(jpegBytes.AsSpan(4, 2));
            if (app0Len >= 2 && 4 + app0Len <= jpegBytes.Length)
                insertAt = 4 + app0Len;
        }

        byte[] result = new byte[jpegBytes.Length + 4 + payload.Length];
        jpegBytes.AsSpan(0, insertAt).CopyTo(result);
        result[insertAt] = MarkerPrefix;
        result[insertAt + 1] = ComMarker;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(insertAt + 2, 2), (ushort)segmentLength);
        payload.CopyTo(result.AsSpan(insertAt + 4));
        jpegBytes.AsSpan(insertAt).CopyTo(result.AsSpan(insertAt + 4 + payload.Length));
        return result;
    }

    /// <summary>
    /// Parse the cached original dimensions ("WxH") from a JPEG COM (0xFF 0xFE) segment without decoding pixels.
    /// Also validates JPEG marker structure up to Start of Scan (SOS) so truncated/corrupt cache entries miss safely.
    /// </summary>
    public static bool TryReadDimensions(string jpegPath, out int width, out int height)
    {
        width = 0;
        height = 0;

        try
        {
            using var stream = new FileStream(jpegPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 4)
                return false;

            Span<byte> header = stackalloc byte[2];
            if (stream.Read(header) != 2 || header[0] != MarkerPrefix || header[1] != SoiMarker)
                return false;

            string? comment = null;
            bool sawStartOfFrame = false;
            bool sawStartOfScan = false;

            while (stream.Position < stream.Length)
            {
                int b = stream.ReadByte();
                if (b != MarkerPrefix)
                    return false;

                int marker;
                do
                {
                    marker = stream.ReadByte();
                    if (marker < 0)
                        return false;
                } while (marker == MarkerPrefix);

                if (marker == 0x00 || marker == EoiMarker)
                    break;

                if (marker == SosMarker)
                {
                    sawStartOfScan = true;
                    break;
                }

                // Standalone restart / TEM markers have no length payload.
                if (marker is >= 0xD0 and <= 0xD7 or 0x01)
                    continue;

                if (stream.Read(header) != 2)
                    return false;

                int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(header);
                if (segmentLength < 2)
                    return false;

                int payloadLength = segmentLength - 2;
                if (stream.Position + payloadLength > stream.Length)
                    return false;

                if (IsStartOfFrameMarker((byte)marker))
                    sawStartOfFrame = true;

                if (marker == ComMarker && comment is null && payloadLength is > 0 and <= 128)
                {
                    byte[] buffer = new byte[payloadLength];
                    if (stream.Read(buffer, 0, payloadLength) != payloadLength)
                        return false;

                    string candidate = Encoding.UTF8.GetString(buffer);
                    if (TryParseDimensions(candidate, out width, out height))
                        comment = candidate;
                }
                else
                {
                    stream.Seek(payloadLength, SeekOrigin.Current);
                }
            }

            return comment is not null && sawStartOfFrame && sawStartOfScan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsStartOfFrameMarker(byte marker)
        => marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);

    private static bool TryParseDimensions(string text, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (text.Split('x') is [var w, var h] &&
            int.TryParse(w, out width) && width > 0 &&
            int.TryParse(h, out height) && height > 0)
            return true;

        width = 0;
        height = 0;
        return false;
    }
}
