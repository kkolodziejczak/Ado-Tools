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

public interface IPipelineCatalog
{
    /// <summary>The project's pipelines, by folder then name; with <paramref name="name"/> only those so named, in any folder.</summary>
    Task<IReadOnlyList<PipelineDocument>> GetPipelinesAsync(string project, string? name, CancellationToken cancellationToken);

    /// <summary>The newest runs of one pipeline, on <paramref name="branch"/> when given.</summary>
    Task<IReadOnlyList<PipelineRunEntry>> GetRunsAsync(string project, int pipelineId, string? branch, int top, CancellationToken cancellationToken);
}

public sealed class SdkPipelineCatalog(BuildHttpClient client, Uri organizationUrl) : IPipelineCatalog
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

    private Uri Browser(string project, string path) => new(organizationUrl, $"{Uri.EscapeDataString(project)}/{path}");

    private static string? Camel(string? name) => string.IsNullOrEmpty(name) ? null : char.ToLowerInvariant(name[0]) + name[1..];

    private static DateTimeOffset? Utc(DateTime? time) => time is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;
}
