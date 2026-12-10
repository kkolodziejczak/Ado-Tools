using AdoRead.AzureDevOps;
using AdoRead.Output;
using AdoRead.Pipelines;
using AdoRead.Privacy;
using AdoRead.PullRequests;
using AdoRead.UnitTests.Privacy;

namespace AdoRead.UnitTests.Pipelines;

public sealed class PipelineReaderTests
{
    private static readonly Uri Organization = new("https://dev.azure.com/example/");
    private static readonly AdoProject Payments = new(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), "Payments", null);
    private static readonly DateTimeOffset Start = new(2026, 7, 9, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReadPullRequestAsync_ReportsTheLatestBuildPerDefinitionForTheMergeCommit()
    {
        var pipelines = new FakePipelineSource
        {
            PullRequestBuilds =
            [
                Build(300, definitionId: 10, sourceVersion: "merge-1", Start.AddHours(2)),
                Build(299, definitionId: 10, sourceVersion: "merge-1", Start.AddHours(1)),
                Build(298, definitionId: 11, sourceVersion: "old-merge", Start.AddHours(3)),
                Build(297, definitionId: 12, sourceVersion: "merge-1", Start)
            ]
        };

        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(pipelines, Privacy(PrivacyLevel.Full));

        Assert.Equal("success", envelope.Status);
        PullRequestPipelinesDocument pullRequest = Assert.Single(envelope.Results);
        Assert.Equal("mergeCommit", pullRequest.HeadMatch);
        Assert.Equal(new[] { 300, 297 }, pullRequest.Runs.Select(run => run.BuildId).ToArray());
    }

    [Fact]
    public async Task ReadPullRequestAsync_WithoutAMergeCommitMatchesByQueueOrder()
    {
        var pipelines = new FakePipelineSource
        {
            PullRequestBuilds =
            [
                Build(300, definitionId: 10, sourceVersion: "any-1", Start.AddHours(2)),
                Build(299, definitionId: 10, sourceVersion: "any-2", Start.AddHours(1))
            ]
        };

        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(
            pipelines,
            Privacy(PrivacyLevel.Full),
            mergeCommitId: null);

        PullRequestPipelinesDocument pullRequest = Assert.Single(envelope.Results);
        Assert.Equal("latestQueued", pullRequest.HeadMatch);
        Assert.Equal(new[] { 300 }, pullRequest.Runs.Select(run => run.BuildId).ToArray());
    }

    [Fact]
    public async Task ReadPullRequestAsync_WithholdingLogsNeverDownloadsThem()
    {
        var pipelines = FailingPipelines();

        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(pipelines, Privacy(PrivacyLevel.Standard));

        Assert.Equal("success", envelope.Status);
        Assert.DoesNotContain(pipelines.Calls, call => call.StartsWith("logs:", StringComparison.Ordinal));
        Assert.DoesNotContain(pipelines.Calls, call => call.StartsWith("logLines:", StringComparison.Ordinal));
        Assert.Null(Assert.Single(Assert.Single(envelope.Results).Runs).LogTails);
    }

    [Fact]
    public async Task ReadPullRequestAsync_AllowingLogsDownloadsTheLastLinesOfFailedTasks()
    {
        var pipelines = FailingPipelines();

        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(pipelines, Privacy(PrivacyLevel.Full), logLines: 2);

        PipelineLogTailDocument tail = Assert.Single(Assert.Single(Assert.Single(envelope.Results).Runs).LogTails!);
        Assert.Equal(new[] { "error CS0246", "Build failed" }, tail.Lines.ToArray());
        Assert.Equal(3, tail.FirstLine);
        Assert.Contains("logLines:300:501:3-4", pipelines.Calls);
    }

    [Fact]
    public async Task ReadPullRequestAsync_OneRunThatCannotReadItsTestsIsPartialWithAnError()
    {
        var pipelines = FailingPipelines();
        pipelines.UnreadableTestRuns.Add(7001);

        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(pipelines, Privacy(PrivacyLevel.Full));

        Assert.Equal("partial", envelope.Status);
        Assert.Single(envelope.Results);
        SearchError error = Assert.Single(envelope.Errors);
        Assert.Equal("build", error.Scope);
        Assert.Equal("forbidden", error.Code);
        Assert.Contains("Build 300 failed tests could not be read", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadPullRequestAsync_PullRequestWithoutBuildsSucceedsWithNoRuns()
    {
        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(
            new FakePipelineSource(),
            Privacy(PrivacyLevel.Full));

        Assert.Equal("success", envelope.Status);
        Assert.Empty(Assert.Single(envelope.Results).Runs);
    }

    [Fact]
    public async Task ReadPullRequestAsync_UnknownPullRequestIsNotFound()
    {
        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(
            new FakePipelineSource(),
            Privacy(PrivacyLevel.Full),
            pullRequestExists: false);

        Assert.Equal("notFound", envelope.Status);
        Assert.Empty(envelope.Results);
        Assert.Empty(envelope.Errors);
    }

    [Fact]
    public async Task ReadPullRequestAsync_RepositoryFilterThatDoesNotMatchIsNotFoundWithAReason()
    {
        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(
            new FakePipelineSource(),
            Privacy(PrivacyLevel.Full),
            repository: "Other");

        Assert.Equal("notFound", envelope.Status);
        Assert.Equal("pullRequestNotInRepository", Assert.Single(envelope.Errors).Code);
    }

    [Fact]
    public async Task ReadPullRequestAsync_UnknownProjectIsNotFoundWithAReason()
    {
        var reader = new PipelineReader(
            new FakeProjectCatalog([]),
            new FakePullRequestSource(TestPullRequests.Create(Payments, 42)),
            new FakePipelineSource(),
            Organization,
            TimeProvider.System,
            Privacy(PrivacyLevel.Full));

        SearchEnvelope<PullRequestPipelinesDocument> envelope = await reader.ReadPullRequestAsync(
            new PullRequestPipelinesQuery(42, Organization, "Missing", null, 50),
            CancellationToken.None);

        Assert.Equal("notFound", envelope.Status);
        Assert.Equal("projectNotFound", Assert.Single(envelope.Errors).Code);
    }

    [Fact]
    public async Task ReadPullRequestAsync_ScansAtMostTwoHundredBuilds()
    {
        var pipelines = new FakePipelineSource();

        await ReadPullRequestAsync(pipelines, Privacy(PrivacyLevel.Full));

        Assert.Contains("prBuilds:42:200", pipelines.Calls);
    }

    [Fact]
    public async Task ReadBuildAsync_MissingBuildIsNotFound()
    {
        var reader = Reader(new FakePipelineSource(), Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(404, Organization, "Payments", 50),
            CancellationToken.None);

        Assert.Equal("notFound", envelope.Status);
        Assert.Empty(envelope.Results);
    }

    [Fact]
    public async Task ReadBuildAsync_DiagnosesTheBuildAndLinksItsResultsPage()
    {
        var pipelines = FailingPipelines();
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 50),
            CancellationToken.None);

        Assert.Equal("success", envelope.Status);
        PipelineRunDocument run = Assert.Single(envelope.Results);
        Assert.Equal(new Uri("https://dev.azure.com/example/Payments/_build/results?buildId=300"), run.BrowserUrl);
    }

    [Fact]
    public async Task ReadTestsAsync_FailedOutcomeReturnsOnlyFailedResultsUpToTheTop()
    {
        var pipelines = FailingPipelines();
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineTestResultDocument> envelope = await reader.ReadTestsAsync(
            new PipelineTestsQuery(300, Organization, "Payments", "failed", 1),
            CancellationToken.None);

        Assert.Equal("success", envelope.Status);
        PipelineTestResultDocument test = Assert.Single(envelope.Results);
        Assert.Equal("Failed", test.Outcome);
        Assert.Contains((7001, true, 0, 1), pipelines.TestResultRequests);
    }

    [Fact]
    public async Task ReadTestsAsync_AllOutcomeIncludesPassedResults()
    {
        var pipelines = FailingPipelines();
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineTestResultDocument> envelope = await reader.ReadTestsAsync(
            new PipelineTestsQuery(300, Organization, "Payments", "all", 10),
            CancellationToken.None);

        Assert.Equal(new[] { "Failed", "Failed", "Passed" }, envelope.Results.Select(test => test.Outcome).ToArray());
        Assert.Contains((7001, false, 0, 10), pipelines.TestResultRequests);
    }

    [Fact]
    public async Task ReadTestsAsync_StandardPrivacyKeepsMessagesAndStackTraces()
    {
        var reader = Reader(FailingPipelines(), Privacy(PrivacyLevel.Standard));

        SearchEnvelope<PipelineTestResultDocument> envelope = await reader.ReadTestsAsync(
            new PipelineTestsQuery(300, Organization, "Payments", "failed", 10),
            CancellationToken.None);

        PipelineTestResultDocument test = envelope.Results[0];
        Assert.Equal("Expected 5 but was 3 password=***", test.ErrorMessage);
        Assert.NotNull(test.StackTrace);
        Assert.Empty(envelope.Privacy!.Withheld);
    }

    [Fact]
    public async Task ReadBuildAsync_ReportsTheTimingOfEveryStepAndTestRun()
    {
        var pipelines = TimedPipelines();
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Standard));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 50),
            CancellationToken.None);

        PipelineRunDocument run = Assert.Single(envelope.Results);
        Assert.Equal(new[] { "Build", "Restore", "dotnet Unit Test" }, run.Steps!.Select(step => step.Name).ToArray());
        PipelineStepTimingDocument test = run.Steps![2];
        Assert.Equal(StageId, test.ParentId);
        Assert.Equal("succeeded", test.Result);
        Assert.Equal(Start.AddMinutes(1), test.StartedAtUtc);
        Assert.Equal(Start.AddMinutes(14), test.FinishedAtUtc);
        Assert.Equal(TimeSpan.FromMinutes(13).TotalMilliseconds, test.DurationInMs);
        PipelineTestRunDocument testRun = Assert.Single(run.TestRuns);
        Assert.Equal(Start.AddMinutes(2), testRun.StartedAtUtc);
        Assert.Equal(Start.AddMinutes(12), testRun.FinishedAtUtc);
        Assert.Equal(TimeSpan.FromMinutes(10).TotalMilliseconds, testRun.DurationInMs);
    }

    [Fact]
    public async Task ReadPullRequestAsync_LeavesTheStepTimelineToRunShow()
    {
        var pipelines = TimedPipelines();

        SearchEnvelope<PullRequestPipelinesDocument> envelope = await ReadPullRequestAsync(pipelines, Privacy(PrivacyLevel.Full));

        PipelineRunDocument run = Assert.Single(Assert.Single(envelope.Results).Runs);
        Assert.Null(run.Steps);
        Assert.NotNull(Assert.Single(run.TestRuns).DurationInMs);
    }

    [Fact]
    public async Task ReadBuildAsync_StepReturnsTheLogTailOfAStepThatSucceeded()
    {
        var pipelines = TimedPipelines();
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 2, Step: "DOTNET unit test"),
            CancellationToken.None);

        Assert.Equal("success", envelope.Status);
        PipelineLogTailDocument tail = Assert.Single(Assert.Single(envelope.Results).LogTails!);
        Assert.Equal("dotnet Unit Test", tail.StepName);
        Assert.Equal(UnitTestTaskId, tail.StepId);
        Assert.False(Assert.Single(envelope.Results).LogTailsTruncated);
        Assert.Equal(new[] { "Passed Fabricated.Tests.dll [8 m 1 s]", "Total time: 12 Minutes" }, tail.Lines.ToArray());
    }

    [Fact]
    public async Task ReadBuildAsync_StepThatNoRecordHasIsPartialWithAReason()
    {
        var pipelines = TimedPipelines();
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 2, Step: "Missing"),
            CancellationToken.None);

        Assert.Equal("partial", envelope.Status);
        Assert.Empty(Assert.Single(envelope.Results).LogTails!);
        Assert.Equal("stepNotFound", Assert.Single(envelope.Errors).Code);
        Assert.DoesNotContain(pipelines.Calls, call => call.StartsWith("logs:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadBuildAsync_StepAfterAFailedTimelineReadReportsOnlyThatFailure()
    {
        var pipelines = TimedPipelines();
        pipelines.UnreadableTimelines.Add(300);
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 2, Step: "dotnet Unit Test"),
            CancellationToken.None);

        Assert.Equal("partial", envelope.Status);
        Assert.Equal("timeout", Assert.Single(envelope.Errors).Code);
    }

    [Fact]
    public async Task ReadBuildAsync_StepWhoseLogIsMissingFromTheLogListIsPartialWithAReason()
    {
        var pipelines = TimedPipelines();
        pipelines.Logs[300] = [new SourceBuildLog(601, 1)];
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 2, Step: "dotnet Unit Test"),
            CancellationToken.None);

        Assert.Equal("partial", envelope.Status);
        SearchError error = Assert.Single(envelope.Errors);
        Assert.Equal("stepLogUnavailable", error.Code);
        Assert.Contains("dotnet Unit Test", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadBuildAsync_StepWithMoreThanTenMatchesFlagsTheCutAndNamesEachStep()
    {
        var pipelines = TimedPipelines();
        SourceTimelineRecord[] shards = Enumerable.Range(1, 12)
            .Select(shard => new SourceTimelineRecord(
                Guid.Parse($"00000000-0000-0000-0000-{shard:D12}"), "Task", "Shard", "succeeded", shard, 0, 0, 700 + shard, null, []))
            .ToArray();
        pipelines.Timelines[300] = new SourceTimeline(shards);
        pipelines.Logs[300] = shards.Select(shard => new SourceBuildLog(shard.LogId!.Value, 1)).ToArray();
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 2, Step: "Shard"),
            CancellationToken.None);

        PipelineRunDocument run = Assert.Single(envelope.Results);
        Assert.True(run.LogTailsTruncated);
        Assert.Equal(shards.Take(10).Select(shard => shard.Id), run.LogTails!.Select(tail => tail.StepId));
    }

    [Fact]
    public async Task ReadBuildAsync_StepLogWithAPrivateKeyAcrossLinesIsMasked()
    {
        var pipelines = TimedPipelines();
        pipelines.Logs[300] = [new SourceBuildLog(602, 5)];
        pipelines.LogLines[602] =
            ["Signing", "-----BEGIN RSA PRIVATE KEY-----", "RmFicmljYXRlZEtleUJvZHk=", "-----END RSA PRIVATE KEY-----", "Signed"];
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 50, Step: "dotnet Unit Test"),
            CancellationToken.None);

        PipelineRunDocument run = Assert.Single(envelope.Results);
        Assert.Equal(new[] { "Signing", "***", "***", "***", "Signed" }, Assert.Single(run.LogTails!).Lines);
        Assert.Equal(1, run.MaskedSecretCount);
    }

    [Fact]
    public async Task ReadBuildAsync_TestRunThatFinishedBeforeItStartedHasNoDuration()
    {
        var pipelines = TimedPipelines();
        pipelines.TestRuns[300] = [new SourceTestRun(7001, "Unit", 2, 2, 0, 0, 0, Start.AddMinutes(5), Start)];
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineRunDocument> envelope = await reader.ReadBuildAsync(
            new PipelineRunQuery(300, Organization, "Payments", 50),
            CancellationToken.None);

        Assert.Null(Assert.Single(Assert.Single(envelope.Results).TestRuns).DurationInMs);
    }

    [Fact]
    public async Task ReadTestsAsync_TestRunFilterReadsOnlyThatRunFromTheSkip()
    {
        var pipelines = FailingPipelines();
        pipelines.TestRuns[300] = [new SourceTestRun(7000, "Other", 1, 1, 0, 0, 0), .. pipelines.TestRuns[300]];
        var reader = Reader(pipelines, Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineTestResultDocument> envelope = await reader.ReadTestsAsync(
            new PipelineTestsQuery(300, Organization, "Payments", "all", 10, TestRunId: 7001, Skip: 2),
            CancellationToken.None);

        Assert.Equal("success", envelope.Status);
        Assert.Equal("Passing", Assert.Single(envelope.Results).TestCaseTitle);
        Assert.Equal([(7001, false, 2, 10)], pipelines.TestResultRequests);
    }

    [Fact]
    public async Task ReadTestsAsync_TestRunThatTheBuildDoesNotHaveIsNotFoundWithAReason()
    {
        var reader = Reader(FailingPipelines(), Privacy(PrivacyLevel.Full));

        SearchEnvelope<PipelineTestResultDocument> envelope = await reader.ReadTestsAsync(
            new PipelineTestsQuery(300, Organization, "Payments", "all", 10, TestRunId: 9999),
            CancellationToken.None);

        Assert.Equal("notFound", envelope.Status);
        Assert.Equal("testRunNotFound", Assert.Single(envelope.Errors).Code);
    }

    private static readonly Guid StageId = Guid.Parse("00000000-0000-0000-0000-000000000601");
    private static readonly Guid UnitTestTaskId = Guid.Parse("00000000-0000-0000-0000-000000000602");

    /// <summary>A build that succeeded: a 14-minute stage whose unit-test task takes 13 of them.</summary>
    private static FakePipelineSource TimedPipelines() => new()
    {
        PullRequestBuilds = [Build(300, definitionId: 10, sourceVersion: "merge-1", Start)],
        Builds = { [300] = Build(300, definitionId: 10, sourceVersion: "merge-1", Start) },
        Timelines =
        {
            [300] = new SourceTimeline(
            [
                new SourceTimelineRecord(UnitTestTaskId, "Task", "dotnet Unit Test", "succeeded", 2, 0, 0, 602, "agent-01", [], StageId, Start.AddMinutes(1), Start.AddMinutes(14)),
                new SourceTimelineRecord(StageId, "Stage", "Build", "succeeded", 1, 0, 0, null, null, [], null, Start, Start.AddMinutes(14)),
                new SourceTimelineRecord(Guid.NewGuid(), "Task", "Restore", "succeeded", 1, 0, 0, 601, "agent-01", [], StageId, Start, Start.AddMinutes(1))
            ])
        },
        Logs = { [300] = [new SourceBuildLog(601, 1), new SourceBuildLog(602, 3)] },
        LogLines = { [602] = ["Starting", "Passed Fabricated.Tests.dll [8 m 1 s]", "Total time: 12 Minutes"] },
        TestRuns = { [300] = [new SourceTestRun(7001, "Unit", 2, 2, 0, 0, 0, Start.AddMinutes(2), Start.AddMinutes(12))] }
    };

    private static FakePipelineSource FailingPipelines()
    {
        var pipelines = new FakePipelineSource
        {
            PullRequestBuilds = [Build(300, definitionId: 10, sourceVersion: "merge-1", Start.AddHours(1))],
            Builds = { [300] = Build(300, definitionId: 10, sourceVersion: "merge-1", Start.AddHours(1)) },
            Timelines =
            {
                [300] = new SourceTimeline(
                [
                    new SourceTimelineRecord(
                        Guid.Parse("00000000-0000-0000-0000-000000000501"),
                        "Task",
                        "Compile",
                        "failed",
                        1,
                        1,
                        0,
                        501,
                        "agent-01",
                        [new SourceIssue("error", "DotNetCoreCLI", "CS0246", new Dictionary<string, string>())])
                ])
            },
            Logs = { [300] = [new SourceBuildLog(501, 4)] },
            LogLines = { [501] = ["Compiling", "warning CS1591", "error CS0246", "Build failed"] },
            TestRuns = { [300] = [new SourceTestRun(7001, "Unit", 3, 1, 0, 0, 2)] },
            TestResults =
            {
                [7001] =
                [
                    new SourceTestResult(
                        7001,
                        "Retries once",
                        "Fabricated.RetryTests.RetriesOnce",
                        "Fabricated.Tests.dll",
                        12,
                        "Failed",
                        "New Issue",
                        null,
                        "Expected 5 but was 3 password=hunter2",
                        "at Fabricated.RetryTests.RetriesOnce()"),
                    new SourceTestResult(7001, "Second", "Fabricated.Second", "Fabricated.Tests.dll", 3, "Failed", null, null, "x", null),
                    new SourceTestResult(7001, "Passing", "Fabricated.Passing", "Fabricated.Tests.dll", 1, "Passed", null, null, null, null)
                ]
            }
        };
        return pipelines;
    }

    private static async Task<SearchEnvelope<PullRequestPipelinesDocument>> ReadPullRequestAsync(
        FakePipelineSource pipelines,
        EffectivePrivacy privacy,
        string? mergeCommitId = "merge-1",
        bool pullRequestExists = true,
        string? repository = null,
        int logLines = 50)
    {
        PullRequestDocument? pullRequest = pullRequestExists
            ? TestPullRequests.Create(Payments, 42) with { MergeCommitId = mergeCommitId }
            : null;
        var reader = new PipelineReader(
            new FakeProjectCatalog([Payments]),
            new FakePullRequestSource(pullRequest),
            pipelines,
            Organization,
            TimeProvider.System,
            privacy);
        return await reader.ReadPullRequestAsync(
            new PullRequestPipelinesQuery(42, Organization, "Payments", repository, logLines),
            CancellationToken.None);
    }

    private static PipelineReader Reader(FakePipelineSource pipelines, EffectivePrivacy privacy) => new(
        new FakeProjectCatalog([Payments]),
        new FakePullRequestSource(TestPullRequests.Create(Payments, 42)),
        pipelines,
        Organization,
        TimeProvider.System,
        privacy);

    private static EffectivePrivacy Privacy(PrivacyLevel level) => TestPrivacy.For(new PrivacyPolicy(level));

    private static SourceBuild Build(int id, int definitionId, string sourceVersion, DateTimeOffset queued) => new(
        id,
        $"20260709.{id}",
        definitionId,
        $"Definition {definitionId}",
        "completed",
        "failed",
        "refs/pull/42/merge",
        sourceVersion,
        queued,
        queued.AddSeconds(20),
        queued.AddMinutes(5),
        "engineer@example.invalid",
        "engineer@example.invalid");

    private sealed class FakeProjectCatalog(IReadOnlyList<AdoProject> projects) : IProjectCatalog
    {
        public Task<IReadOnlyList<AdoProject>> GetAllAsync(CancellationToken cancellationToken) => Task.FromResult(projects);
    }

    private sealed class FakePullRequestSource(PullRequestDocument? pullRequest) : IPullRequestSource
    {
        public Task<PullRequestDocument?> TryGetByIdAsync(int id, CancellationToken cancellationToken) =>
            Task.FromResult<PullRequestDocument?>(null);

        public Task<PullRequestDocument?> TryGetAsync(AdoProject project, int id, CancellationToken cancellationToken) =>
            Task.FromResult(pullRequest);

        public Task<PullRequestDocument> GetAllDetailsAsync(PullRequestDocument pullRequest, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
