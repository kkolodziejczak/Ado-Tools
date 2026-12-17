using Microsoft.TeamFoundation.Build.WebApi;

namespace AdoRead.AzureDevOps;

/// <summary>A pipeline of a project: its ID, name and folder, such as <c>\Deploy</c>.</summary>
public sealed record PipelineDocument(int Id, string Name, string Folder, string Project, Uri? Browser);

/// <summary>
/// One run of a pipeline in a list: why it ran, on which branch and commit, how far it got, and when.
/// <see cref="Result"/> is null until it finishes.
/// </summary>
public sealed record PipelineRunEntry(
    int Id,
    string? BuildNumber,
    int PipelineId,
    string Pipeline,
    string? Branch,
    string? SourceCommitId,
    string Status,
    string? Result,
    string Reason,
    DateTimeOffset? QueuedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    Uri? Browser);

/// <summary>
/// One deployment of a run to an environment: which pipeline, run, stage and job, how it ended, and the
/// branch and commit the run built. <see cref="Result"/> is null until it finishes.
/// </summary>
public sealed record EnvironmentDeploymentEntry(
    int Id,
    int RunId,
    string? BuildNumber,
    int PipelineId,
    string Pipeline,
    string? Stage,
    string? Job,
    string? Result,
    string? Branch,
    string? SourceCommitId,
    DateTimeOffset? QueuedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    Uri? Browser);

/// <summary>An environment in a list, with its newest deployment, or null when nothing was deployed to it.</summary>
public sealed record PipelineEnvironmentEntry(int Id, string Name, string Project, EnvironmentDeploymentEntry? LatestDeployment, Uri? Browser);

/// <summary>One environment with its newest deployments first.</summary>
public sealed record PipelineEnvironmentDocument(int Id, string Name, string Project, IReadOnlyList<EnvironmentDeploymentEntry> Deployments, Uri? Browser);

/// <summary>A stage of a run that waits for an approval of yours: what to pass to <c>ado-write pipeline stage approve</c>.</summary>
public sealed record PendingStageApprovalEntry(
    Guid ApprovalId,
    int RunId,
    string? BuildNumber,
    int PipelineId,
    string Pipeline,
    string? Stage,
    string? Branch,
    DateTimeOffset? WaitingSinceUtc,
    Uri? Browser);

public interface IPipelineCatalog
{
    /// <summary>The project's pipelines, by folder then name; with <paramref name="name"/> only those so named, in any folder.</summary>
    Task<IReadOnlyList<PipelineDocument>> GetPipelinesAsync(string project, string? name, CancellationToken cancellationToken);

    /// <summary>The newest runs of one pipeline, on <paramref name="branch"/> when given.</summary>
    Task<IReadOnlyList<PipelineRunEntry>> GetRunsAsync(string project, int pipelineId, string? branch, int top, CancellationToken cancellationToken);

    /// <summary>The project's environments by name, each with its newest deployment.</summary>
    Task<IReadOnlyList<PipelineEnvironmentEntry>> GetEnvironmentsAsync(string project, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>The environment with this ID or name, ignoring case, with its newest <paramref name="top"/> deployments; null when the project has none such.</summary>
    Task<PipelineEnvironmentDocument?> GetEnvironmentAsync(string project, string idOrName, int top, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>The stages of the project's runs that wait for an approval of <paramref name="person"/>, the longest waiting first.</summary>
    Task<IReadOnlyList<PendingStageApprovalEntry>> GetApprovalsWaitingForAsync(string project, Guid person, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

public sealed class SdkPipelineCatalog(BuildHttpClient client, PipelineRestClient rest, Uri organizationUrl) : IPipelineCatalog
{
    public async Task<IReadOnlyList<PipelineDocument>> GetPipelinesAsync(string project, string? name, CancellationToken cancellationToken)
    {
        List<BuildDefinitionReference> definitions = await client.GetDefinitionsAsync(project, name: name, userState: null, cancellationToken: cancellationToken);
        return
        [
            .. definitions
                .Select(definition => new PipelineDocument(definition.Id, definition.Name, definition.Path ?? "\\", project, Browser(project, $"_build?definitionId={definition.Id}")))
                .OrderBy(definition => definition.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(definition => definition.Name, StringComparer.OrdinalIgnoreCase)
        ];
    }

    public async Task<IReadOnlyList<PipelineRunEntry>> GetRunsAsync(string project, int pipelineId, string? branch, int top, CancellationToken cancellationToken)
    {
        List<Build> builds = await client.GetBuildsAsync(
            project,
            definitions: [pipelineId],
            branchName: branch,
            top: top,
            queryOrder: BuildQueryOrder.QueueTimeDescending,
            userState: null,
            cancellationToken: cancellationToken);
        return
        [
            .. builds.Select(build => new PipelineRunEntry(
                build.Id,
                build.BuildNumber,
                build.Definition?.Id ?? pipelineId,
                build.Definition?.Name ?? string.Empty,
                build.SourceBranch,
                build.SourceVersion,
                Camel(build.Status?.ToString()) ?? "unknown",
                Camel(build.Result?.ToString()),
                Camel(build.Reason.ToString()) ?? "none",
                Utc(build.QueueTime),
                Utc(build.FinishTime),
                Browser(project, $"_build/results?buildId={build.Id}")))
        ];
    }

    public async Task<IReadOnlyList<PipelineEnvironmentEntry>> GetEnvironmentsAsync(string project, CancellationToken cancellationToken)
    {
        IReadOnlyList<EnvironmentRecord> environments = await rest.GetEnvironmentsAsync(project, cancellationToken);
        var latest = new List<(EnvironmentRecord Environment, DeploymentRecord? Deployment)>(environments.Count);
        foreach (EnvironmentRecord environment in environments.OrderBy(environment => environment.Name, StringComparer.OrdinalIgnoreCase))
        {
            latest.Add((environment, (await rest.GetDeploymentsAsync(project, environment.Id, 1, cancellationToken)).FirstOrDefault()));
        }

        Dictionary<int, Build> runs = await RunsAsync(project, latest.Select(entry => entry.Deployment).OfType<DeploymentRecord>(), cancellationToken);
        return
        [
            .. latest.Select(entry => new PipelineEnvironmentEntry(
                entry.Environment.Id,
                entry.Environment.Name,
                project,
                entry.Deployment is { } deployment ? Deployment(project, deployment, runs) : null,
                EnvironmentBrowser(project, entry.Environment.Id)))
        ];
    }

    public async Task<PipelineEnvironmentDocument?> GetEnvironmentAsync(string project, string idOrName, int top, CancellationToken cancellationToken)
    {
        IReadOnlyList<EnvironmentRecord> environments = await rest.GetEnvironmentsAsync(project, cancellationToken);
        EnvironmentRecord? found = environments.FirstOrDefault(environment => int.TryParse(idOrName, out int id)
            ? environment.Id == id
            : string.Equals(environment.Name, idOrName, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            return null;
        }

        IReadOnlyList<DeploymentRecord> deployments = await rest.GetDeploymentsAsync(project, found.Id, top, cancellationToken);
        Dictionary<int, Build> runs = await RunsAsync(project, deployments, cancellationToken);
        return new PipelineEnvironmentDocument(found.Id, found.Name, project, [.. deployments.Select(deployment => Deployment(project, deployment, runs))], EnvironmentBrowser(project, found.Id));
    }

    /// <summary>Each approval names its run; the stage it holds up is the one above it in that run's timeline.</summary>
    public async Task<IReadOnlyList<PendingStageApprovalEntry>> GetApprovalsWaitingForAsync(string project, Guid person, CancellationToken cancellationToken)
    {
        IReadOnlyList<ApprovalRecord> approvals = await rest.GetPendingApprovalsAsync(project, person, cancellationToken);
        var stages = new Dictionary<Guid, string?>();
        foreach (int runId in approvals.Select(approval => approval.RunId).Where(id => id > 0).Distinct())
        {
            Timeline? timeline = await client.GetBuildTimelineAsync(project, runId, userState: null, cancellationToken: cancellationToken);
            Dictionary<Guid, TimelineRecord> records = (timeline?.Records ?? []).GroupBy(record => record.Id).ToDictionary(group => group.Key, group => group.First());
            foreach (ApprovalRecord approval in approvals.Where(approval => approval.RunId == runId))
            {
                stages[approval.Id] = StageAbove(approval.Id, records);
            }
        }

        Dictionary<int, Build> runs = await RunsAsync(project, approvals.Select(approval => approval.RunId), cancellationToken);
        return
        [
            .. approvals
                .OrderBy(approval => approval.CreatedAtUtc)
                .Select(approval => new PendingStageApprovalEntry(
                    approval.Id,
                    approval.RunId,
                    approval.BuildNumber,
                    approval.PipelineId,
                    approval.Pipeline,
                    stages.GetValueOrDefault(approval.Id),
                    runs.GetValueOrDefault(approval.RunId)?.SourceBranch,
                    approval.CreatedAtUtc,
                    Browser(project, $"_build/results?buildId={approval.RunId}")))
        ];
    }

    /// <summary>The stage the record sits in: its first ancestor of type Stage.</summary>
    internal static string? StageAbove(Guid recordId, Dictionary<Guid, TimelineRecord> records)
    {
        Guid? id = recordId;
        for (int depth = 0; id is { } current && records.TryGetValue(current, out TimelineRecord? record) && depth < 16; depth++)
        {
            if (record.RecordType == "Stage")
            {
                return record.Name;
            }

            id = record.ParentId;
        }

        return null;
    }

    private Task<Dictionary<int, Build>> RunsAsync(string project, IEnumerable<DeploymentRecord> deployments, CancellationToken cancellationToken) =>
        RunsAsync(project, deployments.Select(deployment => deployment.RunId), cancellationToken);

    /// <summary>The runs by ID in one call, for their branch and commit; a deleted run is simply missing.</summary>
    private async Task<Dictionary<int, Build>> RunsAsync(string project, IEnumerable<int> runIds, CancellationToken cancellationToken)
    {
        int[] ids = [.. runIds.Where(id => id > 0).Distinct()];
        if (ids.Length == 0)
        {
            return [];
        }

        List<Build> builds = await client.GetBuildsAsync(project, buildIds: ids, userState: null, cancellationToken: cancellationToken);
        return builds.GroupBy(build => build.Id).ToDictionary(group => group.Key, group => group.First());
    }

    private EnvironmentDeploymentEntry Deployment(string project, DeploymentRecord deployment, Dictionary<int, Build> runs) =>
        new(
            deployment.Id,
            deployment.RunId,
            deployment.BuildNumber,
            deployment.PipelineId,
            deployment.Pipeline,
            deployment.Stage,
            deployment.Job,
            deployment.Result,
            runs.GetValueOrDefault(deployment.RunId)?.SourceBranch,
            runs.GetValueOrDefault(deployment.RunId)?.SourceVersion,
            deployment.QueuedAtUtc,
            deployment.FinishedAtUtc,
            Browser(project, $"_build/results?buildId={deployment.RunId}"));

    private Uri EnvironmentBrowser(string project, int environmentId) => Browser(project, $"_environments/{environmentId}");

    private Uri Browser(string project, string path) => new(organizationUrl, $"{Uri.EscapeDataString(project)}/{path}");

    private static string? Camel(string? name) => string.IsNullOrEmpty(name) ? null : char.ToLowerInvariant(name[0]) + name[1..];

    private static DateTimeOffset? Utc(DateTime? time) => time is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;
}
