using TalentFlow.Domain.Jobs;

namespace TalentFlow.UnitTests.Jobs;

public class JobRulesTests
{
    [Fact]
    public void Constants_match_the_spec()
    {
        Assert.Equal(120, JobRules.MaxTitle);
        Assert.Equal(10_000, JobRules.MaxDescription);
        Assert.Equal(120, JobRules.MaxLocation);
        Assert.Equal(300, JobRules.MaxRequirementText);
        Assert.Equal(30, JobRules.MaxRequirementsPerJob);
        Assert.Equal(200, JobRules.MaxActiveJobsPerOrganization);
        Assert.Equal(200, TalentFlow.Domain.Jobs.JobFavorite.MaxPerCandidate);
    }

    [Theory]
    [InlineData(JobRules.MaxTitle, true)]
    [InlineData(JobRules.MaxTitle + 1, false)]
    public void Required_enforces_max_length(int length, bool ok)
    {
        var text = new string('a', length);
        if (ok) Assert.Equal(text, JobRules.Required(text, "title", JobRules.MaxTitle));
        else Assert.Equal("title", Assert.Throws<JobValidationException>(() => JobRules.Required(text, "title", JobRules.MaxTitle)).Field);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Required_rejects_blank(string? value) =>
        Assert.Throws<JobValidationException>(() => JobRules.Required(value, "title", 120));

    [Fact]
    public void Optional_returns_null_for_blank_and_trims()
    {
        Assert.Null(JobRules.Optional("  ", "reason", 10));
        Assert.Equal("ok", JobRules.Optional("  ok ", "reason", 10));
    }

    [Theory]
    [InlineData("a\u0000b")]
    [InlineData("a\u0007b")]
    [InlineData("a\u001Bb")]
    [InlineData("evil‮txt")]
    [InlineData("a‏b")]
    [InlineData("a⁦b")]
    public void Control_and_bidi_characters_are_rejected(string value) =>
        Assert.Throws<JobValidationException>(() => JobRules.Required(value, "title", 120));

    [Fact]
    public void Multiline_allows_newlines_and_tabs_only_when_requested()
    {
        Assert.Equal("a\nb\tc", JobRules.Required("a\nb\tc", "description", 100, multiline: true));
        Assert.Throws<JobValidationException>(() => JobRules.Required("a\nb", "title", 100));
    }

    [Fact]
    public void Html_like_text_is_kept_as_plain_text() =>
        Assert.Equal("<b>C++</b> & <templates>", JobRules.Required("<b>C++</b> & <templates>", "title", 120));

    [Fact]
    public void Requirement_and_location_limits()
    {
        Assert.Throws<JobValidationException>(() => JobRules.Required(new string('a', JobRules.MaxRequirementText + 1), "text", JobRules.MaxRequirementText));
        Assert.Throws<JobValidationException>(() => JobRules.Required(new string('a', JobRules.MaxLocation + 1), "location", JobRules.MaxLocation));
    }

    [Fact]
    public void DefinedEnum_rejects_undefined_values()
    {
        Assert.Equal(WorkMode.Remote, JobRules.DefinedEnum(WorkMode.Remote, "workMode"));
        Assert.Throws<JobValidationException>(() => JobRules.DefinedEnum((WorkMode)99, "workMode"));
        Assert.Throws<JobValidationException>(() => JobRules.DefinedEnum((EmploymentType)0, "employmentType"));
        Assert.Throws<JobValidationException>(() => JobRules.DefinedEnum((SeniorityLevel)42, "seniority"));
    }

    // ---------- Salary ----------

    [Fact]
    public void Salary_valid_range_and_currency_normalization()
    {
        var (min, max, currency) = JobRules.Salary(1000m, 2000m, "brl", true);
        Assert.Equal(1000m, min);
        Assert.Equal(2000m, max);
        Assert.Equal("BRL", currency);
    }

    [Fact]
    public void Salary_allows_zero_and_single_bound_and_the_ceiling()
    {
        Assert.Equal(0m, JobRules.Salary(0m, null, "USD", false).Min);
        Assert.Equal(JobRules.MaxSalary, JobRules.Salary(null, JobRules.MaxSalary, "EUR", false).Max);
    }

    [Fact]
    public void Salary_rejects_negative_inverted_and_out_of_range()
    {
        Assert.Equal("salary", Assert.Throws<JobValidationException>(() => JobRules.Salary(-1m, 10m, "BRL", false)).Field);
        Assert.Throws<JobValidationException>(() => JobRules.Salary(10m, -1m, "BRL", false));
        Assert.Throws<JobValidationException>(() => JobRules.Salary(2000m, 1000m, "BRL", false));
        Assert.Throws<JobValidationException>(() => JobRules.Salary(1m, JobRules.MaxSalary + 1, "BRL", false));
        Assert.Throws<JobValidationException>(() => JobRules.Salary(JobRules.MaxSalary + 1, null, "BRL", false));
    }

    [Theory]
    [InlineData("XXX")]
    [InlineData("BR")]
    [InlineData("REAL")]
    [InlineData("12$")]
    public void Salary_rejects_currency_outside_the_allowlist(string currency) =>
        Assert.Equal("currency", Assert.Throws<JobValidationException>(() => JobRules.Salary(1m, 2m, currency, false)).Field);

    [Fact]
    public void Salary_requires_currency_when_an_amount_is_present()
    {
        Assert.Equal("currency", Assert.Throws<JobValidationException>(() => JobRules.Salary(1m, 2m, null, false)).Field);
        Assert.Throws<JobValidationException>(() => JobRules.Salary(null, 2m, " ", false));
    }

    [Fact]
    public void ShowSalary_requires_a_range()
    {
        Assert.Equal("showSalary", Assert.Throws<JobValidationException>(() => JobRules.Salary(null, null, "BRL", true)).Field);
        Assert.Throws<JobValidationException>(() => JobRules.Salary(null, null, null, true));
    }

    [Fact]
    public void Currency_is_dropped_when_there_are_no_amounts()
    {
        var (min, max, currency) = JobRules.Salary(null, null, "BRL", false);
        Assert.Null(min);
        Assert.Null(max);
        Assert.Null(currency);
    }

    [Fact]
    public void Unsupported_currency_without_amounts_is_still_rejected() =>
        Assert.Throws<JobValidationException>(() => JobRules.Salary(null, null, "XXX", false));
}
