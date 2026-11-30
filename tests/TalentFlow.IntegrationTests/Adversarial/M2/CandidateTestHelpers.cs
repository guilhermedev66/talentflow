using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using TalentFlow.Application.Candidates;

namespace TalentFlow.IntegrationTests.Adversarial.M2;

public abstract class CandidateAdversarialTestBase(PostgresFixture postgres)
    : AdversarialTestBase(postgres), IAsyncLifetime
{
    protected const string DefaultPassword = "correct horse battery staple";
    protected string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "tf-m2-adv-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Storage:Root", StorageRoot);
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        try { if (Directory.Exists(StorageRoot)) Directory.Delete(StorageRoot, recursive: true); }
        catch { /* best effort cleanup */ }
    }

    protected static object ValidProfileBody(string fullName = "Ada Candidate", string visibility = "Private") => new
    {
        fullName,
        headline = "Staff Security Engineer",
        summary = "Builds resilient APIs.\nFocuses on defense in depth.",
        phone = "+55 11 98765-4321",
        city = "Sao Paulo",
        state = "SP",
        country = "Brazil",
        visibility
    };

    protected async Task<(Guid ProfileId, string ETag)> CreateProfileAsync(Session user, string fullName = "Ada Candidate", string visibility = "Private")
    {
        using var response = await SendJsonAsync(HttpMethod.Put, "/api/candidates/me/profile", user, ValidProfileBody(fullName, visibility));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        AssertNoStore(response);
        var etag = response.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrWhiteSpace(etag));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (json.RootElement.GetProperty("id").GetGuid(), etag!);
    }

    protected async Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, Session? user, object? body = null,
        string? ifMatch = null, Guid? organizationHeader = null)
    {
        using var request = user is null
            ? new HttpRequestMessage(method, path)
            : AuthorizedRequest(method, path, user);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (organizationHeader is not null) request.Headers.Add("X-Organization-Id", organizationHeader.Value.ToString());
        return await Client.SendAsync(request);
    }

    protected async Task<HttpResponseMessage> UploadResumeAsync(Session? user, byte[] bytes, string fileName,
        string contentType = "application/octet-stream", string path = "/api/candidates/me/resumes",
        Dictionary<string, string>? extraFields = null)
    {
        using var request = user is null
            ? new HttpRequestMessage(HttpMethod.Post, path)
            : AuthorizedRequest(HttpMethod.Post, path, user);
        var content = new MultipartFormDataContent();
        if (extraFields is not null)
        {
            foreach (var (key, value) in extraFields)
                content.Add(new StringContent(value), key);
        }
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(file, "file", fileName);
        request.Content = content;
        return await Client.SendAsync(request);
    }

    protected static void AssertNoStore(HttpResponseMessage response)
    {
        var cc = response.Headers.CacheControl?.ToString();
        Assert.NotNull(cc);
        Assert.Contains("no-store", cc, StringComparison.OrdinalIgnoreCase);
    }

    protected static void AssertProblemJson(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        AssertNoStore(response);
    }

    protected static byte[] MakeValidPdf(string uniqueMarker = "v1") =>
        Encoding.ASCII.GetBytes($"%PDF-1.4\n% {uniqueMarker}\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

    protected static byte[] MakeValidDocx(string bodyText = "Resume content", Action<ZipArchive>? customize = null,
        string? customContentTypesXml = null, bool includeDocumentXml = true, bool emitUtf8Bom = false)
    {
        var contentTypes = customContentTypesXml ??
            $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/word/document.xml" ContentType="{ResumeContentValidator.DocxMainContentType}"/>
            </Types>
            """;

        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddTextEntry(archive, "[Content_Types].xml", contentTypes, emitUtf8Bom: emitUtf8Bom);
            if (includeDocumentXml)
            {
                AddTextEntry(archive, "word/document.xml",
                    $"""<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>{bodyText}</w:t></w:r></w:p></w:body></w:document>""",
                    emitUtf8Bom: emitUtf8Bom);
            }
            customize?.Invoke(archive);
        }
        return ms.ToArray();
    }

    protected static void AddTextEntry(ZipArchive archive, string name, string text,
        CompressionLevel level = CompressionLevel.Optimal, bool emitUtf8Bom = false)
    {
        var entry = archive.CreateEntry(name, level);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitUtf8Bom));
        writer.Write(text);
    }

    protected static byte[] MakeDocxWithForgedDeclaredSize(int realUncompressedBytes, uint forgedDeclaredSize)
    {
        var payload = new byte[realUncompressedBytes];
        Array.Fill(payload, (byte)'A');
        var zip = MakeValidDocx(customize: archive =>
        {
            var entry = archive.CreateEntry("word/bomb.xml", CompressionLevel.SmallestSize);
            using var stream = entry.Open();
            stream.Write(payload, 0, payload.Length);
        });

        // Patch uncompressed size in both Local File Header (PK\x03\x04) and Central Directory Header (PK\x01\x02)
        // for the "word/bomb.xml" entry so any validator trusting ZipArchiveEntry.Length sees only forgedDeclaredSize.
        var targetName = Encoding.ASCII.GetBytes("word/bomb.xml");
        var patchedLocal = false;
        var patchedCentral = false;
        for (var i = 0; i <= zip.Length - 30 - targetName.Length; i++)
        {
            if (zip[i] == 'P' && zip[i + 1] == 'K' && zip[i + 2] == 3 && zip[i + 3] == 4)
            {
                var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(i + 26, 2));
                if (nameLen == targetName.Length && zip.AsSpan(i + 30, nameLen).SequenceEqual(targetName))
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(i + 22, 4), forgedDeclaredSize);
                    patchedLocal = true;
                }
            }
            else if (i <= zip.Length - 46 - targetName.Length && zip[i] == 'P' && zip[i + 1] == 'K' && zip[i + 2] == 1 && zip[i + 3] == 2)
            {
                var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(i + 28, 2));
                if (nameLen == targetName.Length && zip.AsSpan(i + 46, nameLen).SequenceEqual(targetName))
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(i + 24, 4), forgedDeclaredSize);
                    patchedCentral = true;
                }
            }
        }
        Assert.True(patchedLocal && patchedCentral, "Failed to patch ZIP uncompressed size headers.");
        return zip;
    }
}
