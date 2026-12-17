using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoRead.AzureDevOps;

/// <summary>A Git repository: its project, default branch, and whether it is disabled, so nothing can be read from it.</summary>
public sealed record RepositoryDocument(Guid Id, string Name, string Project, string? DefaultBranch, bool IsDisabled, Uri? Browser);

public interface IRepositoryCatalog
{
    /// <summary>Every repository the token can read in <paramref name="project"/>, or in the organization when it is null, by project then name.</summary>
    Task<IReadOnlyList<RepositoryDocument>> GetAllAsync(string? project, CancellationToken cancellationToken);
}

public sealed class SdkRepositoryCatalog(GitHttpClient client) : IRepositoryCatalog
{
    public async Task<IReadOnlyList<RepositoryDocument>> GetAllAsync(string? project, CancellationToken cancellationToken)
    {
        List<GitRepository> repositories = project is null
            ? await client.GetRepositoriesAsync(includeLinks: null, includeAllUrls: null, includeHidden: null, userState: null, cancellationToken: cancellationToken)
            : await client.GetRepositoriesAsync(project, includeLinks: null, includeAllUrls: null, includeHidden: null, userState: null, cancellationToken: cancellationToken);
        return
        [
            .. repositories
                .Select(repository => new RepositoryDocument(
                    repository.Id,
                    repository.Name,
                    repository.ProjectReference?.Name ?? project ?? string.Empty,
                    repository.DefaultBranch,
                    repository.IsDisabled == true,
                    Uri.TryCreate(repository.WebUrl, UriKind.Absolute, out Uri? browser) ? browser : null))
                .OrderBy(repository => repository.Project, StringComparer.OrdinalIgnoreCase)
                .ThenBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)
        ];
    }
}
