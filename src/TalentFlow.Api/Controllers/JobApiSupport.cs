using Microsoft.AspNetCore.Mvc;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.Api.Controllers;

/// <summary>Shared helpers for the M3 controllers. Error bodies carry field names and generic messages only, never submitted values.</summary>
public static class JobApiSupport
{
    /// <summary>Parses a named enum value (case-insensitive). Numeric strings and undefined values are rejected.</summary>
    public static T ParseEnum<T>(string? value, string field) where T : struct, Enum
    {
        if (!TryParseNamedEnum<T>(value, out var parsed)) throw new JobValidationException(field, $"{field} is invalid.");
        return parsed;
    }

    /// <summary>
    /// The single strict enum parser: the text must start with an ASCII letter (so "1", "-1", "+1" and every other numeric form are
    /// rejected before <see cref="Enum.TryParse{TEnum}(string?, bool, out TEnum)"/> can accept them) and name ONE defined member.
    /// </summary>
    public static bool TryParseNamedEnum<T>(string? value, out T parsed) where T : struct, Enum
    {
        parsed = default;
        var text = value?.Trim();
        // One identifier made only of ASCII letters: no digits or signs ("1", "-1", "+1"), no separators ("A, B" is a bitwise OR in Enum.TryParse
        // even for enums without [Flags]), no spaces. No enum of the domain needs anything else.
        return !string.IsNullOrEmpty(text) && text.All(char.IsAsciiLetter)
            && Enum.TryParse(text, ignoreCase: true, out parsed) && Enum.IsDefined(parsed);
    }

    public static T? ParseOptionalEnum<T>(string? value, string field) where T : struct, Enum =>
        string.IsNullOrWhiteSpace(value) ? null : ParseEnum<T>(value, field);

    public static ValidationProblemDetails Problem(JobValidationException e) =>
        new(new Dictionary<string, string[]> { [e.Field] = [e.Message] });

    /// <summary>The weak ETag/If-Match representation of the job's xmin version.</summary>
    public static string ETag(uint version) => $"\"{version}\"";

    /// <summary>Parses an If-Match header into a version; null when absent, malformed or a wildcard.</summary>
    public static bool TryParseIfMatch(string? header, out uint version)
    {
        version = 0;
        if (string.IsNullOrWhiteSpace(header)) return false;
        var raw = header.Trim();
        if (raw.StartsWith("W/", StringComparison.Ordinal)) raw = raw[2..];
        raw = raw.Trim('"');
        return uint.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out version);
    }
}
