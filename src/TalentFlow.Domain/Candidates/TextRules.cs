using System.Text;

namespace TalentFlow.Domain.Candidates;

/// <summary>Raised when user-supplied candidate data breaks a domain rule. Messages never include the offending value.</summary>
public sealed class CandidateValidationException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>Pure validation helpers for candidate free text, URLs and file names. Free text is plain text, never HTML.</summary>
public static class TextRules
{
    public const int MaxUrlLength = 2048;
    public const int MaxFileNameLength = 100;

    public static string Required(string? value, string field, int max, bool multiline = false)
    {
        var text = Optional(value, field, max, multiline);
        return text ?? throw new CandidateValidationException(field, $"{field} is required.");
    }

    public static string? Optional(string? value, string field, int max, bool multiline = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.Length > max) throw new CandidateValidationException(field, $"{field} must be at most {max} characters.");
        foreach (var c in text)
        {
            var allowedWhitespace = multiline && c is '\n' or '\r' or '\t';
            if (char.IsControl(c) && !allowedWhitespace)
                throw new CandidateValidationException(field, $"{field} contains invalid characters.");
            if (IsBidiControl(c)) throw new CandidateValidationException(field, $"{field} contains invalid characters.");
        }
        return text;
    }

    /// <summary>Collapses whitespace and upper-cases invariantly; used for case-insensitive uniqueness.</summary>
    public static string Normalize(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    /// <summary>Only absolute http/https URLs without user info, control characters or whitespace. The server never fetches them.</summary>
    public static string Url(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new CandidateValidationException(field, $"{field} is required.");
        var text = value.Trim();
        if (text.Length > MaxUrlLength) throw new CandidateValidationException(field, $"{field} is too long.");
        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || IsBidiControl(c)))
            throw new CandidateValidationException(field, $"{field} must be a valid http or https URL.");
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !text.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase))
            throw new CandidateValidationException(field, $"{field} must be a valid http or https URL.");
        return text;
    }

    /// <summary>Display-only name: no separators, controls, bidi characters; at most 100 chars. Never used for storage or headers.</summary>
    public static string SanitizeFileName(string? name)
    {
        var builder = new StringBuilder();
        foreach (var c in Path.GetFileName((name ?? string.Empty).Replace('\\', '/')))
        {
            if (char.IsControl(c) || IsBidiControl(c) || c is '/' or '\\' or '"' or ';' or ':' or '<' or '>' or '|' or '?' or '*') continue;
            builder.Append(c);
        }
        var cleaned = builder.ToString().Trim().TrimStart('.');
        if (cleaned.Length > MaxFileNameLength) cleaned = cleaned[..MaxFileNameLength];
        return cleaned.Length == 0 ? "resume" : cleaned;
    }

    public static void DateNotFuture(DateOnly date, DateOnly today, string field)
    {
        if (date > today) throw new CandidateValidationException(field, $"{field} cannot be in the future.");
    }

    public static void Period(DateOnly start, DateOnly? end, DateOnly today, string startField, string endField)
    {
        DateNotFuture(start, today, startField);
        if (end is null) return;
        if (end < start) throw new CandidateValidationException(endField, $"{endField} cannot be before {startField}.");
        DateNotFuture(end.Value, today, endField);
    }

    private static bool IsBidiControl(char c) => c is '‎' or '‏' or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩');
}
