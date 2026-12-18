using Microsoft.TeamFoundation.Core.WebApi;

namespace AdoRead.AzureDevOps;

public sealed record AdoTeam(Guid Id, string Name, string? Description);

public interface ITeamClient
{
    /// <summary>
    /// When <paramref name="mine"/> is true only teams the caller belongs to are returned, which
    /// is almost always the useful set when picking a team to read a sprint from.
    /// </summary>
    Task<IReadOnlyList<AdoTeam>> GetTeamsAsync(string project, bool mine, CancellationToken cancellationToken);

    /// <summary>The identity IDs of the team's members; only <c>pr list --team</c> needs them.</summary>
    Task<IReadOnlyList<Guid>> GetMemberIdsAsync(string project, string team, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This team client lists no members.");

    /// <summary>Every team the caller belongs to, in every project, in one call; only <c>pr list --team mine</c> needs them.</summary>
    Task<IReadOnlyList<(string Project, string Team)>> GetMyTeamsAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("This team client lists no teams of the caller.");
}

/// <summary>
/// Reads teams and members page by page: Azure DevOps returns at most a page of them per call, 100 by
/// default, and a list cut there would silently leave out teams or the pull requests of members.
/// </summary>
public sealed class SdkTeamClient(TeamHttpClient client) : ITeamClient
{
    private const int PageSize = 100;

    /// <summary>A safety stop for a service that never returns a short page: 100,000 teams or members.</summary>
    private const int MaxPages = 1000;

    public async Task<IReadOnlyList<AdoTeam>> GetTeamsAsync(
        string project,
        bool mine,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<WebApiTeam> teams = await AllPagesAsync(skip => client.GetTeamsAsync(
            project,
            mine,
            top: PageSize,
            skip: skip,
            expandIdentity: null,
            userState: null,
            cancellationToken));
        return teams
            .Select(team => new AdoTeam(team.Id, team.Name, team.Description))
            .OrderBy(team => team.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<IReadOnlyList<Guid>> GetMemberIdsAsync(string project, string team, CancellationToken cancellationToken)
    {
        IReadOnlyList<Microsoft.VisualStudio.Services.WebApi.TeamMember> members = await AllPagesAsync(skip => client.GetTeamMembersWithExtendedPropertiesAsync(
            project,
            team,
            top: PageSize,
            skip: skip,
            userState: null,
            cancellationToken));
        return [.. members.Select(member => Guid.TryParse(member.Identity?.Id, out Guid id) ? id : Guid.Empty).Where(id => id != Guid.Empty)];
    }

    public async Task<IReadOnlyList<(string Project, string Team)>> GetMyTeamsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<WebApiTeam> teams = await AllPagesAsync(skip => client.GetAllTeamsAsync(mine: true, top: PageSize, skip: skip, expandIdentity: null, userState: null, cancellationToken));
        return [.. teams.Select(team => (team.ProjectName, team.Name)).Order()];
    }

    internal static async Task<IReadOnlyList<T>> AllPagesAsync<T>(Func<int, Task<List<T>>> page)
    {
        var all = new List<T>();
        for (int pages = 0; pages < MaxPages; pages++)
        {
            List<T> next = await page(pages * PageSize);
            all.AddRange(next);
            if (next.Count < PageSize)
            {
                break;
            }
        }

        return all;
    }
}
