using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.System;

internal static class MediaMetadataProbe
{
    private const int MaxIsoBoxIterations = 128;
    private const uint BoxTypeMoov = 0x6D6F6F76; // "moov"
    private const uint BoxTypeMvhd = 0x6D766864; // "mvhd"

    private const int PdfHeaderSearchBytes = 1024;
    private const int PdfLinearizedSearchBytes = 4096;
    private const long PdfHeadWindowBytes = 4L * 1024 * 1024;
    private const long PdfTailWindowBytes = 4L * 1024 * 1024;
    private const int PdfChunkBytes = 256 * 1024;
    private const int PdfChunkOverlapBytes = 32 * 1024;
    private const int PdfBoundarySafetyMargin = 64;
    private const int MaxReasonablePdfPageCount = 1_000_000;
    private const int MaxPdfDictBackwardScan = 4096;
    private const int MaxPdfDictForwardScan = 65536;
    private const int MaxDictionaryLookupsPerChunk = 256;

    private static readonly Guid IidIShellItem2 = new("7e9fb0d3-919f-4307-ab2e-9b1860310c93");

    internal static readonly PropertyKey PkeyMediaDuration = new(
        new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), 3);

    internal static readonly PropertyKey PkeyVideoFrameWidth = new(
        new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 3);

    internal static readonly PropertyKey PkeyVideoFrameHeight = new(
        new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 4);

    internal static readonly PropertyKey PkeyFileSize = new(
        new Guid("B725F130-47EF-101A-A5F1-02608C9EEBAC"), 12);

    private static readonly Regex PagesTypeRegex = new(
        @"/Type\s*/Pages(?![A-Za-z0-9_])",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex PageTypeRegex = new(
        @"/Type\s*/Page(?![A-Za-z0-9_])",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex LinearizedRegex = new(
        @"/Linearized(?![A-Za-z0-9_])",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    internal static FileMediaMetadata? TryProbeVideoMetadataOnCurrentSta(string fullPath, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return null;

        TimeSpan? duration = null;
        int? width = null;
        int? height = null;

        TryReadShellVideoPropertiesOnCurrentSta(fullPath, out duration, out width, out height);

        if (ct.IsCancellationRequested)
            return null;

        if (duration == null)
            duration = TryReadIsoBmffDuration(fullPath, ct);

        if (ct.IsCancellationRequested)
            return null;

        var metadata = new FileMediaMetadata(
            Duration: duration,
            VideoWidth: width,
            VideoHeight: height);

        return metadata.HasAny ? metadata : null;
    }

    internal static FileMediaMetadata? TryProbePdfMetadata(string fullPath, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return null;

        int? pageCount = TryReadPdfPageCount(fullPath, ct);
        if (ct.IsCancellationRequested || pageCount is not >= 1)
            return null;

        return new FileMediaMetadata(PageCount: pageCount);
    }

    internal static bool TryReadShellVideoPropertiesOnCurrentSta(
        string fullPath,
        out TimeSpan? duration,
        out int? width,
        out int? height)
    {
        duration = null;
        width = null;
        height = null;

        IShellItem2? item = null;
        try
        {
            Guid iid = IidIShellItem2;
            int hr = SHCreateItemFromParsingName(fullPath, 0, ref iid, out item);
            if (hr != 0 || item == null)
                return false;

            if (item.GetUInt64(in PkeyMediaDuration, out ulong durationTicks) == 0 &&
                durationTicks > 0 &&
                durationTicks <= (ulong)TimeSpan.MaxValue.Ticks)
            {
                duration = TimeSpan.FromTicks((long)durationTicks);
            }

            if (item.GetUInt32(in PkeyVideoFrameWidth, out uint frameWidth) == 0 &&
                frameWidth > 0 &&
                frameWidth <= int.MaxValue)
            {
                width = (int)frameWidth;
            }

            if (item.GetUInt32(in PkeyVideoFrameHeight, out uint frameHeight) == 0 &&
                frameHeight > 0 &&
                frameHeight <= int.MaxValue)
            {
                height = (int)frameHeight;
            }

            return duration.HasValue || (width > 0 && height > 0);
        }
        catch (Exception ex) when (ex is COMException or ExternalException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("读取 Shell 视频属性失败：{0}", ex.Message);
            return false;
        }
        finally
        {
            if (item != null)
                Marshal.FinalReleaseComObject(item);
        }
    }

    internal static ulong? TryReadShellUInt64PropertyOnCurrentSta(string fullPath, in PropertyKey key)
    {
        IShellItem2? item = null;
        try
        {
            Guid iid = IidIShellItem2;
            int hr = SHCreateItemFromParsingName(fullPath, 0, ref iid, out item);
            if (hr != 0 || item == null)
                return null;

            return item.GetUInt64(in key, out ulong value) == 0 ? value : null;
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            return null;
        }
        finally
        {
            if (item != null)
                Marshal.FinalReleaseComObject(item);
        }
    }

    internal static TimeSpan? TryReadIsoBmffDuration(string filePath, CancellationToken ct = default)
    {
        try
        {
            if (ct.IsCancellationRequested)
                return null;

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (!stream.CanSeek || stream.Length < 16)
                return null;

            long fileLength = stream.Length;
            long position = 0;

            for (int boxIndex = 0; boxIndex < MaxIsoBoxIterations && position < fileLength; boxIndex++)
            {
                if (ct.IsCancellationRequested)
                    return null;

                stream.Seek(position, SeekOrigin.Begin);
                if (!TryReadBoxHeader(stream, fileLength, out long boxEnd, out uint boxType, out long payloadStart))
                    return null;

                if (boxType == BoxTypeMoov)
                    return TryReadDurationFromMoov(stream, payloadStart, boxEnd, ct);

                position = boxEnd;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Trace.TraceWarning("解析 MP4/MOV 时长失败：{0}", ex.Message);
            return null;
        }
    }

    private static TimeSpan? TryReadDurationFromMoov(
        Stream stream,
        long moovStart,
        long moovEnd,
        CancellationToken ct)
    {
        long position = moovStart;
        for (int childIndex = 0; childIndex < MaxIsoBoxIterations && position < moovEnd; childIndex++)
        {
            if (ct.IsCancellationRequested)
                return null;

            stream.Seek(position, SeekOrigin.Begin);
            if (!TryReadBoxHeader(stream, moovEnd, out long boxEnd, out uint boxType, out long payloadStart))
                return null;

            if (boxType == BoxTypeMvhd)
                return TryReadMvhdDuration(stream, payloadStart, boxEnd);

            position = boxEnd;
        }

        return null;
    }

    private static bool TryReadBoxHeader(
        Stream stream,
        long containerEnd,
        out long boxEnd,
        out uint boxType,
        out long payloadStart)
    {
        boxEnd = 0;
        boxType = 0;
        payloadStart = 0;

        long position = stream.Position;
        if (containerEnd - position < 8)
            return false;

        Span<byte> header = stackalloc byte[8];
        if (!TryReadExact(stream, header))
            return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        boxType = BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);

        long headerSize = 8;
        long boxSize;
        if (size32 == 0)
        {
            boxSize = containerEnd - position;
        }
        else if (size32 == 1)
        {
            if (containerEnd - position < 16)
                return false;

            Span<byte> extSizeBuf = stackalloc byte[8];
            if (!TryReadExact(stream, extSizeBuf))
                return false;

            ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(extSizeBuf);
            if (size64 < 16 || size64 > (ulong)(containerEnd - position))
                return false;

            headerSize = 16;
            boxSize = (long)size64;
        }
        else if (size32 >= 8)
        {
            boxSize = size32;
        }
        else
        {
            return false;
        }

        if (boxSize < headerSize || boxSize > containerEnd - position)
            return false;

        payloadStart = position + headerSize;
        boxEnd = position + boxSize;
        return boxEnd > position;
    }

    private static TimeSpan? TryReadMvhdDuration(Stream stream, long payloadStart, long payloadEnd)
    {
        long payloadLength = payloadEnd - payloadStart;
        if (payloadLength < 20)
            return null;

        stream.Seek(payloadStart, SeekOrigin.Begin);
        int bytesToRead = (int)Math.Min(payloadLength, 32);
        Span<byte> data = stackalloc byte[bytesToRead];
        if (!TryReadExact(stream, data))
            return null;

        byte version = data[0];
        if (version == 0)
        {
            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
            uint duration = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, 4));
            if (timescale == 0 || duration == 0 || duration == uint.MaxValue)
                return null;

            return ComputeDuration(duration, timescale);
        }

        if (version == 1)
        {
            if (bytesToRead < 32)
                return null;

            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4));
            ulong duration = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(24, 8));
            if (timescale == 0 || duration == 0 || duration == ulong.MaxValue)
                return null;

            return ComputeDuration(duration, timescale);
        }

        return null;
    }

    private static TimeSpan? ComputeDuration(ulong duration, uint timescale)
    {
        if (timescale == 0 || duration == 0)
            return null;

        double ticks = ((double)duration / timescale) * TimeSpan.TicksPerSecond;
        if (double.IsNaN(ticks) || double.IsInfinity(ticks) || ticks < 1d || ticks >= TimeSpan.MaxValue.Ticks)
            return null;

        return TimeSpan.FromTicks((long)Math.Round(ticks));
    }

    internal static int? TryReadPdfPageCount(string filePath, CancellationToken ct = default)
    {
        try
        {
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(filePath))
                return null;

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (!stream.CanSeek || stream.Length < 8)
                return null;

            long fileLength = stream.Length;
            int probeLength = (int)Math.Min(fileLength, PdfLinearizedSearchBytes);
            byte[] headerBuffer = new byte[probeLength];
            int headerBytesRead = ReadUpTo(stream, headerBuffer, probeLength);
            if (headerBytesRead < 5)
                return null;

            int signatureWindow = Math.Min(headerBytesRead, PdfHeaderSearchBytes);
            if (headerBuffer.AsSpan(0, signatureWindow).IndexOf("%PDF-"u8) < 0)
                return null;

            string headerText = Encoding.Latin1.GetString(headerBuffer, 0, headerBytesRead);
            int linearizedPageCount = TryExtractLinearizedPageCount(headerText);

            int maxPagesCount = 0;
            int pageObjectCount = 0;
            byte[] chunkBuffer = new byte[(int)Math.Min(fileLength, PdfChunkBytes)];
            bool scannedFullFile = fileLength <= PdfHeadWindowBytes + PdfTailWindowBytes;

            if (scannedFullFile)
            {
                if (!ScanPdfRange(stream, chunkBuffer, 0, fileLength, countPageObjects: true, ref maxPagesCount, ref pageObjectCount, ct))
                    return null;
            }
            else
            {
                if (!ScanPdfRange(stream, chunkBuffer, 0, PdfHeadWindowBytes, countPageObjects: false, ref maxPagesCount, ref pageObjectCount, ct))
                    return null;

                long tailStart = Math.Max(PdfHeadWindowBytes, fileLength - PdfTailWindowBytes);
                if (!ScanPdfRange(stream, chunkBuffer, tailStart, fileLength, countPageObjects: false, ref maxPagesCount, ref pageObjectCount, ct))
                    return null;
            }

            if (maxPagesCount > 0)
                return maxPagesCount;

            int fallbackCount = scannedFullFile
                ? Math.Max(pageObjectCount, linearizedPageCount)
                : linearizedPageCount;
            return fallbackCount > 0 ? fallbackCount : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or RegexMatchTimeoutException)
        {
            Trace.TraceWarning("解析 PDF 页数失败：{0}", ex.Message);
            return null;
        }
    }

    private static bool ScanPdfRange(
        Stream stream,
        byte[] buffer,
        long rangeStart,
        long rangeEnd,
        bool countPageObjects,
        ref int maxPagesCount,
        ref int pageObjectCount,
        CancellationToken ct)
    {
        long chunkStart = rangeStart;
        long countedUpTo = rangeStart;

        while (chunkStart < rangeEnd)
        {
            if (ct.IsCancellationRequested)
                return false;

            int toRead = (int)Math.Min(buffer.Length, rangeEnd - chunkStart);
            stream.Seek(chunkStart, SeekOrigin.Begin);
            int bytesRead = ReadUpTo(stream, buffer, toRead);
            if (bytesRead <= 0)
                break;

            long chunkEnd = chunkStart + bytesRead;
            long safePageCountEnd = chunkEnd < rangeEnd
                ? Math.Max(countedUpTo, chunkEnd - PdfBoundarySafetyMargin)
                : chunkEnd;

            string text = Encoding.Latin1.GetString(buffer, 0, bytesRead);
            if (!ScanPdfChunk(text, chunkStart, countedUpTo, safePageCountEnd, countPageObjects, ref maxPagesCount, ref pageObjectCount, ct))
                return false;

            countedUpTo = safePageCountEnd;
            if (chunkEnd >= rangeEnd)
                break;

            long nextStart = chunkEnd - PdfChunkOverlapBytes;
            if (nextStart <= chunkStart)
                nextStart = chunkEnd;
            chunkStart = nextStart;
        }

        return true;
    }

    private static bool ScanPdfChunk(
        string text,
        long chunkFileStart,
        long pageCountWindowStart,
        long pageCountWindowEnd,
        bool countPageObjects,
        ref int maxPagesCount,
        ref int pageObjectCount,
        CancellationToken ct)
    {
        int dictionaryLookups = 0;
        foreach (Match match in PagesTypeRegex.Matches(text))
        {
            if (ct.IsCancellationRequested)
                return false;

            if (dictionaryLookups >= MaxDictionaryLookupsPerChunk)
                break;

            dictionaryLookups++;
            if (!TryFindEnclosingDictionary(text, match.Index, match.Index + match.Length, out int contentStart, out int contentEnd))
                continue;

            int? count = TryExtractTopLevelPositiveInt(text, contentStart, contentEnd, "/Count");
            if (count.HasValue && count.Value > maxPagesCount)
                maxPagesCount = count.Value;
        }

        if (countPageObjects)
        {
            foreach (Match match in PageTypeRegex.Matches(text))
            {
                if (ct.IsCancellationRequested)
                    return false;

                long absoluteOffset = chunkFileStart + match.Index;
                if (absoluteOffset >= pageCountWindowStart && absoluteOffset < pageCountWindowEnd)
                    pageObjectCount++;
            }
        }

        return !ct.IsCancellationRequested;
    }

    private static int TryExtractLinearizedPageCount(string headerText)
    {
        Match match = LinearizedRegex.Match(headerText);
        if (!match.Success)
            return 0;

        if (!TryFindEnclosingDictionary(headerText, match.Index, match.Index + match.Length, out int contentStart, out int contentEnd))
            return 0;

        return TryExtractTopLevelPositiveInt(headerText, contentStart, contentEnd, "/N") ?? 0;
    }

    private static bool TryFindEnclosingDictionary(
        string text,
        int matchStart,
        int matchEnd,
        out int contentStart,
        out int contentEnd)
    {
        contentStart = -1;
        contentEnd = -1;

        int backwardLimit = Math.Max(0, matchStart - MaxPdfDictBackwardScan);
        int depth = 0;
        for (int i = matchStart - 1; i >= backwardLimit; i--)
        {
            if (i >= 1 && text[i] == '>' && text[i - 1] == '>')
            {
                depth++;
                i--;
            }
            else if (i >= 1 && text[i] == '<' && text[i - 1] == '<')
            {
                if (depth == 0)
                {
                    contentStart = i + 1;
                    break;
                }

                depth--;
                i--;
            }
        }

        if (contentStart < 0)
            return false;

        int forwardLimit = Math.Min(text.Length - 1, matchEnd + MaxPdfDictForwardScan);
        depth = 0;
        for (int i = matchEnd; i < forwardLimit; i++)
        {
            if (text[i] == '<' && text[i + 1] == '<')
            {
                depth++;
                i++;
            }
            else if (text[i] == '>' && text[i + 1] == '>')
            {
                if (depth == 0)
                {
                    contentEnd = i;
                    return contentEnd > contentStart;
                }

                depth--;
                i++;
            }
        }

        return false;
    }

    private static int? TryExtractTopLevelPositiveInt(
        string text,
        int contentStart,
        int contentEnd,
        string keyName)
    {
        int nestedDepth = 0;
        int i = contentStart;

        while (i < contentEnd)
        {
            if (i + 1 < contentEnd && text[i] == '<' && text[i + 1] == '<')
            {
                nestedDepth++;
                i += 2;
                continue;
            }

            if (i + 1 < contentEnd && text[i] == '>' && text[i + 1] == '>')
            {
                if (nestedDepth > 0)
                    nestedDepth--;
                i += 2;
                continue;
            }

            if (nestedDepth == 0 &&
                text[i] == '/' &&
                i + keyName.Length < contentEnd &&
                text.AsSpan(i, keyName.Length).SequenceEqual(keyName.AsSpan()) &&
                IsPdfWhitespace(text[i + keyName.Length]))
            {
                int pos = i + keyName.Length;
                while (pos < contentEnd && IsPdfWhitespace(text[pos]))
                    pos++;

                int digitStart = pos;
                while (pos < contentEnd && text[pos] is >= '0' and <= '9')
                    pos++;

                int digitLen = pos - digitStart;
                if (digitLen > 0 && digitLen <= 7 &&
                    !IsFollowedByIndirectRef(text, pos, contentEnd) &&
                    int.TryParse(text.AsSpan(digitStart, digitLen), NumberStyles.None, CultureInfo.InvariantCulture, out int value) &&
                    value > 0 &&
                    value <= MaxReasonablePdfPageCount)
                {
                    return value;
                }
            }

            i++;
        }

        return null;
    }

    private static bool IsFollowedByIndirectRef(string text, int pos, int limit)
    {
        int i = pos;
        if (i >= limit || !IsPdfWhitespace(text[i]))
            return false;

        while (i < limit && IsPdfWhitespace(text[i]))
            i++;

        int genStart = i;
        while (i < limit && text[i] is >= '0' and <= '9')
            i++;

        if (i == genStart || i >= limit || !IsPdfWhitespace(text[i]))
            return false;

        while (i < limit && IsPdfWhitespace(text[i]))
            i++;

        if (i >= limit || text[i] != 'R')
            return false;

        int afterR = i + 1;
        return afterR >= limit || !IsPdfNameChar(text[afterR]);
    }

    private static bool IsPdfWhitespace(char ch)
        => ch is ' ' or '\t' or '\r' or '\n' or '\f' or '\0';

    private static bool IsPdfNameChar(char ch)
        => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';

    private static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer[totalRead..]);
            if (read <= 0)
                return false;
            totalRead += read;
        }

        return true;
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, int count)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int read = stream.Read(buffer, totalRead, count - totalRead);
            if (read <= 0)
                break;
            totalRead += read;
        }

        return totalRead;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly struct PropertyKey(Guid formatId, uint propertyId)
    {
        public readonly Guid FormatId = formatId;
        public readonly uint PropertyId = propertyId;
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem2? ppv);

    [ComImport]
    [Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        // IShellItem vtable slots
        [PreserveSig] int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out nint ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(nint psi, uint hint, out int piOrder);

        // IShellItem2 vtable slots
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out nint ppv);
        [PreserveSig] int GetPropertyStoreWithCreateObject(int flags, [MarshalAs(UnmanagedType.IUnknown)] object? punkCreateObject, ref Guid riid, out nint ppv);
        [PreserveSig] int GetPropertyStoreForKeys(nint rgKeys, uint cKeys, int flags, ref Guid riid, out nint ppv);
        [PreserveSig] int GetPropertyDescriptionList(in PropertyKey keyType, ref Guid riid, out nint ppv);
        [PreserveSig] int Update(nint pbc);
        [PreserveSig] int GetProperty(in PropertyKey key, out nint ppropvar);
        [PreserveSig] int GetCLSID(in PropertyKey key, out Guid pclsid);
        [PreserveSig] int GetFileTime(in PropertyKey key, out long pft);
        [PreserveSig] int GetInt32(in PropertyKey key, out int pi);
        [PreserveSig] int GetString(in PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string ppsz);
        [PreserveSig] int GetUInt32(in PropertyKey key, out uint pui);
        [PreserveSig] int GetUInt64(in PropertyKey key, out ulong pull);
        [PreserveSig] int GetBool(in PropertyKey key, [MarshalAs(UnmanagedType.Bool)] out bool pf);
    }
}
