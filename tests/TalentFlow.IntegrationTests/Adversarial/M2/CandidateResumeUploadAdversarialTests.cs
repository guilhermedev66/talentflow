using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentFlow.Application.Candidates;

namespace TalentFlow.IntegrationTests.Adversarial.M2;

[Collection(AdversarialCollection.Name)]
public sealed class CandidateResumeUploadAdversarialTests(PostgresFixture postgres) : CandidateAdversarialTestBase(postgres)
{
    [Fact]
    public async Task Valid_pdf_and_docx_are_accepted_ignoring_forged_content_type_and_extension()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        using var pdfRes = await UploadResumeAsync(user, MakeValidPdf("valid-pdf"), "totally-not-pdf.exe", "text/html");
        Assert.Equal(HttpStatusCode.Created, pdfRes.StatusCode);
        AssertNoStore(pdfRes);
        using var pdfJson = JsonDocument.Parse(await pdfRes.Content.ReadAsStringAsync());
        Assert.Equal("application/pdf", pdfJson.RootElement.GetProperty("contentType").GetString());
        Assert.True(pdfJson.RootElement.GetProperty("isCurrent").GetBoolean());

        using var docxRes = await UploadResumeAsync(user, MakeValidDocx("Valid DOCX resume"), "fake.png", "image/png");
        Assert.Equal(HttpStatusCode.Created, docxRes.StatusCode);
        AssertNoStore(docxRes);
        using var docxJson = JsonDocument.Parse(await docxRes.Content.ReadAsStringAsync());
        var docxId = docxJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            docxJson.RootElement.GetProperty("contentType").GetString());
        Assert.False(docxJson.RootElement.GetProperty("isCurrent").GetBoolean());

        using var dl = await SendJsonAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{docxId}/download", user);
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document", dl.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"resume-{docxId:N}.docx", dl.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
    }

    [Fact]
    [Trait("finding", "M2-ADV-003")]
    public async Task Valid_docx_with_utf8_bom_in_content_types_should_be_accepted()
    {
        // XML 1.0 / OOXML allows UTF-8 BOM in [Content_Types].xml (emitted by Word and .NET StreamWriter(..., Encoding.UTF8)).
        // ResumeContentValidator.cs:104 uses Encoding.UTF8.GetString(...) + StringReader, preserving '\uFEFF' and throwing XmlException.
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        using var docxRes = await UploadResumeAsync(user, MakeValidDocx("Valid BOM DOCX", emitUtf8Bom: true), "resume.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        Assert.Equal(HttpStatusCode.Created, docxRes.StatusCode);
    }

    [Fact]
    public async Task Oversized_file_5mb_plus_1_byte_is_rejected_with_413_and_writes_nothing_to_storage()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        // 5 MB + 1 byte (passes multipart 5MB+64KB envelope, rejected by 5 MB file limit).
        var justOver5Mb = new byte[5 * 1024 * 1024 + 1];
        Encoding.ASCII.GetBytes("%PDF-1.4\n").CopyTo(justOver5Mb, 0);
        Encoding.ASCII.GetBytes("\n%%EOF\n").CopyTo(justOver5Mb, justOver5Mb.Length - 7);

        using var res1 = await UploadResumeAsync(user, justOver5Mb, "over-5mb.pdf", "application/pdf");
        AssertProblemJson(res1, HttpStatusCode.RequestEntityTooLarge);
        Assert.True(!Directory.Exists(StorageRoot) || Directory.GetFiles(StorageRoot).Length == 0);
    }

    [Fact]
    [Trait("finding", "M2-ADV-002")]
    public async Task Oversized_chunked_multipart_above_request_limit_should_return_413_not_400()
    {
        // docs/API_CONTRACTS.md:77 specifies "request limit 5 MB + 64 KB; larger -> 413".
        // Without a declared Content-Length header, ReadFormAsync hits MultipartBodyLengthLimit and throws InvalidDataException,
        // which CandidateResumesController.cs:53 catches as generic Exception and maps to 400 instead of 413.
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var overRequestLimit = new byte[5 * 1024 * 1024 + 128 * 1024];
        Encoding.ASCII.GetBytes("%PDF-1.4\n").CopyTo(overRequestLimit, 0);
        Encoding.ASCII.GetBytes("\n%%EOF\n").CopyTo(overRequestLimit, overRequestLimit.Length - 7);

        using var res = await UploadResumeAsync(user, overRequestLimit, "over-envelope.pdf", "application/pdf");
        AssertProblemJson(res, HttpStatusCode.RequestEntityTooLarge);
        Assert.True(!Directory.Exists(StorageRoot) || Directory.GetFiles(StorageRoot).Length == 0);
    }

    [Fact]
    public async Task Disguised_executables_html_svg_plain_zip_and_polyglot_pdfs_are_rejected_without_leaking_filename()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var plainZip = MakePlainZip();
        var pdfWithoutEof = Encoding.ASCII.GetBytes("%PDF-1.4\n<html><script>alert(1)</script></html>");
        var pdfBadVersion = Encoding.ASCII.GetBytes("%PDF-9.9\n1 0 obj\nendobj\n%%EOF\n");
        var pdfEofTooFar = Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n" + new string('X', 1500));

        var malicious = new (string Label, byte[] Bytes, string FileName, string ContentType)[]
        {
            ("PE executable as .pdf", Encoding.ASCII.GetBytes("MZ\x90\x00\x03\x00\x00\x00This program cannot be run"), "secret-pe-john-doe.pdf", "application/pdf"),
            ("ELF executable as .pdf", [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0], "secret-elf-john-doe.pdf", "application/pdf"),
            ("HTML with forged PDF Content-Type", Encoding.UTF8.GetBytes("<!doctype html><html><script>alert(1)</script></html>"), "secret-html-john-doe.pdf", "application/pdf"),
            ("SVG with forged PDF Content-Type", Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>"), "secret-svg-john-doe.pdf", "application/pdf"),
            ("Plain ZIP with forged DOCX Content-Type", plainZip, "secret-zip-john-doe.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
            ("Polyglot PDF without %%EOF", pdfWithoutEof, "secret-polyglot-john-doe.pdf", "application/pdf"),
            ("PDF with unsupported version %PDF-9.", pdfBadVersion, "secret-badver-john-doe.pdf", "application/pdf"),
            ("PDF with %%EOF outside last 1024 bytes", pdfEofTooFar, "secret-far-eof-john-doe.pdf", "application/pdf")
        };

        foreach (var (label, bytes, fileName, contentType) in malicious)
        {
            using var res = await UploadResumeAsync(user, bytes, fileName, contentType);
            Assert.True(res.StatusCode == HttpStatusCode.BadRequest, $"{label}: expected 400 but got {(int)res.StatusCode}");
            AssertProblemJson(res, HttpStatusCode.BadRequest);
            var body = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain("john-doe", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(StorageRoot, body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(!Directory.Exists(StorageRoot) || Directory.GetFiles(StorageRoot).Length == 0);
    }

    [Fact]
    public async Task Adulterated_docx_docm_xxe_and_zip_bombs_are_rejected()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        // 1. .docm macro-enabled content type in [Content_Types].xml
        var macroContentTypes =
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Override PartName="/word/document.xml" ContentType="application/vnd.ms-word.document.macroEnabled.main+xml"/>
            </Types>
            """;
        var docmByContentType = MakeValidDocx(customContentTypesXml: macroContentTypes);

        // 2. DOCX containing word/vbaProject.bin
        var docmWithVba = MakeValidDocx(customize: a => AddTextEntry(a, "word/vbaProject.bin", "fake-macro-binary"));

        // 3. DOCX missing word/document.xml
        var missingDocument = MakeValidDocx(includeDocumentXml: false);

        // 4. DOCX with DTD / XXE in [Content_Types].xml
        var xxeContentTypes =
            $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE Types [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Override PartName="/word/document.xml" ContentType="{ResumeContentValidator.DocxMainContentType}"/>
            </Types>
            """;
        var xxeDocx = MakeValidDocx(customContentTypesXml: xxeContentTypes);

        // 5. DOCX with path-traversal entry inside archive
        var traversalZip = MakeValidDocx(customize: a => AddTextEntry(a, "../escape.txt", "pwned"));

        // 6. Zip-bomb: >200 entries (201 entries total)
        var tooManyEntries = MakeValidDocx(customize: a =>
        {
            for (var i = 0; i < 200; i++) AddTextEntry(a, $"word/e{i}.xml", "<x/>");
        });

        // 7. Zip-bomb: compression ratio >100:1 while under 25 MB uncompressed (2 MB zeroes -> ~2 KB compressed)
        var highRatioBomb = MakeValidDocx(customize: a =>
        {
            var entry = a.CreateEntry("word/zeros.xml", CompressionLevel.SmallestSize);
            using var s = entry.Open();
            var buf = new byte[2 * 1024 * 1024];
            s.Write(buf, 0, buf.Length);
        });

        var cases = new (string Label, byte[] Bytes)[]
        {
            ("docm macroEnabled content-type", docmByContentType),
            ("docm with word/vbaProject.bin", docmWithVba),
            ("docx missing word/document.xml", missingDocument),
            ("docx with DTD/XXE in [Content_Types].xml", xxeDocx),
            ("docx with ../ entry", traversalZip),
            ("zip-bomb >200 entries", tooManyEntries),
            ("zip-bomb ratio >100:1", highRatioBomb)
        };

        foreach (var (label, bytes) in cases)
        {
            using var res = await UploadResumeAsync(user, bytes, "bad-resume-secret-name.docx",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
            Assert.True(res.StatusCode == HttpStatusCode.BadRequest, $"{label}: expected 400, got {(int)res.StatusCode}");
            AssertProblemJson(res, HttpStatusCode.BadRequest);
            var body = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain("bad-resume-secret-name", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("XmlException", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("InvalidDataException", body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(!Directory.Exists(StorageRoot) || Directory.GetFiles(StorageRoot).Length == 0);
    }

    [Fact]
    [Trait("finding", "M2-ADV-004")]
    public async Task Zip_bomb_with_forged_header_uncompressed_size_should_be_rejected()
    {
        // Forged ZIP header declares uncompressedSize=10 while the real Deflate stream expands to 26 MB (>25 MB cap).
        // On .NET 10, ZipArchiveEntry.Open() passes the declared uncompressedSize to DeflateStream, silently truncating
        // reads at 10 bytes so ResumeContentValidator.ReadBounded() accepts the 26 MB zip-bomb (201 Created).
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var forgedHeaderBomb = MakeDocxWithForgedDeclaredSize(26 * 1024 * 1024, forgedDeclaredSize: 10);
        Assert.True(forgedHeaderBomb.Length < 1024 * 1024, "Forged bomb should compress well under 1 MB.");

        using var res = await UploadResumeAsync(user, forgedHeaderBomb, "forged-bomb.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        AssertProblemJson(res, HttpStatusCode.BadRequest);
        Assert.True(!Directory.Exists(StorageRoot) || Directory.GetFiles(StorageRoot).Length == 0);
    }

    [Fact]
    public async Task Path_traversal_filename_cannot_escape_storage_and_download_headers_are_hardened()
    {
        var user = await CreateSessionAsync();
        await CreateProfileAsync(user);

        var pdfBytes = MakeValidPdf("safe-content");
        var hostileName = "../../escape\r\nX-Injected: pwned;\u202Eresume.html";
        using var upload = await UploadResumeAsync(user, pdfBytes, hostileName, "text/html");
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        using var json = JsonDocument.Parse(await upload.Content.ReadAsStringAsync());
        var resumeId = json.RootElement.GetProperty("id").GetGuid();
        var displayName = json.RootElement.GetProperty("originalFileName").GetString()!;
        Assert.DoesNotContain("..", displayName, StringComparison.Ordinal);
        Assert.DoesNotContain("/", displayName, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", displayName, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", displayName, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", displayName, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", displayName, StringComparison.Ordinal);

        // Verify storage contains strictly 1 GUID-named file inside StorageRoot and nothing escaped to parent.
        var filesOnDisk = Directory.GetFiles(StorageRoot);
        Assert.Single(filesOnDisk);
        var storedFileName = Path.GetFileName(filesOnDisk[0]);
        Assert.True(Guid.TryParseExact(storedFileName, "N", out var storageKey));
        var parentDir = Path.GetDirectoryName(StorageRoot)!;
        Assert.False(File.Exists(Path.Combine(parentDir, "x.pdf")));

        using var dl = await SendJsonAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{resumeId}/download", user);
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal("application/pdf", dl.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", dl.Content.Headers.ContentDisposition?.DispositionType);
        var dlName = dl.Content.Headers.ContentDisposition?.FileName?.Trim('"');
        Assert.Equal($"resume-{resumeId:N}.pdf", dlName);
        Assert.DoesNotContain("escape", dlName!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("html", dlName!, StringComparison.OrdinalIgnoreCase);
        Assert.False(dl.Headers.Contains("X-Injected"));
        Assert.Equal("nosniff", dl.Headers.GetValues("X-Content-Type-Options").Single());
        var csp = dl.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("sandbox", csp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("default-src 'none'", csp, StringComparison.OrdinalIgnoreCase);
        AssertNoStore(dl);
        Assert.Equal(pdfBytes, await dl.Content.ReadAsByteArrayAsync());

        // Delete soft-deletes in DB and physically removes binary after commit.
        using var del = await SendJsonAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{resumeId}", user);
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        AssertNoStore(del);
        Assert.False(File.Exists(Path.Combine(StorageRoot, storageKey.ToString("N"))));
        Assert.Empty(Directory.GetFiles(StorageRoot));

        // Soft-deleted resume cannot be downloaded, set-current, or deleted again.
        using var dlAfter = await SendJsonAsync(HttpMethod.Get, $"/api/candidates/me/resumes/{resumeId}/download", user);
        AssertProblemJson(dlAfter, HttpStatusCode.NotFound);
        using var scAfter = await SendJsonAsync(HttpMethod.Post, $"/api/candidates/me/resumes/{resumeId}/set-current", user);
        AssertProblemJson(scAfter, HttpStatusCode.NotFound);
        using var delAfter = await SendJsonAsync(HttpMethod.Delete, $"/api/candidates/me/resumes/{resumeId}", user);
        AssertProblemJson(delAfter, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Concurrent_fifth_and_sixth_resume_uploads_admit_one_reject_one_and_leave_zero_orphan_files()
    {
        var user = await CreateSessionAsync();
        var (profileId, _) = await CreateProfileAsync(user);

        for (var i = 1; i <= 4; i++)
        {
            using var res = await UploadResumeAsync(user, MakeValidPdf($"file-{i}"), $"cv-{i}.pdf", "application/pdf");
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }
        Assert.Equal(4, Directory.GetFiles(StorageRoot).Length);

        var gate = new TaskCompletionSource();
        var t1 = Task.Run(async () => { await gate.Task; return await UploadResumeAsync(user, MakeValidPdf("race-5"), "cv-5.pdf", "application/pdf"); });
        var t2 = Task.Run(async () => { await gate.Task; return await UploadResumeAsync(user, MakeValidPdf("race-6"), "cv-6.pdf", "application/pdf"); });
        gate.SetResult();
        var responses = await Task.WhenAll(t1, t2);
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Single(responses, r => r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity);
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }

        var activeRows = await InDbAsync(db => db.ResumeFiles.Where(r => r.CandidateProfileId == profileId).ToListAsync());
        Assert.Equal(5, activeRows.Count);
        Assert.Single(activeRows, r => r.IsCurrent);

        var diskFiles = Directory.GetFiles(StorageRoot).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        var dbKeys = activeRows.Select(r => r.StorageKey.ToString("N")).OrderBy(x => x).ToArray();
        Assert.Equal(dbKeys, diskFiles);
    }

    [Fact]
    public async Task Concurrent_set_current_preserves_exactly_one_current_resume()
    {
        var user = await CreateSessionAsync();
        var (profileId, _) = await CreateProfileAsync(user);

        var ids = new List<Guid>();
        for (var i = 1; i <= 3; i++)
        {
            using var res = await UploadResumeAsync(user, MakeValidPdf($"sc-{i}"), $"sc-{i}.pdf", "application/pdf");
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            ids.Add(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid());
        }

        var gate = new TaskCompletionSource();
        var tasks = ids.Select(id => Task.Run(async () =>
        {
            await gate.Task;
            return await SendJsonAsync(HttpMethod.Post, $"/api/candidates/me/resumes/{id}/set-current", user);
        })).ToArray();
        gate.SetResult();
        var responses = await Task.WhenAll(tasks);
        try
        {
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }

        var currentCount = await InDbAsync(db => db.ResumeFiles.CountAsync(r => r.CandidateProfileId == profileId && r.IsCurrent));
        Assert.Equal(1, currentCount);
    }

    private static byte[] MakePlainZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            AddTextEntry(zip, "hello.txt", "not a docx");
        return ms.ToArray();
    }
}
