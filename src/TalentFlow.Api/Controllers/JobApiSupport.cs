using Microsoft.AspNetCore.Mvc;
using TalentFlow.Domain.Jobs;

namespace TalentFlow.Api.Controllers;

/// <summary>Shared helpers for the M3 controllers. Error bodies carry field names and generic messages only, never submitted values.</summary>
public static class JobApiSupport
{
    /// <summary>Parses a named enum value (case-insensitive). Numeric strings and undefined values are rejected.</summary>
    public static T ParseEnum<T>(string? value, string field) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value) || char.IsDigit(value.Trim()[0]) || value.Trim()[0] == '-'
            || !Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new JobValidationException(field, $"{field} is invalid.");
        return parsed;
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
