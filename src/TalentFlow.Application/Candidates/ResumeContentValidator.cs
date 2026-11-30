using System.IO.Compression;
using System.Text;
using System.Xml;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.Application.Candidates;

public enum ResumeRejection { None, Empty, TooLarge, UnknownType, InvalidPdf, InvalidDocx }

public readonly record struct ResumeValidationResult(ResumeKind? Kind, ResumeRejection Rejection)
{
    public bool IsValid => Kind is not null;
    public static ResumeValidationResult Ok(ResumeKind kind) => new(kind, ResumeRejection.None);
    public static ResumeValidationResult Reject(ResumeRejection reason) => new(null, reason);
}

/// <summary>
/// Content based validation (magic bytes and structure) of resume uploads. Client supplied content type and extension are
/// never consulted. This is NOT malware scanning; see docs/SECURITY.md.
/// </summary>
public static class ResumeContentValidator
{
    public const int MaxEntries = 200;
    public const long MaxUncompressedBytes = 25L * 1024 * 1024;
    public const int MaxCompressionRatio = 100;
    public const string DocxMainContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";

    public static ResumeValidationResult Validate(ReadOnlySpan<byte> content)
    {
        if (content.Length == 0) return ResumeValidationResult.Reject(ResumeRejection.Empty);
        if (content.Length > ResumeFile.MaxSizeBytes) return ResumeValidationResult.Reject(ResumeRejection.TooLarge);
        if (content.StartsWith("%PDF-"u8)) return IsPdf(content) ? ResumeValidationResult.Ok(ResumeKind.Pdf) : ResumeValidationResult.Reject(ResumeRejection.InvalidPdf);
        if (content.Length >= 4 && content[0] == (byte)'P' && content[1] == (byte)'K' && content[2] == 3 && content[3] == 4)
            return IsDocx(content.ToArray()) ? ResumeValidationResult.Ok(ResumeKind.Docx) : ResumeValidationResult.Reject(ResumeRejection.InvalidDocx);
        return ResumeValidationResult.Reject(ResumeRejection.UnknownType);
    }

    private static bool IsPdf(ReadOnlySpan<byte> content)
    {
        if (!(content.StartsWith("%PDF-1."u8) || content.StartsWith("%PDF-2."u8))) return false;
        if (content.Length < 16) return false;
        var tail = content[Math.Max(0, content.Length - 1024)..];
        return tail.IndexOf("%%EOF"u8) >= 0;
    }

    /// <summary>
    /// Parses the ZIP structure itself (central directory + local headers) instead of trusting ZipArchive, because
    /// ZipArchiveEntry.Open() truncates reads at the DECLARED uncompressed size, which would hide a forged-header zip bomb.
    /// Every entry is inflated with an own DeflateStream over the raw compressed bytes; the REAL byte count and CRC-32 must
    /// match the central directory, local headers must agree with it, entry ranges must not overlap, and names must be unique
    /// (case-insensitively) so that every ZIP reader sees the same archive.
    /// </summary>
    private static bool IsDocx(byte[] content)
    {
        try
        {
            if (!TryReadCentralDirectory(content, out var entries, out var cdOffset)) return false;
            if (entries.Count is 0 or > MaxEntries) return false;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ranges = new List<(long Start, long End)>();
            long total = 0;
            var hasDocument = false;
            byte[]? contentTypes = null;
            foreach (var entry in entries)
            {
                var name = entry.Name;
                if (name.Length == 0 || name.Length > 260 || name.StartsWith('/') || name.StartsWith('\\') || name.Contains("..", StringComparison.Ordinal)
                    || name.Contains('\\') || name.Any(c => char.IsControl(c) || IsBidiControl(c)) || (name.Length > 1 && name[1] == ':'))
                    return false;
                if (!names.Add(name)) return false;                 // duplicates, also differing only by case
                if (name.Contains("vbaProject", StringComparison.OrdinalIgnoreCase)) return false;
                if (entry.Method is not (0 or 8)) return false;     // only Stored and Deflate
                if (entry.Encrypted || entry.Zip64) return false;

                if (!TryGetLocalData(content, entry, cdOffset, out var dataStart, out var rangeEnd)) return false;
                ranges.Add((entry.LocalOffset, rangeEnd));

                if (name.EndsWith('/')) { if (entry.UncompressedSize != 0) return false; continue; }
                if (entry.Method == 0 && entry.CompressedSize != entry.UncompressedSize) return false;
                if (entry.UncompressedSize > MaxUncompressedBytes - total) return false;
                if (entry.CompressedSize > 0 && entry.UncompressedSize > 1024 * 1024
                    && entry.UncompressedSize / (double)entry.CompressedSize > MaxCompressionRatio) return false;

                var isContentTypes = name.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase);
                if (isContentTypes && entry.UncompressedSize > 1024 * 1024) return false;
                var real = Inflate(content, dataStart, entry, isContentTypes, out var data, out var crc);
                if (real != entry.UncompressedSize) return false;   // forged or inconsistent header
                if (crc != entry.Crc32) return false;
                total += real;
                if (total > MaxUncompressedBytes) return false;
                if (name.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase)) hasDocument = true;
                if (isContentTypes) contentTypes = data;
            }

            ranges.Sort((x, y) => x.Start.CompareTo(y.Start));
            for (var i = 1; i < ranges.Count; i++)
                if (ranges[i].Start < ranges[i - 1].End) return false;   // overlapping entries

            if (total / (double)content.Length > MaxCompressionRatio && total > 1024 * 1024) return false;
            return hasDocument && contentTypes is not null && HasStrictDocxContentType(contentTypes);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or XmlException or NotSupportedException or ArgumentException
                                      or UnauthorizedAccessException or OverflowException or IndexOutOfRangeException)
        {
            return false; // never surface archive or parser details
        }
    }

    private static bool IsBidiControl(char c) => c is '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private sealed record ZipEntryInfo(string Name, int Flags, int Method, uint Crc32, long CompressedSize, long UncompressedSize,
        long LocalOffset, bool Encrypted, bool Zip64, byte[] NameBytes);

    private static bool TryReadCentralDirectory(byte[] data, out List<ZipEntryInfo> entries, out long cdOffsetOut)
    {
        entries = [];
        cdOffsetOut = 0;
        if (data.Length < 22) return false;
        var min = Math.Max(0, data.Length - 22 - 65535);
        var eocd = -1;
        for (var i = data.Length - 22; i >= min; i--)
            if (data[i] == 0x50 && data[i + 1] == 0x4b && data[i + 2] == 5 && data[i + 3] == 6) { eocd = i; break; }
        if (eocd < 0) return false;
        var diskNumber = BitConverter.ToUInt16(data, eocd + 4);
        var cdStartDisk = BitConverter.ToUInt16(data, eocd + 6);
        var entriesOnDisk = BitConverter.ToUInt16(data, eocd + 8);
        var count = BitConverter.ToUInt16(data, eocd + 10);
        var cdSize = BitConverter.ToUInt32(data, eocd + 12);
        var cdOffset = BitConverter.ToUInt32(data, eocd + 16);
        var comment = BitConverter.ToUInt16(data, eocd + 20);
        if (diskNumber != 0 || cdStartDisk != 0 || entriesOnDisk != count) return false;   // single-disk archives only
        if (eocd + 22 + comment != data.Length) return false;               // no trailing data after the archive
        if (count is 0 or > MaxEntries || count == 0xFFFF || cdOffset == 0xFFFFFFFF) return false;
        if ((long)cdOffset + cdSize > eocd) return false;
        cdOffsetOut = cdOffset;

        var pos = (int)cdOffset;
        for (var i = 0; i < count; i++)
        {
            if (pos + 46 > eocd || BitConverter.ToUInt32(data, pos) != 0x02014b50) return false;
            var flags = BitConverter.ToUInt16(data, pos + 8);
            var method = BitConverter.ToUInt16(data, pos + 10);
            var crc = BitConverter.ToUInt32(data, pos + 16);
            var comp = BitConverter.ToUInt32(data, pos + 20);
            var uncomp = BitConverter.ToUInt32(data, pos + 24);
            var nameLen = BitConverter.ToUInt16(data, pos + 28);
            var extraLen = BitConverter.ToUInt16(data, pos + 30);
            var commentLen = BitConverter.ToUInt16(data, pos + 32);
            var localOffset = BitConverter.ToUInt32(data, pos + 42);
            if (pos + 46 + nameLen + extraLen + commentLen > eocd) return false;
            var nameBytes = data.AsSpan(pos + 46, nameLen).ToArray();
            var zip64 = comp == 0xFFFFFFFF || uncomp == 0xFFFFFFFF || localOffset == 0xFFFFFFFF;
            entries.Add(new ZipEntryInfo(Encoding.UTF8.GetString(nameBytes), flags, method, crc, comp, uncomp, localOffset,
                (flags & 1) != 0, zip64, nameBytes));
            pos += 46 + nameLen + extraLen + commentLen;
        }
        return pos == cdOffset + cdSize;
    }

    private static bool TryGetLocalData(byte[] data, ZipEntryInfo entry, long cdOffset, out int dataStart, out long rangeEnd)
    {
        dataStart = 0; rangeEnd = 0;
        var h = entry.LocalOffset;
        if (h + 30 > data.Length || BitConverter.ToUInt32(data, (int)h) != 0x04034b50) return false;
        var flags = BitConverter.ToUInt16(data, (int)h + 6);
        var method = BitConverter.ToUInt16(data, (int)h + 8);
        var crc = BitConverter.ToUInt32(data, (int)h + 14);
        var comp = BitConverter.ToUInt32(data, (int)h + 18);
        var uncomp = BitConverter.ToUInt32(data, (int)h + 22);
        var nameLen = BitConverter.ToUInt16(data, (int)h + 26);
        var extraLen = BitConverter.ToUInt16(data, (int)h + 28);
        // The local header must agree with the central directory, otherwise two readers can see different archives.
        if (flags != entry.Flags || (flags & 1) != 0 || method != entry.Method || nameLen != entry.NameBytes.Length) return false;
        var descriptor = (flags & 0x8) != 0;
        if (descriptor)
        {
            // Streaming writers leave the sizes zero in the local header (the real values are in the descriptor / central directory).
            var zeros = crc == 0 && comp == 0 && uncomp == 0;
            var same = crc == entry.Crc32 && comp == entry.CompressedSize && uncomp == entry.UncompressedSize;
            if (!zeros && !same) return false;
        }
        else if (crc != entry.Crc32 || comp != entry.CompressedSize || uncomp != entry.UncompressedSize) return false;

        var start = h + 30 + nameLen + extraLen;
        var end = start + entry.CompressedSize;
        if (end > cdOffset || end > data.Length) return false;       // data must stay before the central directory
        if (!data.AsSpan((int)h + 30, nameLen).SequenceEqual(entry.NameBytes)) return false;
        dataStart = (int)start;
        rangeEnd = end + (descriptor ? 12 : 0);                       // minimal data descriptor size
        return true;
    }

    /// <returns>The REAL number of bytes produced, stopping one byte past the declared size.</returns>
    private static long Inflate(byte[] content, int start, ZipEntryInfo entry, bool keep, out byte[]? kept, out uint crc)
    {
        kept = null;
        crc = 0;
        using var raw = new MemoryStream(content, start, (int)entry.CompressedSize, writable: false);
        using Stream source = entry.Method == 0 ? raw : new DeflateStream(raw, CompressionMode.Decompress);
        var buffer = new byte[16 * 1024];
        var sink = keep ? new MemoryStream() : null;
        var state = 0xFFFFFFFFu;
        long total = 0;
        int n;
        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += n;
            if (total > entry.UncompressedSize) return total;    // more than declared: caller rejects
            state = Crc32Update(state, buffer, n);
            sink?.Write(buffer, 0, n);
        }
        crc = ~state;
        kept = sink?.ToArray();
        return total;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static uint Crc32Update(uint state, byte[] buffer, int count)
    {
        for (var i = 0; i < count; i++) state = Crc32Table[(state ^ buffer[i]) & 0xFF] ^ (state >> 8);
        return state;
    }

    private static bool HasStrictDocxContentType(byte[] xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = 1024 * 1024
        };
        using var reader = XmlReader.Create(new MemoryStream(xml, writable: false), settings); // honors BOM / encoding declaration
        var mainParts = 0;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName is not ("Override" or "Default")) continue;
            var type = reader.GetAttribute("ContentType") ?? string.Empty;
            // Macro-enabled or VBA content types are never accepted, whatever the part name or its casing.
            if (type.Contains("macroEnabled", StringComparison.OrdinalIgnoreCase) || type.Contains("vbaProject", StringComparison.OrdinalIgnoreCase)) return false;
            if (reader.LocalName != "Override") continue;
            var part = reader.GetAttribute("PartName");
            if (string.Equals(part, "/word/document.xml", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(type, DocxMainContentType, StringComparison.Ordinal)) return false; // e.g. template
                mainParts++;
            }
        }
        return mainParts == 1;
    }
}
