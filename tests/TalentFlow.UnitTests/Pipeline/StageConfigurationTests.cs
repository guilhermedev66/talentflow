using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using static TalentFlow.UnitTests.Pipeline.PipelineTestData;

namespace TalentFlow.UnitTests.Pipeline;

public class StageConfigurationTests
{
    private static List<StageSpec> Seven() =>
    [
        new("Application", 1, StageKind.Application), new("Screening", 2, StageKind.ResumeScreening), new("Assessment", 3, StageKind.Assessment),
        new("HR", 4, StageKind.Interview), new("Tech", 5, StageKind.Interview), new("Offer", 6, StageKind.Offer), new("Hired", 7, StageKind.Hired)
    ];

    [Fact]
    public void Template_has_seven_stages_with_the_expected_kinds_and_contiguous_order()
    {
        var job = NewJob();
        var stages = StageTemplate.Create(job);
        Assert.Equal(7, stages.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], stages.Select(s => s.Order));
        Assert.Equal([StageKind.Application, StageKind.ResumeScreening, StageKind.Assessment, StageKind.Interview, StageKind.Interview, StageKind.Offer, StageKind.Hired],
            stages.Select(s => s.Kind));
        Assert.All(stages, s => { Assert.Equal(job.Id, s.JobId); Assert.Equal(job.OrganizationId, s.OrganizationId); });
        Assert.Equal(7, stages.Select(s => s.Id).Distinct().Count());
        StageConfiguration.Validate(stages.Select(s => new StageSpec(s.Name, s.Order, s.Kind)).ToList());
    }

    [Fact]
    public void Fixed_kinds_are_application_offer_and_hired()
    {
        var stages = StageTemplate.Create(NewJob());
        Assert.Equal([true, false, false, false, false, true, true], stages.Select(s => s.IsFixed));
    }

    [Fact] public void A_valid_seven_stage_pipeline_passes() => StageConfiguration.Validate(Seven());

    [Fact]
    public void The_minimum_three_stage_pipeline_passes_and_two_fails()
    {
        StageConfiguration.Validate([new("A", 1, StageKind.Application), new("O", 2, StageKind.Offer), new("H", 3, StageKind.Hired)]);
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate([new("A", 1, StageKind.Application), new("H", 2, StageKind.Hired)]));
    }

    [Fact]
    public void More_than_twelve_stages_fail_and_twelve_pass()
    {
        var list = Seven();
        for (var i = 0; i < 5; i++) list.Insert(2 + i, new StageSpec($"Custom {i}", 0, StageKind.Custom));
        var renumbered = list.Select((s, i) => s with { Order = i + 1 }).ToList();
        Assert.Equal(12, renumbered.Count);
        StageConfiguration.Validate(renumbered);
        renumbered.Insert(5, new StageSpec("One too many", 0, StageKind.Custom));
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(renumbered.Select((s, i) => s with { Order = i + 1 }).ToList()));
    }

    [Fact]
    public void Order_must_be_contiguous_from_one()
    {
        var gap = Seven(); gap[3] = gap[3] with { Order = 9 };
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(gap));
        var start = Seven().Select(s => s with { Order = s.Order + 1 }).ToList();
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(start));
        var dup = Seven(); dup[2] = dup[2] with { Order = 2 };
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(dup));
    }

    [Fact]
    public void First_must_be_application_and_last_must_be_hired()
    {
        var firstWrong = Seven(); firstWrong[0] = firstWrong[0] with { Kind = StageKind.Custom };
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(firstWrong));
        var lastWrong = Seven(); lastWrong[6] = lastWrong[6] with { Kind = StageKind.Custom };
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(lastWrong));
    }

    [Theory]
    [InlineData(StageKind.Application)]
    [InlineData(StageKind.Offer)]
    [InlineData(StageKind.Hired)]
    public void Application_offer_and_hired_must_be_unique(StageKind kind)
    {
        var list = Seven();
        list[2] = list[2] with { Kind = kind, Name = "Extra " + kind };
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(list));
    }

    [Fact]
    public void Offer_is_required_and_must_come_before_hired()
    {
        var noOffer = Seven(); noOffer[5] = noOffer[5] with { Kind = StageKind.Custom };
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(noOffer));
        // Offer after Hired is impossible while Hired must be last, so it also fails the "last is Hired" rule.
        var swapped = Seven(); swapped[5] = swapped[5] with { Kind = StageKind.Hired }; swapped[6] = swapped[6] with { Kind = StageKind.Offer };
        Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(swapped));
    }

    [Fact]
    public void Names_must_be_unique_ignoring_case_and_surrounding_spaces()
    {
        var list = Seven(); list[4] = list[4] with { Name = "  hr  " };
        var ex = Assert.Throws<JobValidationException>(() => StageConfiguration.Validate(list));
        Assert.Equal("name", ex.Field);
    }

    [Fact]
    public void Stage_name_must_be_present_and_at_most_60_characters()
    {
        var job = NewJob();
        Assert.Throws<JobValidationException>(() => new JobStage(job, "", 1, StageKind.Custom, true));
        Assert.Throws<JobValidationException>(() => new JobStage(job, "   ", 1, StageKind.Custom, true));
        Assert.Throws<JobValidationException>(() => new JobStage(job, new string('x', JobStage.MaxName + 1), 1, StageKind.Custom, true));
        Assert.Throws<JobValidationException>(() => new JobStage(job, "bad\u0000name", 1, StageKind.Custom, true));
        Assert.Equal(new string('x', JobStage.MaxName), new JobStage(job, new string('x', JobStage.MaxName), 1, StageKind.Custom, true).Name);
    }

    [Fact]
    public void Stage_kind_must_be_defined_and_rename_validates_the_name()
    {
        var job = NewJob();
        Assert.Throws<JobValidationException>(() => new JobStage(job, "x", 1, (StageKind)99, true));
        var stage = new JobStage(job, "Old", 3, StageKind.Custom, false);
        stage.Rename("  New  ");
        Assert.Equal("New", stage.Name);
        Assert.Equal(StageKind.Custom, stage.Kind);   // kind never changes
        Assert.Throws<JobValidationException>(() => stage.Rename(""));
        stage.SetOrder(5); stage.SetVisibleToCandidate(true);
        Assert.Equal(5, stage.Order); Assert.True(stage.VisibleToCandidate);
    }
}
