using System.IO.Compression;
using System.Text;
using TalentFlow.Application.Candidates;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.UnitTests.Candidates;

public class ResumeContentValidatorTests
{
    private const string Main = ResumeContentValidator.DocxMainContentType;
    private const string MacroMain = "application/vnd.ms-word.document.macroEnabled.main+xml";

    private static byte[] Pdf(string version = "1.7", string tail = "\n%%EOF\n") =>
        Encoding.ASCII.GetBytes($"%PDF-{version}\n1 0 obj\n<<>>\nendobj\n{tail}");

    private static string ContentTypes(string type) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
        "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
        $"<Override PartName=\"/word/document.xml\" ContentType=\"{type}\"/></Types>";

    private static byte[] Zip(IEnumerable<(string Name, byte[] Data)> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var s = entry.Open();
                s.Write(data);
            }
        return ms.ToArray();
    }

    private static byte[] Docx(string contentTypes, params (string, byte[])[] extra)
    {
        var entries = new List<(string, byte[])>
        {
            ("[Content_Types].xml", Encoding.UTF8.GetBytes(contentTypes)),
            ("word/document.xml", Encoding.UTF8.GetBytes("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"/>"))
        };
        entries.AddRange(extra);
        return Zip(entries);
    }

    [Fact]
    public void Valid_pdf_is_accepted()
    {
        var result = ResumeContentValidator.Validate(Pdf());
        Assert.True(result.IsValid);
        Assert.Equal(ResumeKind.Pdf, result.Kind);
        Assert.Equal(ResumeKind.Pdf, ResumeContentValidator.Validate(Pdf("2.0")).Kind);
    }

    [Fact]
    public void Pdf_missing_eof_is_rejected() =>
        Assert.Equal(ResumeRejection.InvalidPdf, ResumeContentValidator.Validate(Pdf(tail: "trailing")).Rejection);

    [Fact]
    public void Pdf_with_eof_only_outside_last_kilobyte_is_rejected()
    {
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n" + new string('x', 2000));
        Assert.Equal(ResumeRejection.InvalidPdf, ResumeContentValidator.Validate(bytes).Rejection);
    }

    [Fact]
    public void Polyglot_pdf_html_without_structure_is_rejected() =>
        Assert.Equal(ResumeRejection.InvalidPdf, ResumeContentValidator.Validate(Encoding.ASCII.GetBytes("%PDF-1.4\n<html><script>alert(1)</script></html>")).Rejection);

    [Theory]
    [InlineData("3.0")]
    [InlineData("0.9")]
    public void Unsupported_pdf_versions_are_rejected(string version) =>
        Assert.Equal(ResumeRejection.InvalidPdf, ResumeContentValidator.Validate(Pdf(version)).Rejection);

    [Theory]
    [InlineData("MZ\u0090\u0000\u0003\u0000\u0000\u0000")]
    [InlineData("<html><body>hi</body></html>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")]
    [InlineData("GIF89a......")]
    [InlineData("plain text %PDF-1.7 %%EOF")]
    public void Other_content_is_unknown_type(string text) =>
        Assert.Equal(ResumeRejection.UnknownType, ResumeContentValidator.Validate(Encoding.Latin1.GetBytes(text)).Rejection);

    [Fact]
    public void Empty_and_oversized_are_rejected()
    {
        Assert.Equal(ResumeRejection.Empty, ResumeContentValidator.Validate([]).Rejection);
        var big = new byte[ResumeFile.MaxSizeBytes + 1];
        Encoding.ASCII.GetBytes("%PDF-1.7").CopyTo(big, 0);
        Assert.Equal(ResumeRejection.TooLarge, ResumeContentValidator.Validate(big).Rejection);
    }

    [Fact]
    public void Valid_docx_is_accepted()
    {
        var result = ResumeContentValidator.Validate(Docx(ContentTypes(Main), ("word/styles.xml", "<s/>"u8.ToArray())));
        Assert.True(result.IsValid);
        Assert.Equal(ResumeKind.Docx, result.Kind);
    }

    [Fact]
    public void Generic_zip_is_rejected_as_invalid_docx() =>
        Assert.Equal(ResumeRejection.InvalidDocx, ResumeContentValidator.Validate(Zip([("readme.txt", "hi"u8.ToArray())])).Rejection);

    [Fact]
    public void Docx_without_document_xml_is_rejected() =>
        Assert.False(ResumeContentValidator.Validate(Zip([("[Content_Types].xml", Encoding.UTF8.GetBytes(ContentTypes(Main)))])).IsValid);

    [Fact]
    public void Docx_without_content_types_is_rejected() =>
        Assert.False(ResumeContentValidator.Validate(Zip([("word/document.xml", "<a/>"u8.ToArray())])).IsValid);

    [Fact]
    public void Docx_with_vba_project_is_rejected() =>
        Assert.False(ResumeContentValidator.Validate(Docx(ContentTypes(Main), ("word/vbaProject.bin", [1, 2, 3]))).IsValid);

    [Fact]
    public void Docm_macro_content_type_is_rejected() =>
        Assert.False(ResumeContentValidator.Validate(Docx(ContentTypes(MacroMain))).IsValid);

    [Fact]
    public void Content_types_without_document_override_is_rejected() =>
        Assert.False(ResumeContentValidator.Validate(Docx(
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>")).IsValid);

    [Theory]
    [InlineData("word/../evil.txt")]
    [InlineData("../evil.txt")]
    [InlineData("/abs/evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("word\\evil.txt")]
    public void Docx_with_path_traversal_entry_is_rejected(string name) =>
        Assert.False(ResumeContentValidator.Validate(Docx(ContentTypes(Main), (name, [1]))).IsValid);

    [Fact]
    public void Docx_with_more_than_200_entries_is_rejected()
    {
        var extras = Enumerable.Range(0, ResumeContentValidator.MaxEntries).Select(i => ($"word/media/{i}.xml", new byte[] { 1 })).ToArray();
        Assert.False(ResumeContentValidator.Validate(Docx(ContentTypes(Main), extras)).IsValid); // 202 entries
    }

    [Fact]
    public void Docx_with_exactly_200_entries_is_accepted()
    {
        var extras = Enumerable.Range(0, ResumeContentValidator.MaxEntries - 2).Select(i => ($"word/media/{i}.xml", new byte[] { 1 })).ToArray();
        Assert.True(ResumeContentValidator.Validate(Docx(ContentTypes(Main), extras)).IsValid);
    }

    [Fact]
    public void Docx_with_dtd_or_external_entity_in_content_types_is_rejected()
    {
        var xml = "<?xml version=\"1.0\"?><!DOCTYPE Types [<!ENTITY xxe SYSTEM \"file:///etc/passwd\"><!ENTITY a \"aaaa\">]>" +
                  $"<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Override PartName=\"/word/document.xml\" ContentType=\"{Main}\"/><x>&xxe;&a;</x></Types>";
        Assert.False(ResumeContentValidator.Validate(Docx(xml)).IsValid);
    }

    [Fact]
    public void Zip_bomb_exceeding_uncompressed_limit_is_rejected()
    {
        var zeros = new byte[(int)ResumeContentValidator.MaxUncompressedBytes + 1024 * 1024];
        var bomb = Docx(ContentTypes(Main), ("word/media/bomb.xml", zeros));
        Assert.True(bomb.Length < ResumeFile.MaxSizeBytes, "fixture must fit under the upload limit");
        Assert.False(ResumeContentValidator.Validate(bomb).IsValid);
    }

    [Fact]
    public void High_compression_ratio_entry_is_rejected_even_under_total_limit()
    {
        var zeros = new byte[8 * 1024 * 1024];
        Assert.False(ResumeContentValidator.Validate(Docx(ContentTypes(Main), ("word/media/zeros.xml", zeros))).IsValid);
    }

    [Fact]
    public void Truncated_or_corrupted_zip_is_rejected_without_exception()
    {
        var valid = Docx(ContentTypes(Main));
        Assert.False(ResumeContentValidator.Validate(valid.AsSpan(0, valid.Length / 2)).IsValid);
        Assert.False(ResumeContentValidator.Validate([(byte)'P', (byte)'K', 3, 4]).IsValid);
        var corrupt = valid.ToArray();
        for (var i = 30; i < corrupt.Length; i += 7) corrupt[i] ^= 0xFF;
        Assert.False(ResumeContentValidator.Validate(corrupt).IsValid);
    }

    [Fact]
    public void Rejection_never_depends_on_declared_name_or_type()
    {
        // Validator only receives bytes: an executable is rejected no matter what it is called.
        Assert.Equal(ResumeRejection.UnknownType, ResumeContentValidator.Validate("MZ-executable-renamed.pdf"u8).Rejection);
    }
}
