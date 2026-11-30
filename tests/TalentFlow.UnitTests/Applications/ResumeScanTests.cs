using TalentFlow.Domain.Candidates;
using static TalentFlow.UnitTests.Applications.ApplicationTestData;

namespace TalentFlow.UnitTests.Applications;

public class ResumeScanTests
{
    private static readonly string OtherHash = new('F', 64);

    [Fact]
    public void New_resumes_start_pending_with_no_scan_data()
    {
        var resume = Resume();
        Assert.Equal(ScanStatus.Pending, resume.ScanStatus);
        Assert.Null(resume.ScannedSha256);
        Assert.Null(resume.ScannedAt);
        Assert.Equal(0, resume.ScanAttempts);
    }

    [Fact]
    public void MarkSkipped_records_the_stored_hash()
    {
        var resume = Resume();
        resume.MarkSkipped(Now);
        Assert.Equal(ScanStatus.Skipped, resume.ScanStatus);
        Assert.Equal(resume.Sha256, resume.ScannedSha256);
        Assert.Equal(Now, resume.ScannedAt);
    }

    [Fact]
    public void A_clean_result_keeps_the_resume_current_and_records_the_scanned_hash()
    {
        var resume = Resume(isCurrent: true);
        resume.ApplyScanResult(infected: false, OtherHash, Now);
        Assert.Equal(ScanStatus.Clean, resume.ScanStatus);
        Assert.Equal(OtherHash, resume.ScannedSha256);
        Assert.True(resume.IsCurrent);
    }

    [Fact]
    public void An_infected_result_quarantines_the_resume_and_clears_current()
    {
        var resume = Resume(isCurrent: true);
        resume.ApplyScanResult(infected: true, OtherHash, Now);
        Assert.Equal(ScanStatus.Infected, resume.ScanStatus);
        Assert.False(resume.IsCurrent);
    }

    [Fact]
    public void Three_failed_attempts_end_in_error()
    {
        var resume = Resume();
        resume.RecordScanFailure(Now);
        Assert.Equal(ScanStatus.Pending, resume.ScanStatus);
        resume.RecordScanFailure(Now);
        Assert.Equal(ScanStatus.Pending, resume.ScanStatus);
        Assert.Equal(1 + 1, resume.ScanAttempts);
        resume.RecordScanFailure(Now);
        Assert.Equal(ScanStatus.Error, resume.ScanStatus);
        Assert.Equal(ResumeFile.MaxScanAttempts, resume.ScanAttempts);
    }

    [Theory]
    [InlineData(ScanStatus.Clean, false, true)]
    [InlineData(ScanStatus.Clean, true, true)]
    [InlineData(ScanStatus.Skipped, false, false)]
    [InlineData(ScanStatus.Skipped, true, true)]
    [InlineData(ScanStatus.Pending, false, false)]
    [InlineData(ScanStatus.Pending, true, false)]
    [InlineData(ScanStatus.Infected, false, false)]
    [InlineData(ScanStatus.Infected, true, false)]
    [InlineData(ScanStatus.Error, false, false)]
    [InlineData(ScanStatus.Error, true, false)]
    public void Recruiter_download_matrix(ScanStatus status, bool allowSkipped, bool expected)
    {
        var resume = Resume();
        switch (status)
        {
            case ScanStatus.Clean: resume.ApplyScanResult(false, OtherHash, Now); break;
            case ScanStatus.Infected: resume.ApplyScanResult(true, OtherHash, Now); break;
            case ScanStatus.Skipped: resume.MarkSkipped(Now); break;
            case ScanStatus.Error:
                for (var i = 0; i < ResumeFile.MaxScanAttempts; i++) resume.RecordScanFailure(Now);
                break;
        }
        Assert.Equal(status, resume.ScanStatus);
        Assert.Equal(expected, resume.IsDownloadableByRecruiter(allowSkipped));
    }
}
