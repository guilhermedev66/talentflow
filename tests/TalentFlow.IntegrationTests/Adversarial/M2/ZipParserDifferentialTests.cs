using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using TalentFlow.Application.Candidates;

namespace TalentFlow.IntegrationTests.Adversarial.M2;

/// <summary>
/// TDD regression tests for M2_CODE_REVIEW.md findings I1, I2 and O1 against ResumeContentValidator's custom ZIP parser,
/// plus a positive control for legitimate streaming-mode DOCX files with Data Descriptors (flag bit 3).
/// </summary>
[Collection(AdversarialCollection.Name)]
public sealed class ZipParserDifferentialTests(PostgresFixture postgres) : CandidateAdversarialTestBase(postgres)
{
    private const string ValidContentTypes =
        $"""
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
          <Default Extension="xml" ContentType="application/xml"/>
          <Override PartName="/word/document.xml" ContentType="{ResumeContentValidator.DocxMainContentType}"/>
        </Types>
        """;

    private const string ValidDocumentXml =
        """<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Resume</w:t></w:r></w:p></w:body></w:document>""";

    // ---------- POSITIVE CONTROL (must ALWAYS pass: 201 Created) ----------

    [Fact]
    public async Task Streaming_docx_with_data_descriptor_flag_bit_3_is_accepted_201()
    {
        // Legitimate DOCX produced by streaming writers (e.g., LibreOffice/Word/ZipOutputStream):
        // bit 3 (0x0008) set in both LFH and CD; LFH crc/comp/uncomp are 0; 16-byte Data Descriptor follows compressed data;
        // Central Directory holds the real crc32, compressedSize and uncompressedSize.
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes, useDataDescriptor: true),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml, useDataDescriptor: true)
        ]);

        using var res = await UploadResumeAsync(user, bytes, "streaming-valid.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        AssertNoStore(res);
    }

    // ---------- M2-CR-I1: Duplicate entries & case-insensitive collisions ----------

    [Fact]
    [Trait("finding", "M2-CR-I1")]
    public async Task Duplicate_content_types_with_malicious_first_entry_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var maliciousContentTypes =
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE Types [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Override PartName="/word/document.xml" ContentType="application/vnd.ms-word.document.macroEnabled.main+xml"/>
            </Types>
            """;

        // First entry is malicious (XXE + macroEnabled); second entry with identical name is benign -> last-wins bypasses check!
        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", maliciousContentTypes),
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml)
        ]);

        using var res = await UploadResumeAsync(user, bytes, "dup-secret-name.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
        Assert.DoesNotContain("dup-secret-name", await res.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("finding", "M2-CR-I1")]
    public async Task Case_insensitive_duplicate_entry_names_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var macroContentTypes =
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Override PartName="/word/document.xml" ContentType="application/vnd.ms-word.document.macroEnabled.main+xml"/>
            </Types>
            """;

        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[content_types].xml", macroContentTypes),
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml)
        ]);

        using var res = await UploadResumeAsync(user, bytes, "case-collision-secret.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
        Assert.DoesNotContain("case-collision-secret", await res.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    // ---------- M2-CR-I2: LFH vs CD divergence, overlapping entries, cdOffset overlap, multi-disk, CRC-32 ----------

    [Fact]
    [Trait("finding", "M2-CR-I2")]
    public async Task Local_header_with_divergent_sizes_when_not_streaming_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        // Bit 3 is 0 (no Data Descriptor), yet LFH declares 26 MB uncompressed while CD declares the true small size.
        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml) with { LocalUncompressedOverride = 26_000_000u }
        ]);

        using var res = await UploadResumeAsync(user, bytes, "lfh-size-mismatch.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
        Assert.DoesNotContain("lfh-size-mismatch", await res.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("finding", "M2-CR-I2")]
    public async Task Local_header_with_encryption_flag_set_while_cd_clear_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml) with { LocalFlagsOverride = 0x0001 }
        ]);

        using var res = await UploadResumeAsync(user, bytes, "lfh-encrypted-flag.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("finding", "M2-CR-I2")]
    public async Task Overlapping_central_directory_entries_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        // Two distinct entries whose compressed byte ranges overlap:
        // "word/outer.xml" (Stored) has its data region encompassing the LFH + compressed data of "word/document.xml".
        var bytes = BuildZipWithOverlappingEntry();

        using var res = await UploadResumeAsync(user, bytes, "overlap-entries.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("finding", "M2-CR-I2")]
    public async Task Entry_whose_data_overlaps_central_directory_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var bytes = BuildZipWithEntryOverlappingCentralDirectory();

        using var res = await UploadResumeAsync(user, bytes, "overlap-cd.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("finding", "M2-CR-I2")]
    public async Task Multi_disk_eocd_archive_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml)
        ], diskNumber: 1);

        using var res = await UploadResumeAsync(user, bytes, "multi-disk.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("finding", "M2-CR-I2")]
    public async Task Corrupted_crc32_entry_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml) with { CorruptCrc = true }
        ]);

        using var res = await UploadResumeAsync(user, bytes, "bad-crc32.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    // ---------- M2-CR-O1: Bidi/RTLO in entry name & macroEnabled Default/Override ----------

    [Fact]
    [Trait("finding", "M2-CR-O1")]
    public async Task Entry_name_with_rtlo_bidi_control_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", ValidContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml),
            RawEntry.Deflated("word/safe\u202Etxt.xml", "<x/>")
        ]);

        using var res = await UploadResumeAsync(user, bytes, "rtlo-entry.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("finding", "M2-CR-O1")]
    public async Task Content_types_with_macro_enabled_override_or_vba_default_must_be_rejected_400()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var sneakyContentTypes =
            $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="bin" ContentType="application/vnd.ms-office.vbaProject"/>
              <Override PartName="/word/document.xml" ContentType="{ResumeContentValidator.DocxMainContentType}"/>
              <Override PartName="/WORD/document.xml" ContentType="application/vnd.ms-word.document.macroEnabled.main+xml"/>
            </Types>
            """;

        var bytes = BuildRawZip(
        [
            RawEntry.Deflated("[Content_Types].xml", sneakyContentTypes),
            RawEntry.Deflated("word/document.xml", ValidDocumentXml)
        ]);

        using var res = await UploadResumeAsync(user, bytes, "macro-default.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
    }

    // ---------- Raw ZIP builders ----------

    private sealed record RawEntry(
        string Name,
        ushort Method,
        byte[] Uncompressed,
        byte[] Compressed,
        uint Crc32,
        bool UseDataDescriptor = false,
        ushort? LocalFlagsOverride = null,
        uint? LocalUncompressedOverride = null,
        bool CorruptCrc = false)
    {
        public static RawEntry Deflated(string name, string text, bool useDataDescriptor = false)
        {
            var raw = Encoding.UTF8.GetBytes(text);
            using var ms = new MemoryStream();
            using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(raw, 0, raw.Length);
            return new RawEntry(name, 8, raw, ms.ToArray(), ComputeCrc32(raw), useDataDescriptor);
        }

        public static RawEntry Stored(string name, byte[] raw) =>
            new(name, 0, raw, raw, ComputeCrc32(raw));
    }

    private static byte[] BuildRawZip(RawEntry[] entries, ushort diskNumber = 0)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        var offsets = new uint[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            offsets[i] = (uint)ms.Position;
            var nameBytes = Encoding.UTF8.GetBytes(e.Name);
            var cdFlags = (ushort)(e.UseDataDescriptor ? 0x0008 : 0x0000);
            var lfhFlags = e.LocalFlagsOverride ?? cdFlags;
            var crc = e.CorruptCrc ? e.Crc32 ^ 0xDEADBEEFu : e.Crc32;
            var lfhCrc = e.UseDataDescriptor ? 0u : crc;
            var lfhComp = e.UseDataDescriptor ? 0u : (uint)e.Compressed.Length;
            var lfhUncomp = e.LocalUncompressedOverride ?? (e.UseDataDescriptor ? 0u : (uint)e.Uncompressed.Length);

            bw.Write(0x04034b50u);
            bw.Write((ushort)20);
            bw.Write(lfhFlags);
            bw.Write(e.Method);
            bw.Write(0u);
            bw.Write(lfhCrc);
            bw.Write(lfhComp);
            bw.Write(lfhUncomp);
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)0);
            bw.Write(nameBytes);
            bw.Write(e.Compressed);

            if (e.UseDataDescriptor)
            {
                bw.Write(0x08074b50u);
                bw.Write(crc);
                bw.Write((uint)e.Compressed.Length);
                bw.Write((uint)e.Uncompressed.Length);
            }
        }

        var cdOffset = (uint)ms.Position;
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var nameBytes = Encoding.UTF8.GetBytes(e.Name);
            var cdFlags = (ushort)(e.UseDataDescriptor ? 0x0008 : 0x0000);
            var crc = e.CorruptCrc ? e.Crc32 ^ 0xDEADBEEFu : e.Crc32;

            bw.Write(0x02014b50u);
            bw.Write((ushort)20);
            bw.Write((ushort)20);
            bw.Write(cdFlags);
            bw.Write(e.Method);
            bw.Write(0u);
            bw.Write(crc);
            bw.Write((uint)e.Compressed.Length);
            bw.Write((uint)e.Uncompressed.Length);
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write(0u);
            bw.Write(offsets[i]);
            bw.Write(nameBytes);
        }

        var cdSize = (uint)ms.Position - cdOffset;
        bw.Write(0x06054b50u);
        bw.Write(diskNumber);
        bw.Write((ushort)0);
        bw.Write((ushort)entries.Length);
        bw.Write((ushort)entries.Length);
        bw.Write(cdSize);
        bw.Write(cdOffset);
        bw.Write((ushort)0);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildZipWithOverlappingEntry()
    {
        // Place Stored entry "word/outer.xml" whose data region literally encompasses the LFH + data of "word/document.xml"!
        var ct = RawEntry.Deflated("[Content_Types].xml", ValidContentTypes);
        var doc = RawEntry.Deflated("word/document.xml", ValidDocumentXml);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // 1. [Content_Types].xml
        var ctOffset = (uint)ms.Position;
        WriteLocalHeader(bw, ct.Name, ct.Method, ct.Crc32, (uint)ct.Compressed.Length, (uint)ct.Uncompressed.Length);
        bw.Write(ct.Compressed);

        // 2. Stored entry "word/outer.xml" starting here; its payload will be the exact bytes of doc's LFH + compressed data!
        var outerOffset = (uint)ms.Position;
        var docNameBytes = Encoding.UTF8.GetBytes(doc.Name);
        var innerTotalLen = (uint)(30 + docNameBytes.Length + doc.Compressed.Length);
        WriteLocalHeader(bw, "word/outer.xml", 0, 0u, innerTotalLen, innerTotalLen);

        // 3. word/document.xml starts INSIDE word/outer.xml's Stored payload!
        var docOffset = (uint)ms.Position;
        WriteLocalHeader(bw, doc.Name, doc.Method, doc.Crc32, (uint)doc.Compressed.Length, (uint)doc.Uncompressed.Length);
        bw.Write(doc.Compressed);

        // Patch outer's CRC32 to be authentic over the overlapped bytes
        var outerCrc = ComputeCrc32(ms.ToArray().AsSpan((int)docOffset, (int)innerTotalLen));
        ms.Position = outerOffset + 14;
        bw.Write(outerCrc);
        ms.Position = ms.Length;

        var cdOffset = (uint)ms.Position;
        WriteCdHeader(bw, ct.Name, ct.Method, ct.Crc32, (uint)ct.Compressed.Length, (uint)ct.Uncompressed.Length, ctOffset);
        WriteCdHeader(bw, "word/outer.xml", 0, outerCrc, innerTotalLen, innerTotalLen, outerOffset);
        WriteCdHeader(bw, doc.Name, doc.Method, doc.Crc32, (uint)doc.Compressed.Length, (uint)doc.Uncompressed.Length, docOffset);
        var cdSize = (uint)ms.Position - cdOffset;

        WriteEocd(bw, 3, cdSize, cdOffset);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildZipWithEntryOverlappingCentralDirectory()
    {
        // Stored entry "word/tail.xml" placed immediately before Central Directory, with CompressedSize = 20 bytes
        // extending 20 bytes INTO the Central Directory (start + CompressedSize > cdOffset, <= data.Length).
        var ct = RawEntry.Deflated("[Content_Types].xml", ValidContentTypes);
        var doc = RawEntry.Deflated("word/document.xml", ValidDocumentXml);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        var ctOffset = (uint)ms.Position;
        WriteLocalHeader(bw, ct.Name, ct.Method, ct.Crc32, (uint)ct.Compressed.Length, (uint)ct.Uncompressed.Length);
        bw.Write(ct.Compressed);

        var docOffset = (uint)ms.Position;
        WriteLocalHeader(bw, doc.Name, doc.Method, doc.Crc32, (uint)doc.Compressed.Length, (uint)doc.Uncompressed.Length);
        bw.Write(doc.Compressed);

        var tailOffset = (uint)ms.Position;
        const uint overlapLen = 20u;
        WriteLocalHeader(bw, "word/tail.xml", 0, 0u, overlapLen, overlapLen);
        // Write 0 data bytes here: Central Directory begins immediately at tail's dataStart!
        var cdOffset = (uint)ms.Position;
        WriteCdHeader(bw, ct.Name, ct.Method, ct.Crc32, (uint)ct.Compressed.Length, (uint)ct.Uncompressed.Length, ctOffset);
        WriteCdHeader(bw, doc.Name, doc.Method, doc.Crc32, (uint)doc.Compressed.Length, (uint)doc.Uncompressed.Length, docOffset);
        var tailCdPos = (int)ms.Position;
        WriteCdHeader(bw, "word/tail.xml", 0, 0u, overlapLen, overlapLen, tailOffset);
        var cdSize = (uint)ms.Position - cdOffset;

        WriteEocd(bw, 3, cdSize, cdOffset);
        bw.Flush();
        var bytes = ms.ToArray();
        // Patch authentic CRC32 in both LFH and CD over the 20 CD bytes that word/tail.xml overlaps
        var tailCrc = ComputeCrc32(bytes.AsSpan((int)cdOffset, (int)overlapLen));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan((int)tailOffset + 14, 4), tailCrc);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(tailCdPos + 16, 4), tailCrc);
        return bytes;
    }

    private static void WriteLocalHeader(BinaryWriter bw, string name, ushort method, uint crc, uint comp, uint uncomp)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        bw.Write(0x04034b50u);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write(method);
        bw.Write(0u);
        bw.Write(crc);
        bw.Write(comp);
        bw.Write(uncomp);
        bw.Write((ushort)nameBytes.Length);
        bw.Write((ushort)0);
        bw.Write(nameBytes);
    }

    private static void WriteCdHeader(BinaryWriter bw, string name, ushort method, uint crc, uint comp, uint uncomp, uint localOffset)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        bw.Write(0x02014b50u);
        bw.Write((ushort)20);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write(method);
        bw.Write(0u);
        bw.Write(crc);
        bw.Write(comp);
        bw.Write(uncomp);
        bw.Write((ushort)nameBytes.Length);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(localOffset);
        bw.Write(nameBytes);
    }

    private static void WriteEocd(BinaryWriter bw, ushort count, uint cdSize, uint cdOffset)
    {
        bw.Write(0x06054b50u);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(count);
        bw.Write(count);
        bw.Write(cdSize);
        bw.Write(cdOffset);
        bw.Write((ushort)0);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
