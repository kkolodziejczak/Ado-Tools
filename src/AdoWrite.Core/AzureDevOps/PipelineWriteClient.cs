using System.Net.Http;
using System.Text;
using Microsoft.Azure.Pipelines.WebApi;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Build = Microsoft.TeamFoundation.Build.WebApi.Build;

namespace AdoWrite.AzureDevOps;

/// <summary>A pipeline by its ID, name and folder, such as <c>\Deploy</c>.</summary>
public sealed record PipelineRef(int Id, string Name, string? Folder);

/// <summary>A run of a pipeline as the write commands need it.</summary>
public sealed record PipelineRunInfo(
    int Id,
    int PipelineId,
    string PipelineName,
    string? Branch,
    BuildStatus Status,
    BuildResult? Result,
    Guid? RequestedForId,
    DateTime? QueuedAtUtc,
    IReadOnlyDictionary<string, string> Parameters);

/// <summary>One record of a run's timeline: a stage, a check or an approval inside it.</summary>
public sealed record TimelineEntry(Guid Id, Guid? ParentId, string Type, string? Name, string? Identifier, string State);

/// <summary>A stage approval: whether it still waits, who may approve it, and its instructions.</summary>
public sealed record StageApprovalInfo(Guid Id, string Status, IReadOnlyList<string> Approvers, string? Instructions);

/// <summary>The calls behind <c>pipeline run create</c>, <c>pipeline run cancel</c> and <c>pipeline stage approve|reject</c>.</summary>
public interface IPipelineWriteClient
{
    /// <summary>The project's pipelines with this name, in any folder; Azure DevOps matches the name without regard to case.</summary>
    Task<IReadOnlyList<PipelineRef>> FindPipelinesAsync(string project, string name, CancellationToken cancellationToken);

    /// <summary>Lets Azure DevOps check a run without starting it: the parameters and the YAML they produce.</summary>
    Task PreviewAsync(string project, int pipelineId, string branch, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken);

    Task<PipelineRunInfo> RunAsync(string project, int pipelineId, string branch, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken);

    /// <summary>Every run of the pipeline on <paramref name="branch"/> that <paramref name="requestedFor"/> queued since <paramref name="since"/>, newest first.</summary>
    Task<IReadOnlyList<PipelineRunInfo>> GetRecentRunsAsync(string project, int pipelineId, string branch, DateTime since, Guid requestedFor, CancellationToken cancellationToken);

    Task<PipelineRunInfo> GetRunAsync(string project, int runId, CancellationToken cancellationToken);

    Task CancelAsync(string project, int runId, CancellationToken cancellationToken);

    Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(string project, int runId, CancellationToken cancellationToken);

    Task<StageApprovalInfo> GetApprovalAsync(string project, Guid approvalId, CancellationToken cancellationToken);

    /// <summary>Approves or rejects one approval as the token owner, with an optional comment.</summary>
    Task UpdateApprovalAsync(string project, Guid approvalId, bool approve, string? comment, CancellationToken cancellationToken);
}

public sealed class SdkPipelineWriteClient(PipelinesHttpClient pipelines, BuildHttpClient builds, PipelineApprovalHttpClient approvals) : IPipelineWriteClient
{
    /// <summary>Far more runs than one person queues of one pipeline and branch in a few minutes.</summary>
    private const int RecentRuns = 1000;

    public async Task<IReadOnlyList<PipelineRef>> FindPipelinesAsync(string project, string name, CancellationToken cancellationToken)
    {
        List<BuildDefinitionReference> found = await builds.GetDefinitionsAsync(project, name: name, userState: null, cancellationToken: cancellationToken);
        return [.. found.Select(definition => new PipelineRef(definition.Id, definition.Name, definition.Path))];
    }

    public Task PreviewAsync(string project, int pipelineId, string branch, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
        pipelines.PreviewAsync(Parameters(branch, parameters, preview: true), project, pipelineId, pipelineVersion: null, userState: null, cancellationToken: cancellationToken);

    public async Task<PipelineRunInfo> RunAsync(string project, int pipelineId, string branch, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        Run run = await pipelines.RunPipelineAsync(Parameters(branch, parameters, preview: false), project, pipelineId, pipelineVersion: null, userState: null, cancellationToken: cancellationToken);
        try
        {
            return await GetRunAsync(project, run.Id, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The run is queued either way; what the run's own read would add is only its details.
            return new PipelineRunInfo(run.Id, pipelineId, run.Pipeline?.Name ?? run.Name ?? string.Empty, branch, BuildStatus.NotStarted, null, null, DateTime.UtcNow, parameters);
        }
    }

    private static RunPipelineParameters Parameters(string branch, IReadOnlyDictionary<string, string> parameters, bool preview)
    {
        var run = new RunPipelineParameters { PreviewRun = preview };
        run.Resources = new RunResourcesParameters();
        run.Resources.Repositories["self"] = new RepositoryResourceParameters { RefName = branch };
        foreach ((string name, string value) in parameters)
        {
            run.TemplateParameters[name] = value;
        }

        return run;
    }

    public async Task<IReadOnlyList<PipelineRunInfo>> GetRecentRunsAsync(string project, int pipelineId, string branch, DateTime since, Guid requestedFor, CancellationToken cancellationToken)
    {
        List<Build> found = await ((BuildHttpClientBase)builds).GetBuildsAsync(
            project,
            definitions: [pipelineId],
            minTime: since,
            requestedFor: requestedFor.ToString(),
            branchName: branch,
            top: RecentRuns,
            queryOrder: BuildQueryOrder.QueueTimeDescending,
            userState: null,
            cancellationToken: cancellationToken);
        return [.. found.Select(Map)];
    }

    public async Task<PipelineRunInfo> GetRunAsync(string project, int runId, CancellationToken cancellationToken) =>
        Map(await builds.GetBuildAsync(project, runId, propertyFilters: null, userState: null, cancellationToken: cancellationToken));

    /// <summary>The update is routed by the run's own project reference, so it is read first.</summary>
    public async Task CancelAsync(string project, int runId, CancellationToken cancellationToken)
    {
        Build build = await builds.GetBuildAsync(project, runId, propertyFilters: null, userState: null, cancellationToken: cancellationToken);
        await builds.UpdateBuildAsync(new Build { Id = runId, Project = build.Project, Status = BuildStatus.Cancelling }, false, null, cancellationToken);
    }

    public async Task<IReadOnlyList<TimelineEntry>> GetTimelineAsync(string project, int runId, CancellationToken cancellationToken)
    {
        Timeline? timeline = await builds.GetBuildTimelineAsync(project, runId, userState: null, cancellationToken: cancellationToken);
        return [.. (timeline?.Records ?? []).Select(record => new TimelineEntry(
            record.Id,
            record.ParentId,
            record.RecordType ?? string.Empty,
            record.Name,
            record.Identifier,
            record.State?.ToString().ToLowerInvariant() ?? "pending"))];
    }

    public Task<StageApprovalInfo> GetApprovalAsync(string project, Guid approvalId, CancellationToken cancellationToken) =>
        approvals.GetAsync(project, approvalId, cancellationToken);

    public Task UpdateApprovalAsync(string project, Guid approvalId, bool approve, string? comment, CancellationToken cancellationToken) =>
        approvals.UpdateAsync(project, approvalId, approve, comment, cancellationToken);

    private static PipelineRunInfo Map(Build build) =>
        new(
            build.Id,
            build.Definition?.Id ?? 0,
            build.Definition?.Name ?? string.Empty,
            build.SourceBranch,
            build.Status ?? BuildStatus.None,
            build.Result,
            Guid.TryParse(build.RequestedFor?.Id, out Guid requestedFor) ? requestedFor : null,
            build.QueueTime,
            build.TemplateParameters is { } values ? values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) : new Dictionary<string, string>());
}

/// <summary>
/// The pipeline approvals REST API, which the .NET client library has no client for: read one approval with
/// its steps, and approve or reject it.
/// </summary>
public sealed class PipelineApprovalHttpClient : VssHttpClientBase
{
    private const string ApiVersion = "7.1";

    public PipelineApprovalHttpClient(Uri baseUrl, VssCredentials credentials)
        : base(baseUrl, credentials)
    {
    }

    public PipelineApprovalHttpClient(Uri baseUrl, VssCredentials credentials, VssHttpRequestSettings settings)
        : base(baseUrl, credentials, settings)
    {
    }

    public PipelineApprovalHttpClient(Uri baseUrl, VssCredentials credentials, params DelegatingHandler[] handlers)
        : base(baseUrl, credentials, handlers)
    {
    }

    public PipelineApprovalHttpClient(Uri baseUrl, VssCredentials credentials, VssHttpRequestSettings settings, params DelegatingHandler[] handlers)
        : base(baseUrl, credentials, settings, handlers)
    {
    }

    public PipelineApprovalHttpClient(Uri baseUrl, HttpMessageHandler pipeline, bool disposeHandler)
        : base(baseUrl, pipeline, disposeHandler)
    {
    }

    public async Task<StageApprovalInfo> GetAsync(string project, Guid approvalId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(project, $"/{approvalId}?$expand=steps&"));
        JObject approval = await SendAsync<JObject>(request, userState: null, cancellationToken);
        return new StageApprovalInfo(
            approvalId,
            approval.Value<string>("status") ?? "unknown",
            [.. (approval["steps"] as JArray ?? []).Select(step => step["assignedApprover"]?.Value<string>("displayName")).OfType<string>()],
            approval.Value<string>("instructions"));
    }

    public async Task UpdateAsync(string project, Guid approvalId, bool approve, string? comment, CancellationToken cancellationToken)
    {
        string body = JsonConvert.SerializeObject(new[] { new { approvalId, status = approve ? "approved" : "rejected", comment = comment ?? string.Empty } });
        using var request = new HttpRequestMessage(new HttpMethod("PATCH"), Url(project, "?"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        await SendAsync<JObject>(request, userState: null, cancellationToken);
    }

    private Uri Url(string project, string pathAndQuery) =>
        new(BaseAddress, $"{Uri.EscapeDataString(project)}/_apis/pipelines/approvals{pathAndQuery}api-version={ApiVersion}");
}
