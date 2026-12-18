using System.Globalization;
using System.Net.Http;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using Newtonsoft.Json.Linq;

namespace AdoRead.AzureDevOps;

/// <summary>An environment as its REST resource names it.</summary>
public sealed record EnvironmentRecord(int Id, string Name);

/// <summary>One deployment of a pipeline run's job to an environment.</summary>
public sealed record DeploymentRecord(
    int Id,
    int RunId,
    string? BuildNumber,
    int PipelineId,
    string Pipeline,
    string? Stage,
    string? Job,
    string? Result,
    DateTimeOffset? QueuedAtUtc,
    DateTimeOffset? FinishedAtUtc);

/// <summary>An approval that still waits, with the run it holds up.</summary>
public sealed record ApprovalRecord(Guid Id, int RunId, string? BuildNumber, int PipelineId, string Pipeline, DateTimeOffset? CreatedAtUtc);

/// <summary>
/// The environments and approvals REST APIs, which the .NET client library has no client for. It only
/// reads: the read-only handler of the connection refuses anything else.
/// </summary>
public sealed class PipelineRestClient : VssHttpClientBase
{
    private const string ApiVersion = "7.1";

    /// <summary>More environments than a project has, so one page holds them all.</summary>
    private const int MaxEnvironments = 1000;

    /// <summary>More approvals than wait for one person, so one page holds them all; without it Azure DevOps returns 50.</summary>
    private const int MaxApprovals = 1000;

    public PipelineRestClient(Uri baseUrl, VssCredentials credentials)
        : base(baseUrl, credentials)
    {
    }

    public PipelineRestClient(Uri baseUrl, VssCredentials credentials, VssHttpRequestSettings settings)
        : base(baseUrl, credentials, settings)
    {
    }

    public PipelineRestClient(Uri baseUrl, VssCredentials credentials, params DelegatingHandler[] handlers)
        : base(baseUrl, credentials, handlers)
    {
    }

    public PipelineRestClient(Uri baseUrl, VssCredentials credentials, VssHttpRequestSettings settings, params DelegatingHandler[] handlers)
        : base(baseUrl, credentials, settings, handlers)
    {
    }

    public PipelineRestClient(Uri baseUrl, HttpMessageHandler pipeline, bool disposeHandler)
        : base(baseUrl, pipeline, disposeHandler)
    {
    }

    public async Task<IReadOnlyList<EnvironmentRecord>> GetEnvironmentsAsync(string project, CancellationToken cancellationToken)
    {
        JObject page = await GetAsync(project, $"distributedtask/environments?$top={MaxEnvironments}&", cancellationToken);
        return [.. Values(page).Select(environment => new EnvironmentRecord(environment.Value<int>("id"), environment.Value<string>("name") ?? string.Empty))];
    }

    /// <summary>The newest deployments to the environment first.</summary>
    public async Task<IReadOnlyList<DeploymentRecord>> GetDeploymentsAsync(string project, int environmentId, int top, CancellationToken cancellationToken)
    {
        JObject page = await GetAsync(project, $"distributedtask/environments/{environmentId}/environmentdeploymentrecords?top={top}&", cancellationToken);
        return [.. Values(page).Select(record => new DeploymentRecord(
            record.Value<int>("id"),
            record["owner"]?.Value<int?>("id") ?? 0,
            record["owner"]?.Value<string>("name"),
            record["definition"]?.Value<int?>("id") ?? 0,
            record["definition"]?.Value<string>("name") ?? string.Empty,
            record.Value<string>("stageName"),
            record.Value<string>("jobName"),
            Camel(record["result"]),
            Time(record["queueTime"]),
            Time(record["finishTime"])))];
    }

    /// <summary>The approvals of the project that still wait for <paramref name="person"/>.</summary>
    public async Task<IReadOnlyList<ApprovalRecord>> GetPendingApprovalsAsync(string project, Guid person, CancellationToken cancellationToken)
    {
        JObject page = await GetAsync(project, $"pipelines/approvals?state=pending&userIds={person}&$top={MaxApprovals}&", cancellationToken);
        return [.. Values(page).Select(approval => new ApprovalRecord(
            Guid.TryParse(approval.Value<string>("id"), out Guid id) ? id : Guid.Empty,
            int.TryParse(approval["pipeline"]?["owner"]?.Value<string>("id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int runId) ? runId : 0,
            approval["pipeline"]?["owner"]?.Value<string>("name"),
            int.TryParse(approval["pipeline"]?.Value<string>("id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pipelineId) ? pipelineId : 0,
            approval["pipeline"]?.Value<string>("name") ?? string.Empty,
            Time(approval["createdOn"])))];
    }

    private async Task<JObject> GetAsync(string project, string pathAndQuery, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, $"{Uri.EscapeDataString(project)}/_apis/{pathAndQuery}api-version={ApiVersion}"));
        return await SendAsync<JObject>(request, userState: null, cancellationToken);
    }

    private static IEnumerable<JToken> Values(JObject page) => page["value"] as JArray ?? [];

    /// <summary>Azure DevOps names a result in words or, from some versions, by number; numbers are left unnamed.</summary>
    private static string? Camel(JToken? value) =>
        value?.Type == JTokenType.String && value.Value<string>() is { Length: > 0 } name ? char.ToLowerInvariant(name[0]) + name[1..] : null;

    private static DateTimeOffset? Time(JToken? value) =>
        value?.Type == JTokenType.Date ? Utc(value.Value<DateTime>())
        : value?.Type == JTokenType.String && DateTimeOffset.TryParse(value.Value<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset at) ? at
        : null;

    private static DateTimeOffset Utc(DateTime time) =>
        new(time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc));
}
