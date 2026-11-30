using TalentFlow.Domain.Jobs;

namespace TalentFlow.UnitTests.Jobs;

public class JobRequirementTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static Job NewJob() => new(Guid.NewGuid(), Guid.NewGuid(), Now);

    [Fact]
    public void Requirement_copies_job_and_organization_ids()
    {
        var job = NewJob();
        var req = new JobRequirement(job, RequirementKind.Skill, "  C# and .NET  ", true, 3);
        Assert.Equal(job.Id, req.JobId);
        Assert.Equal(job.OrganizationId, req.OrganizationId);
        Assert.Equal("C# and .NET", req.Text);
        Assert.True(req.IsRequired);
        Assert.Equal(3, req.MinYears);
        Assert.NotEqual(Guid.Empty, req.Id);
    }

    [Fact]
    public void Update_changes_all_fields()
    {
        var req = new JobRequirement(NewJob(), RequirementKind.Skill, "C#", true, null);
        req.Update(RequirementKind.Language, "English", false, 0);
        Assert.Equal(RequirementKind.Language, req.Kind);
        Assert.Equal("English", req.Text);
        Assert.False(req.IsRequired);
        Assert.Equal(0, req.MinYears);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(60, true)]
    [InlineData(-1, false)]
    [InlineData(61, false)]
    public void MinYears_range_is_0_to_60(int years, bool ok)
    {
        var job = NewJob();
        if (ok) Assert.Equal(years, new JobRequirement(job, RequirementKind.Experience, "Backend", true, years).MinYears);
        else Assert.Equal("minYears", Assert.Throws<JobValidationException>(() => new JobRequirement(job, RequirementKind.Experience, "Backend", true, years)).Field);
    }

    [Fact]
    public void Kind_must_be_defined() =>
        Assert.Equal("kind", Assert.Throws<JobValidationException>(() => new JobRequirement(NewJob(), (RequirementKind)0, "C#", true, null)).Field);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Text_is_required(string text) =>
        Assert.Throws<JobValidationException>(() => new JobRequirement(NewJob(), RequirementKind.Skill, text, true, null));

    [Fact]
    public void Text_limit_is_300_and_controls_are_rejected()
    {
        _ = new JobRequirement(NewJob(), RequirementKind.Skill, new string('a', 300), true, null);
        Assert.Throws<JobValidationException>(() => new JobRequirement(NewJob(), RequirementKind.Skill, new string('a', 301), true, null));
        Assert.Throws<JobValidationException>(() => new JobRequirement(NewJob(), RequirementKind.Skill, "a\u0000b", true, null));
        Assert.Throws<JobValidationException>(() => new JobRequirement(NewJob(), RequirementKind.Skill, "a‮b", true, null));
    }

    [Fact]
    public void Sensitive_requirement_is_rejected_and_state_is_not_changed()
    {
        var req = new JobRequirement(NewJob(), RequirementKind.Skill, "C#", true, 1);
        Assert.Throws<JobValidationException>(() => req.Update(RequirementKind.Other, "Estado civil solteiro", true, 1));
        Assert.Equal("C#", req.Text);
    }

    // ---------- SensitiveAttributeRules ----------

    [Theory]
    [InlineData("Candidatos com idade até 30")]
    [InlineData("IDADE entre 20 e 30")]
    [InlineData("30 anos de idade")]
    [InlineData("Gênero feminino")]
    [InlineData("genero masculino")]
    [InlineData("GÊNERO")]
    [InlineData("Sexo masculino")]
    [InlineData("SEXO")]
    [InlineData("Raça branca")]
    [InlineData("raca branca")]
    [InlineData("Estado civil: solteiro")]
    [InlineData("ESTADO CIVIL")]
    [InlineData("Preferência por casado")]
    [InlineData("apenas solteira")]
    [InlineData("Religião católica")]
    [InlineData("religiao")]
    [InlineData("Enviar foto no currículo")]
    [InlineData("FOTO")]
    [InlineData("Sem deficiência")]
    [InlineData("deficiencia fisica")]
    [InlineData("Não pode estar em gravidez")]
    [InlineData("Must not be pregnant")]
    [InlineData("Orientação sexual heterossexual")]
    [InlineData("orientacao sexual")]
    [InlineData("Nacionalidade brasileira")]
    [InlineData("Nationality: Brazilian")]
    [InlineData("Candidates aged 25 to 30")]
    [InlineData("age 25-30")]
    [InlineData("Gender: female")]
    [InlineData("Marital status: single")]
    [InlineData("Religion required")]
    [InlineData("Applicants with disabilities")]
    public void Sensitive_terms_are_rejected(string text)
    {
        var ex = Assert.Throws<JobValidationException>(() => SensitiveAttributeRules.EnsureNone(text, "text"));
        Assert.Equal("text", ex.Field);
    }

    [Theory]
    [InlineData("Formado em universidade")]
    [InlineData("Vive na cidade de São Paulo")]
    [InlineData("managed a team of five")]
    [InlineData("Senior C# developer with 5 years of experience")]
    [InlineData("engagement metrics")]
    [InlineData("Experiência com sistemas distribuídos e APIs REST")]
    [InlineData("Inglês avançado")]
    [InlineData("Trabalho remoto com horário flexível")]
    public void Obvious_false_positives_are_accepted(string text) =>
        SensitiveAttributeRules.EnsureNone(text, "text");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_text_is_accepted(string? text) => SensitiveAttributeRules.EnsureNone(text, "text");

    [Theory]
    [InlineData("Precisa informar o seu genero", "genero")]
    [InlineData("Estado civil solteiro", "solteiro")]
    [InlineData("Must provide a photo", "photo")]
    public void Exception_message_does_not_echo_the_submitted_text(string text, string term)
    {
        var ex = Assert.Throws<JobValidationException>(() => SensitiveAttributeRules.EnsureNone(text, "description"));
        Assert.DoesNotContain(term, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(text, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("description", ex.Field);
    }

    [Fact]
    public void Matching_is_fast_on_large_hostile_input()
    {
        var text = new string('a', 10_000) + " " + new string('b', 10_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        SensitiveAttributeRules.EnsureNone(text, "description");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }
}

public class JobFavoriteTests
{
    [Fact]
    public void Favorite_keeps_candidate_and_job_and_limit_is_200()
    {
        var user = Guid.NewGuid();
        var job = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var favorite = new JobFavorite(user, job, now);
        Assert.Equal(user, favorite.CandidateUserId);
        Assert.Equal(job, favorite.JobId);
        Assert.Equal(now, favorite.CreatedAt);
        Assert.NotEqual(Guid.Empty, favorite.Id);
        Assert.Equal(200, JobFavorite.MaxPerCandidate);
        Assert.Equal(200, JobRules.MaxActiveJobsPerOrganization);
    }
}
