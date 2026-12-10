using AdoRead.AzureDevOps;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.TestManagement.WebApi;
using BuildTimeline = Microsoft.TeamFoundation.Build.WebApi.Timeline;

namespace AdoRead.UnitTests.AzureDevOps;

public sealed class PipelineSourceTests
{
    private static readonly DateTime Start = new(2026, 7, 9, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetTestResultsAsync_ReadsFromTheSkipInPagesUntilTheBudgetIsMet()
    {
        var client = new PagedTestResultsClient(Enumerable.Range(0, 450).Select(index => $"test-{index}").ToArray());

        IReadOnlyList<SourceTestResult> results = await new PipelineSource(client).GetTestResultsAsync(
            "Payments",
            7001,
            failedOnly: false,
            skip: 100,
            maxCount: 300,
            CancellationToken.None);

        Assert.Equal(Enumerable.Range(100, 300).Select(index => $"test-{index}"), results.Select(result => result.TestCaseTitle));
        Assert.Equal([(100, 200), (300, 100)], client.Requests);
    }

    [Fact]
    public async Task GetTestResultsAsync_StopsWhenTheRunEndsBeforeTheBudget()
    {
        var client = new PagedTestResultsClient(Enumerable.Range(0, 250).Select(index => $"test-{index}").ToArray());

        IReadOnlyList<SourceTestResult> results = await new PipelineSource(client).GetTestResultsAsync(
            "Payments",
            7001,
            failedOnly: false,
            skip: 100,
            maxCount: 1000,
            CancellationToken.None);

        Assert.Equal(150, results.Count);
        Assert.Equal([(100, 200)], client.Requests);
    }

    [Fact]
    public async Task GetTestRunsAsync_RunThatHasNotFinishedHasNoFinishTime()
    {
        var client = new PagedTestResultsClient([])
        {
            TestRuns = [new TestRun { Id = 7001, Name = "Unit", StartedDate = Start }]
        };

        SourceTestRun run = Assert.Single(await new PipelineSource(client).GetTestRunsAsync("Payments", 300, CancellationToken.None));

        Assert.Equal(new DateTimeOffset(Start), run.StartedAtUtc);
        Assert.Null(run.FinishedAtUtc);
    }

    /// <summary>Serves one test run's results by skip and top, as the service does, and records each request.</summary>
    private sealed class PagedTestResultsClient(IReadOnlyList<string> titles) : IPipelineClient
    {
        public List<(int Skip, int Top)> Requests { get; } = [];

        public IReadOnlyList<TestRun> TestRuns { get; init; } = [];

        public Task<IReadOnlyList<TestCaseResult>> GetTestResultsAsync(
            string project,
            int testRunId,
            bool failedOnly,
            int skip,
            int top,
            CancellationToken cancellationToken)
        {
            Requests.Add((skip, top));
            return Task.FromResult<IReadOnlyList<TestCaseResult>>(
                titles.Skip(skip).Take(top).Select(title => new TestCaseResult { TestCaseTitle = title }).ToArray());
        }

        public Task<IReadOnlyList<TestRun>> GetTestRunsAsync(string project, int buildId, CancellationToken cancellationToken) =>
            Task.FromResult(TestRuns);

        public Task<IReadOnlyList<Build>> GetPullRequestBuildsAsync(
            string project,
            string branchName,
            string repositoryId,
            int top,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Build> GetBuildAsync(string project, int buildId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<BuildTimeline?> GetTimelineAsync(string project, int buildId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BuildLog>> GetBuildLogsAsync(string project, int buildId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetBuildLogLinesAsync(
            string project,
            int buildId,
            int logId,
            long startLine,
            long endLine,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
