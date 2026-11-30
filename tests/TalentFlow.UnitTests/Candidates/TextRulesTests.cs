using TalentFlow.Domain.Candidates;

namespace TalentFlow.UnitTests.Candidates;

public class TextRulesTests
{
    [Fact]
    public void Required_trims_and_returns_value() => Assert.Equal("Ana", TextRules.Required("  Ana  ", "name", 10));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Required_rejects_blank(string? value) =>
        Assert.Equal("name", Assert.Throws<CandidateValidationException>(() => TextRules.Required(value, "name", 10)).Field);

    [Fact]
    public void Optional_returns_null_for_blank() => Assert.Null(TextRules.Optional("   ", "x", 5));

    [Fact]
    public void Max_length_is_inclusive_and_error_does_not_echo_value()
    {
        Assert.Equal("12345", TextRules.Optional("12345", "x", 5));
        var ex = Assert.Throws<CandidateValidationException>(() => TextRules.Optional("secret-value", "x", 5));
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a\0b")]
    [InlineData("a\u0007b")]
    [InlineData("a\nb")]
    [InlineData("a\tb")]
    [InlineData("a\u202Eb")]
    [InlineData("a\u200Fb")]
    [InlineData("a\u2066b")]
    public void Single_line_rejects_controls_and_bidi(string value) =>
        Assert.Throws<CandidateValidationException>(() => TextRules.Optional(value, "x", 50));

    [Fact]
    public void Multiline_allows_newline_cr_tab_but_not_other_controls()
    {
        Assert.Equal("a\nb\r\n\tc", TextRules.Optional("a\nb\r\n\tc", "x", 50, multiline: true));
        Assert.Throws<CandidateValidationException>(() => TextRules.Optional("a\0b", "x", 50, multiline: true));
        Assert.Throws<CandidateValidationException>(() => TextRules.Optional("a\u202Eb", "x", 50, multiline: true));
    }

    [Fact]
    public void Html_like_text_is_kept_as_plain_text() =>
        Assert.Equal("C++ <templates> & A", TextRules.Optional("C++ <templates> & A", "x", 50));

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://example.com/a/b?x=1#f")]
    [InlineData("HTTPS://Example.com:8443/path")]
    public void Url_accepts_http_and_https(string url) => Assert.Equal(url, TextRules.Url(url, "url"));

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/x")]
    [InlineData("//evil.com")]
    [InlineData("example.com")]
    [InlineData("http:/example.com")]
    [InlineData("https://user:pass@example.com")]
    [InlineData("https://user@example.com")]
    [InlineData("https://exa mple.com")]
    [InlineData(" https://example.com x")]
    [InlineData("https://example.com/\0")]
    [InlineData("https://example.com/\r\nX: 1")]
    [InlineData("https://example.com/\u202E")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Url_rejects_unsafe_values_without_echo(string? url)
    {
        var ex = Assert.Throws<CandidateValidationException>(() => TextRules.Url(url, "url"));
        if (!string.IsNullOrWhiteSpace(url)) Assert.DoesNotContain(url.Trim(), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Url_length_limit_is_2048()
    {
        var ok = "https://example.com/" + new string('a', TextRules.MaxUrlLength - "https://example.com/".Length);
        Assert.Equal(TextRules.MaxUrlLength, ok.Length);
        Assert.Equal(ok, TextRules.Url(ok, "url"));
        Assert.Throws<CandidateValidationException>(() => TextRules.Url(ok + "a", "url"));
    }

    [Theory]
    [InlineData("../../x.pdf", "x.pdf")]
    [InlineData("..\\..\\win\\x.pdf", "x.pdf")]
    [InlineData("/etc/passwd", "passwd")]
    [InlineData("a\r\nX-Injected: 1.pdf", "aX-Injected 1.pdf")]
    [InlineData("na\"me;.pdf", "name.pdf")]
    [InlineData("cv\u202Efdp.exe", "cvfdp.exe")]
    [InlineData("  .hidden.pdf", "hidden.pdf")]
    [InlineData("a<b>|c?*.pdf", "abc.pdf")]
    public void SanitizeFileName_strips_dangerous_characters(string input, string expected) =>
        Assert.Equal(expected, TextRules.SanitizeFileName(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData("../")]
    public void SanitizeFileName_falls_back_to_resume(string? input) => Assert.Equal("resume", TextRules.SanitizeFileName(input));

    [Fact]
    public void SanitizeFileName_limits_to_100_chars() =>
        Assert.Equal(100, TextRules.SanitizeFileName(new string('a', 300) + ".pdf").Length);

    [Fact]
    public void Normalize_collapses_whitespace_and_uppercases() => Assert.Equal("C# DEV OPS", TextRules.Normalize("  c#   dev\tops "));

    [Fact]
    public void Period_rules()
    {
        var today = new DateOnly(2026, 6, 1);
        TextRules.Period(new DateOnly(2020, 1, 1), null, today, "s", "e");
        TextRules.Period(new DateOnly(2020, 1, 1), new DateOnly(2020, 1, 1), today, "s", "e");
        Assert.Equal("e", Assert.Throws<CandidateValidationException>(() => TextRules.Period(new DateOnly(2020, 2, 1), new DateOnly(2020, 1, 1), today, "s", "e")).Field);
        Assert.Equal("s", Assert.Throws<CandidateValidationException>(() => TextRules.Period(new DateOnly(2026, 6, 2), null, today, "s", "e")).Field);
        Assert.Equal("e", Assert.Throws<CandidateValidationException>(() => TextRules.Period(new DateOnly(2020, 1, 1), new DateOnly(2026, 6, 2), today, "s", "e")).Field);
    }
}
