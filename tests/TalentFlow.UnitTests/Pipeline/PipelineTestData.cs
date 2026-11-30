using TalentFlow.Domain.Applications;
using TalentFlow.Domain.Jobs;
using TalentFlow.Domain.Pipeline;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;

namespace TalentFlow.UnitTests.Pipeline;

internal static class PipelineTestData
{
    public static readonly Guid Actor = Guid.NewGuid();

    // The default 7-stage template: 1 Application, 2 Resume Screening, 3 Assessment, 4 HR, 5 Tech, 6 Offer, 7 Hired.
    public static readonly StageRef[] Stages =
    [
        new(Guid.NewGuid(), 1, StageKind.Application), new(Guid.NewGuid(), 2, StageKind.ResumeScreening), new(Guid.NewGuid(), 3, StageKind.Assessment),
        new(Guid.NewGuid(), 4, StageKind.Interview), new(Guid.NewGuid(), 5, StageKind.Interview), new(Guid.NewGuid(), 6, StageKind.Offer),
        new(Guid.NewGuid(), 7, StageKind.Hired)
    ];

    public static StageRef Stage(int order) => Stages[order - 1];

    /// <summary>An Active application currently at the stage with the given order (1..7).</summary>
    public static JobApplication At(int order, bool shareDetails = true, bool shareContact = true) =>
        MakeApplication(shareDetails, shareContact, currentStageId: Stage(order).Id);

    public static JobApplication Rejected(int order = 2)
    {
        var app = At(order);
        app.Reject(ReasonCode.RequirementsNotMet, null, Actor, Now);
        return app;
    }

    public static JobApplication HiredApp()
    {
        var app = At(6);
        app.Hire(Stage(6), Stage(7), Actor, Now);
        return app;
    }

    public static JobApplication Withdrawn()
    {
        var app = At(2);
        app.Withdraw(null, Now);
        return app;
    }

    public static Job NewJob() => new(Guid.NewGuid(), Guid.NewGuid(), Now);
}
