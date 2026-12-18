using AdoWrite.AzureDevOps;
using Microsoft.TeamFoundation.Build.WebApi;

namespace AdoWrite.UnitTests;

/// <summary>Pipelines, runs, their timelines and stage approvals, as Azure DevOps keeps them.</summary>
internal sealed class FakePipelineClient : IPipelineWriteClient
{
    public const int RunId = 9002;

    public static readonly Guid StageId = Guid.Parse("00000000-0000-0000-0000-0000000005a1");
    public static readonly Guid CheckpointId = Guid.Parse("00000000-0000-0000-0000-0000000005a2");
    public static readonly Guid ApprovalId = Guid.Parse("00000000-0000-0000-0000-0000000005a3");

    public List<PipelineRef> Definitions { get; } = [new(31, "Deploy Web", @"\Deploy"), new(32, "CI", @"\")];

    public List<PipelineRunInfo> Runs { get; } =
    [
        new(RunId, 31, "Deploy Web", "refs/heads/main", BuildStatus.InProgress, null, Fabricated.Author.Id, DateTime.UtcNow.AddHours(-2), new Dictionary<string, string> { ["environment"] = "dev" })
    ];

    public List<TimelineEntry> Timeline { get; } =
    [
        new(StageId, null, "Stage", "Deploy to test", "deploy_test", "pending"),
        new(CheckpointId, StageId, "Checkpoint", "Checkpoint", null, "inProgress"),
        new(ApprovalId, CheckpointId, "Checkpoint.Approval", "Approval", null, "inProgress")
    ];

    public Dictionary<Guid, StageApprovalInfo> Approvals { get; } = new()
    {
        [ApprovalId] = new(ApprovalId, "pending", [Fabricated.Author.DisplayName], "Check the dev smoke tests first.")
    };

    public List<(int PipelineId, string Branch, IReadOnlyDictionary<string, string> Parameters)> Started { get; } = [];

    public List<(int PipelineId, string Branch, IReadOnlyDictionary<string, string> Parameters)> Previews { get; } = [];

    public List<int> Cancelled { get; } = [];

    public List<(Guid ApprovalId, bool Approve, string? Comment)> Decisions { get; } = [];

    public Exception? RunFailure { get; set; }

    /// <summary>Approvals whose decision Azure DevOps fails, as it does for one the token owner may not give.</summary>
    public HashSet<Guid> FailingApprovals { get; } = [];

    /// <summary>As Azure DevOps matches the name: a pattern, where an empty one or a trailing * matches more than one name.</summary>
    public Task<IReadOnlyList<PipelineRef>> FindPipelinesAsync(string project, string name, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PipelineRef>>([.. Definitions.Where(definition => name.Length == 0
            || (name.EndsWith('*') ? definition.Name.StartsWith(name[..^1], StringComparison.OrdinalIgnoreCase) : string.Equals(definition.Name, name, StringComparison.OrdinalIgnoreCase)))]);

    public Task PreviewAsync(string project, int pipelineId, string branch, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        Previews.Add((pipelineId, branch, parameters));
        return RunFailure is null ? Task.CompletedTask : Task.FromException(RunFailure);
    }

    public Task<PipelineRunInfo> RunAsync(string project, int pipelineId, string branch, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        if (RunFailure is not null)
        {
            throw RunFailure;
        }

        Started.Add((pipelineId, branch, parameters));
        var run = new PipelineRunInfo(9100 + Started.Count, pipelineId, Definitions.First(definition => definition.Id == pipelineId).Name, branch, BuildStatus.NotStarted, null, Fabricated.Author.Id, DateTime.UtcNow, parameters);
        Runs.Insert(0, run);
        return Task.FromResult(run);
    }

    public Task<IReadOnlyList<PipelineRunInfo>> GetRecentRunsAsync(string project, int pipelineId, string branch, DateTime since, Guid requestedFor, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PipelineRunInfo>>([.. Runs.Where(run => run.PipelineId == pipelineId && run.Branch == branch && run.QueuedAtUtc >= since && run.RequestedForId == requestedFor)]);

    public Task<PipelineRunInfo> GetRunAsync(string project, int runId, CancellationToken cancellationToken) =>
        Runs.FirstOrDefault(run => run.Id == runId) is { } run ? Task.FromResult(run) : throw Fabricated.NotFound();

    public Task CancelAsync(string project, int runId, CancellationToken cancellationToken)
    {
        Cancelled.Add(runId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(string project, int runId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TimelineEntry>>(Timeline);

    public Task<StageApprovalInfo> GetApprovalAsync(string project, Guid approvalId, CancellationToken cancellationToken) =>
        Task.FromResult(Approvals[approvalId]);

    public Task UpdateApprovalAsync(string project, Guid approvalId, bool approve, string? comment, CancellationToken cancellationToken)
    {
        if (FailingApprovals.Contains(approvalId))
        {
            throw new Microsoft.VisualStudio.Services.WebApi.VssServiceResponseException(System.Net.HttpStatusCode.ServiceUnavailable, "Down.", null);
        }

        Decisions.Add((approvalId, approve, comment));
        Approvals[approvalId] = Approvals[approvalId] with { Status = approve ? "approved" : "rejected" };
        return Task.CompletedTask;
    }
}
