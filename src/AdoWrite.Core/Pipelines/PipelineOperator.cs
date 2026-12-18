using System.Text.Json.Serialization;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using Microsoft.TeamFoundation.Build.WebApi;

namespace AdoWrite.Pipelines;

public static class PipelineKinds
{
    public const string RunCreate = "pipelineRunCreate";
    public const string RunCancel = "pipelineRunCancel";
    public const string StageApprove = "pipelineStageApprove";
    public const string StageReject = "pipelineStageReject";
}

public static class PipelineOutcomes
{
    public const string Queued = "queued";

    /// <summary>A run you started of this pipeline, branch and parameters was queued minutes ago, so none was started.</summary>
    public const string Existing = "existing";

    public const string Cancelled = "cancelled";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Unchanged = "unchanged";
    public const string Preview = "preview";
}

/// <summary>
/// The result of <c>pipeline run create</c> or <c>pipeline run cancel</c>. <see cref="Status"/> is the run's
/// status after the command, and <see cref="PreviousStatus"/> the one it had; a new run has none.
/// </summary>
public sealed record PipelineRunDocument(
    string Outcome,
    string Project,
    int PipelineId,
    string Pipeline,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RunId,
    string Branch,
    IReadOnlyDictionary<string, string> Parameters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreviousStatus,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Uri? Url,
    string ActingAs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Notice = null);

/// <summary>
/// The result of <c>pipeline stage approve</c> or <c>reject</c>: the run and stage, each approval the stage
/// waits for with who may give it, and its instructions. <see cref="Status"/> is the approvals' status after
/// the command and <see cref="PreviousStatus"/> before it.
/// </summary>
public sealed record StageApprovalDocument(
    string Outcome,
    string Project,
    int RunId,
    string Pipeline,
    string Branch,
    string Stage,
    IReadOnlyList<Guid> ApprovalIds,
    IReadOnlyList<string> Approvers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instructions,
    string PreviousStatus,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Comment,
    Uri Url,
    string ActingAs);

/// <summary>
/// Starts a pipeline run, cancels one, and approves or rejects the approval a stage waits for. Each is safe
/// to run again: a run you started of the same pipeline, branch and parameters in the last
/// <see cref="DuplicateWindow"/> is returned instead of starting another, a finished run is not cancelled,
/// and a stage that waits for nothing is left alone.
/// </summary>
internal sealed class PipelineOperator(IPipelineWriteClient client, IPeopleDirectory people, Uri organizationUrl, TimeProvider clock)
{
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(10);

    public async Task<PipelineRunDocument> RunAsync(
        string project,
        string pipeline,
        string branch,
        IReadOnlyDictionary<string, string> parameters,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        PipelineRef definition = await FindPipelineAsync(project, pipeline, cancellationToken);
        Person me = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);
        using IDisposable runLock = await PostLock.AcquireAsync(organizationUrl, $"pipeline-run:{project}:{definition.Id}:{branch}", cancellationToken);
        if (dryRun)
        {
            await RefusableAsync(async () =>
            {
                await client.PreviewAsync(project, definition.Id, branch, parameters, cancellationToken);
                return true;
            }, cancellationToken);
        }

        DateTime since = clock.GetUtcNow().UtcDateTime - DuplicateWindow;
        IReadOnlyList<PipelineRunInfo> recent = await AzureDevOpsCall.RunAsync(() => client.GetRecentRunsAsync(project, definition.Id, branch, since, me.Id, cancellationToken), cancellationToken);
        if (recent.FirstOrDefault(run => run.RequestedForId == me.Id && run.QueuedAtUtc >= since && SameParameters(run.Parameters, parameters)) is { } earlier)
        {
            return Document(PipelineOutcomes.Existing, earlier, project, definition, branch, parameters, me) with
            {
                Notice = $"You started run {earlier.Id} of this pipeline, branch and parameters less than {DuplicateWindow.TotalMinutes:0} minutes ago, so no other run was started. Run the command again later to start another."
            };
        }

        if (dryRun)
        {
            return new PipelineRunDocument(PipelineOutcomes.Preview, project, definition.Id, Name(definition), null, branch, parameters, null, "notStarted", null, me.DisplayName);
        }

        PipelineRunInfo started = await RefusableAsync(() => client.RunAsync(project, definition.Id, branch, parameters, cancellationToken), cancellationToken);
        return Document(PipelineOutcomes.Queued, started, project, definition, branch, parameters, me);
    }

    /// <summary>
    /// A run Azure DevOps refuses, such as an unknown parameter, a value a parameter doesn't allow or a branch
    /// the pipeline can't run on, is refused with its own reason.
    /// </summary>
    private static async Task<T> RefusableAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await AzureDevOpsCall.RunAsync(call, cancellationToken);
        }
        catch (WriteException exception) when (exception.InnerException is Microsoft.VisualStudio.Services.Common.VssServiceException refusal
            && (refusal is not Microsoft.VisualStudio.Services.WebApi.VssServiceResponseException response || response.HttpStatusCode == System.Net.HttpStatusCode.BadRequest))
        {
            throw new WriteException("azureDevOps", "pipelineRefused", $"Azure DevOps refused the run: {refusal.Message}", ExitCodes.Error, innerException: exception);
        }
    }

    /// <summary>
    /// A pipeline by ID, by name, or by folder and name such as <c>\Deploy\Web</c>; a name two folders share is
    /// refused. Azure DevOps reads the name as a pattern, so only a pipeline with exactly that name counts.
    /// </summary>
    private async Task<PipelineRef> FindPipelineAsync(string project, string pipeline, CancellationToken cancellationToken)
    {
        string wanted = pipeline.Trim('\\');
        string name = wanted[(wanted.LastIndexOf('\\') + 1)..];
        if (name.Length == 0)
        {
            throw WriteException.Rejected("pipelineNotFound", $"'{pipeline}' names no pipeline. Name one by name, by folder and name, or by ID; 'ado-read pipeline list' shows them.");
        }

        if (int.TryParse(wanted, out int id))
        {
            return new PipelineRef(id, wanted, null);
        }

        IReadOnlyList<PipelineRef> found = await AzureDevOpsCall.RunAsync(() => client.FindPipelinesAsync(project, name, cancellationToken), cancellationToken);
        PipelineRef[] matches = wanted.Contains('\\', StringComparison.Ordinal)
            ? [.. found.Where(candidate => string.Equals(Name(candidate).Trim('\\'), wanted, StringComparison.OrdinalIgnoreCase))]
            : [.. found.Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))];
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw WriteException.Rejected("pipelineNotFound", $"Project {project} has no pipeline '{pipeline}'. 'ado-read pipeline list' shows them."),
            _ => throw WriteException.Rejected("pipelineAmbiguous", $"{matches.Length} pipelines are named '{pipeline}': {string.Join(", ", matches.Select(Name))}. Name one by its folder, such as \\Deploy\\{name}, or by ID.")
        };
    }

    private static string Name(PipelineRef pipeline) =>
        pipeline.Folder is { Length: > 1 } folder ? $"{folder.TrimEnd('\\')}\\{pipeline.Name}" : pipeline.Name;

    /// <summary>The same parameters with the same values, no more and no fewer: a run with other values set is another run.</summary>
    private static bool SameParameters(IReadOnlyDictionary<string, string> run, IReadOnlyDictionary<string, string> asked) =>
        run.Count == asked.Count && asked.All(parameter => run.TryGetValue(parameter.Key, out string? value) && value == parameter.Value);

    public async Task<PipelineRunDocument> CancelAsync(string project, int runId, bool dryRun, CancellationToken cancellationToken)
    {
        PipelineRunInfo run = await GetRunAsync(project, runId, cancellationToken);
        Person me = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);
        var definition = new PipelineRef(run.PipelineId, run.PipelineName, null);
        string branch = run.Branch ?? string.Empty;
        if (run.Status is BuildStatus.Completed or BuildStatus.Cancelling)
        {
            return Document(PipelineOutcomes.Unchanged, run, project, definition, branch, run.Parameters, me) with { PreviousStatus = StatusName(run) };
        }

        if (!dryRun)
        {
            await AzureDevOpsCall.RunAsync(() => client.CancelAsync(project, runId, cancellationToken), cancellationToken);
        }

        return Document(dryRun ? PipelineOutcomes.Preview : PipelineOutcomes.Cancelled, run, project, definition, branch, run.Parameters, me) with
        {
            PreviousStatus = StatusName(run),
            Status = "cancelling"
        };
    }

    /// <summary>
    /// Approves or rejects what the stage named <paramref name="stage"/> waits for: each approval in its
    /// timeline that is not finished. The stage is matched by its display name or identifier, without regard to case;
    /// a name that fits more than one stage is refused, so the stage decided is always the one meant.
    /// </summary>
    /// <param name="approvedIds">From the approval window: the approvals the person saw; anything else waiting by then is refused.</param>
    public async Task<StageApprovalDocument> DecideAsync(string project, int runId, string stage, bool approve, string? comment, bool dryRun, CancellationToken cancellationToken, IReadOnlyList<Guid>? approvedIds = null)
    {
        PipelineRunInfo run = await GetRunAsync(project, runId, cancellationToken);
        Person me = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);
        IReadOnlyList<TimelineEntry> timeline = await AzureDevOpsCall.RunAsync(() => client.GetTimelineAsync(project, runId, cancellationToken), cancellationToken);
        TimelineEntry[] stages = [.. timeline.Where(entry => entry.Type == "Stage")];
        TimelineEntry[] named = [.. stages.Where(entry => string.Equals(entry.Name, stage, StringComparison.OrdinalIgnoreCase) || string.Equals(entry.Identifier, stage, StringComparison.OrdinalIgnoreCase))];
        TimelineEntry found = named.Length switch
        {
            1 => named[0],
            0 => throw WriteException.Rejected("stageNotFound", $"Run {runId} has no stage '{stage}'. Its stages are: {string.Join(", ", stages.Select(entry => entry.Name))}."),
            _ => throw WriteException.Rejected(
                "stageAmbiguous",
                $"{named.Length} stages of run {runId} are named '{stage}': {string.Join(", ", named.Select(entry => $"{entry.Name} ({entry.Identifier})"))}. Name one by the identifier in brackets.")
        };
        TimelineEntry[] approvalRecords = [.. timeline.Where(entry => entry.Type == "Checkpoint.Approval" && Within(entry, found.Id, timeline))];
        var waiting = new List<StageApprovalInfo>();
        foreach (TimelineEntry record in approvalRecords)
        {
            StageApprovalInfo approval = await AzureDevOpsCall.RunAsync(() => client.GetApprovalAsync(project, record.Id, cancellationToken), cancellationToken);
            if (approval.Status == "pending")
            {
                waiting.Add(approval);
            }
        }

        string decided = approve ? "approved" : "rejected";
        StageApprovalDocument Document(string outcome, string previous, string status) =>
            new(
                outcome,
                project,
                runId,
                run.PipelineName,
                run.Branch ?? string.Empty,
                found.Name ?? stage,
                [.. waiting.Select(approval => approval.Id)],
                [.. waiting.SelectMany(approval => approval.Approvers).Distinct(StringComparer.Ordinal)],
                waiting.Select(approval => approval.Instructions).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)),
                previous,
                status,
                comment,
                RunUrl(project, runId),
                me.DisplayName);

        if (waiting.Count == 0)
        {
            return approvalRecords.Length > 0
                ? Document(PipelineOutcomes.Unchanged, "decided", "decided")
                : throw WriteException.Rejected("noApprovalPending", $"Stage '{found.Name}' of run {runId} waits for no approval.");
        }

        if (dryRun)
        {
            return Document(PipelineOutcomes.Preview, "pending", decided);
        }

        // A stage that was run again meanwhile waits for new approvals, which the person never saw. Fewer is
        // fine: an approval the person saw was decided meanwhile, for example by an earlier try of this one.
        if (approvedIds is not null && !waiting.All(approval => approvedIds.Contains(approval.Id)))
        {
            throw WriteException.Rejected("stageChanged", $"Stage '{found.Name}' of run {runId} waits for other approvals than the ones you approved, so nothing was decided. Ask for the decision again.");
        }

        var done = new List<Guid>(waiting.Count);
        foreach (StageApprovalInfo approval in waiting)
        {
            try
            {
                await AzureDevOpsCall.RunAsync(() => client.UpdateApprovalAsync(project, approval.Id, approve, comment, cancellationToken), cancellationToken);
            }
            catch (WriteException failure) when (done.Count > 0)
            {
                throw new WriteException(
                    failure.Scope,
                    failure.Code,
                    $"Approval {string.Join(", ", done)} was {decided}, then deciding approval {approval.Id} failed: {failure.Message} "
                        + "Running the command again decides only what still waits.",
                    failure.ExitCode,
                    failure.Transient,
                    failure);
            }

            done.Add(approval.Id);
        }

        return Document(approve ? PipelineOutcomes.Approved : PipelineOutcomes.Rejected, "pending", decided);
    }

    /// <summary>Whether <paramref name="entry"/> sits under the record <paramref name="ancestor"/> in the timeline.</summary>
    private static bool Within(TimelineEntry entry, Guid ancestor, IReadOnlyList<TimelineEntry> timeline)
    {
        Dictionary<Guid, TimelineEntry> byId = timeline.GroupBy(record => record.Id).ToDictionary(group => group.Key, group => group.First());
        Guid? parent = entry.ParentId;
        for (int depth = 0; parent is { } id && depth < 16; depth++)
        {
            if (id == ancestor)
            {
                return true;
            }

            parent = byId.TryGetValue(id, out TimelineEntry? next) ? next.ParentId : null;
        }

        return false;
    }

    private Task<PipelineRunInfo> GetRunAsync(string project, int runId, CancellationToken cancellationToken) =>
        AzureDevOpsCall.RunAsync(
            () => client.GetRunAsync(project, runId, cancellationToken),
            cancellationToken,
            WriteException.NotFound("runNotFound", $"Project {project} has no run {runId}, or the token cannot read it."));

    private PipelineRunDocument Document(string outcome, PipelineRunInfo run, string project, PipelineRef pipeline, string branch, IReadOnlyDictionary<string, string> parameters, Person me) =>
        new(outcome, project, pipeline.Id, Name(pipeline), run.Id, branch, parameters, null, StatusName(run), RunUrl(project, run.Id), me.DisplayName);

    private static string StatusName(PipelineRunInfo run) =>
        run.Status == BuildStatus.Completed && run.Result is { } result
            ? $"completed ({result.ToString().ToLowerInvariant()})"
            : run.Status.ToString().ToLowerInvariant();

    private Uri RunUrl(string project, int runId) => new(organizationUrl, $"{Uri.EscapeDataString(project)}/_build/results?buildId={runId}");
}
