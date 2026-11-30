using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TalentFlow.Domain.Candidates;

namespace TalentFlow.Domain.Jobs;

public sealed class JobValidationException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>Raised for an illegal state transition or edit for the current status (mapped to 409).</summary>
public sealed class JobStateException(string message) : Exception(message);

public enum JobStatus { Draft = 1, Published = 2, Paused = 3, Closed = 4, Archived = 5 }
public enum WorkMode { OnSite = 1, Hybrid = 2, Remote = 3 }
public enum EmploymentType { FullTime = 1, PartTime = 2, Contract = 3, Temporary = 4, Internship = 5, Freelance = 6 }
public enum SeniorityLevel { Intern = 1, Junior = 2, Mid = 3, Senior = 4, Lead = 5, Director = 6 }
public enum RequirementKind { Skill = 1, Experience = 2, Education = 3, Language = 4, Other = 5 }

/// <summary>Single source of truth of the job lifecycle.</summary>
public static class JobStateMachine
{
    private static readonly Dictionary<JobStatus, JobStatus[]> Allowed = new()
    {
        [JobStatus.Draft] = [JobStatus.Published, JobStatus.Archived],
        [JobStatus.Published] = [JobStatus.Paused, JobStatus.Closed],
        [JobStatus.Paused] = [JobStatus.Published, JobStatus.Closed],
        [JobStatus.Closed] = [JobStatus.Archived],
        [JobStatus.Archived] = []
    };

    public static bool CanTransition(JobStatus from, JobStatus to) => Allowed.TryGetValue(from, out var next) && next.Contains(to);
    public static IReadOnlyList<JobStatus> NextStates(JobStatus from) => Allowed.TryGetValue(from, out var next) ? next : [];
}

/// <summary>Validation helpers for job text, salary and enums. Free text is plain text, never HTML.</summary>
public static class JobRules
{
    public const int MaxTitle = 120, MaxDescription = 10_000, MaxLocation = 120, MaxRequirementText = 300, MaxReason = 300;
    public const int MaxRequirementsPerJob = 30, MaxActiveJobsPerOrganization = 200;
    public const decimal MaxSalary = 10_000_000m;
    public static readonly IReadOnlySet<string> Currencies = new HashSet<string>(StringComparer.Ordinal)
        { "BRL", "USD", "EUR", "GBP", "CAD", "AUD", "MXN", "ARS", "CLP", "COP", "CHF", "JPY" };

    public static string Required(string? value, string field, int max, bool multiline = false)
    {
        try { return TextRules.Required(value, field, max, multiline); }
        catch (CandidateValidationException e) { throw new JobValidationException(e.Field, e.Message); }
    }

    public static string? Optional(string? value, string field, int max, bool multiline = false)
    {
        try { return TextRules.Optional(value, field, max, multiline); }
        catch (CandidateValidationException e) { throw new JobValidationException(e.Field, e.Message); }
    }

    public static T DefinedEnum<T>(T value, string field) where T : struct, Enum =>
        Enum.IsDefined(value) ? value : throw new JobValidationException(field, $"{field} is invalid.");

    public static (decimal? Min, decimal? Max, string? Currency) Salary(decimal? min, decimal? max, string? currency, bool showSalary)
    {
        if (min is < 0 || max is < 0) throw new JobValidationException("salary", "Salary cannot be negative.");
        if (min > MaxSalary || max > MaxSalary) throw new JobValidationException("salary", "Salary is out of range.");
        if (min is not null && max is not null && min > max) throw new JobValidationException("salary", "Minimum salary cannot exceed the maximum.");
        var code = string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();
        var hasAmount = min is not null || max is not null;
        if (code is not null && !Currencies.Contains(code)) throw new JobValidationException("currency", "Currency is not supported.");
        if (hasAmount && code is null) throw new JobValidationException("currency", "Currency is required with a salary.");
        if (!hasAmount) code = null;
        if (showSalary && !hasAmount) throw new JobValidationException("showSalary", "ShowSalary requires a salary range.");
        return (min, max, code);
    }
}

/// <summary>
/// Heuristic list of sensitive-attribute terms (age, gender, race/color, marital status, religion, photo, disability,
/// pregnancy, sexual orientation, nationality/origin; Portuguese and English) rejected in job descriptions and requirements.
/// It is a best-effort guard against discriminatory criteria, NOT a guarantee: human review remains necessary and no
/// automated decision is made from it.
/// </summary>
public static class SensitiveAttributeRules
{
    private static readonly string[] Terms =
    [
        // age
        @"idade", @"anos\s+de\s+idade", @"jovem", @"\bage\b", @"aged", @"young", @"older\s+than", @"date\s+of\s+birth", @"data\s+de\s+nascimento",
        // sex / gender
        @"sexo", @"genero", @"\bgender\b", @"\bmale\b", @"\bfemale\b", @"masculino", @"feminino", @"homem", @"mulher",
        // race / color / ethnicity
        @"\braca\b", @"\bcor\s+da\s+pele\b", @"\bracial", @"\brace\b(?!\s+(?:conditions?|cars?|tracks?|engineers?|bikes?|day|weekend)\b)", @"ethnic", @"etnia", @"\bcolou?r\s+of\s+skin\b",
        // marital status
        @"estado\s+civil", @"marital", @"casad[oa]", @"solteir[oa]", @"\bmarried\b", @"divorciad[oa]",
        // religion
        @"religiao", @"religio", @"\bcatolic", @"evangelic", @"\bmuculman", @"\bchurch\b",
        // photo / appearance
        @"\bfoto\b", @"\bphoto\b", @"\bpicture\s+of\b", @"boa\s+aparencia", @"aparencia", @"appearance",
        // disability / health
        @"deficiencia", @"disabilit", @"\bdisabled\b", @"\bpcd\b",
        // pregnancy
        @"gravidez", @"gestante", @"gravida", @"pregnan",
        // sexual orientation
        @"orientacao\s+sexual", @"sexual\s+orientation",
        // nationality / origin
        @"nacionalidade", @"nationality", @"national\s+origin", @"origem\s+etnica", @"naturalidade"
    ];

    private static readonly Regex Pattern = new("(?:" + string.Join("|", Terms.Select(t => t.StartsWith(@"\b", StringComparison.Ordinal) ? t : @"\b" + t)) + ")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    /// <summary>Throws without echoing the offending text.</summary>
    public static void EnsureNone(string? text, string field)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        bool matched;
        try { matched = Pattern.IsMatch(Fold(text)); }
        catch (RegexMatchTimeoutException) { matched = true; }   // fail closed; the pattern is linear, this is only a safety net
        if (matched) throw new JobValidationException(field, $"{field} contains criteria that are not allowed.");
    }

    /// <summary>Lower-cases and strips diacritics so "gênero"/"genero" match the same pattern.</summary>
    private static string Fold(string text)
    {
        // FormKD also folds compatibility characters (full-width letters, ligatures); invisible format characters
        // (zero-width space/joiner, soft hyphen, BOM, bidi marks) are dropped so they cannot split a term.
        var normalized = text.Normalize(NormalizationForm.FormKD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) continue;
            builder.Append(c);
        }
        return builder.ToString().ToLowerInvariant();
    }
}
