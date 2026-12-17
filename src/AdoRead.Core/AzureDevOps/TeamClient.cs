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

public sealed class SdkTeamClient(TeamHttpClient client) : ITeamClient
{
    public async Task<IReadOnlyList<AdoTeam>> GetTeamsAsync(
        string project,
        bool mine,
        CancellationToken cancellationToken)
    {
        List<WebApiTeam> teams = await client.GetTeamsAsync(
            project,
            mine,
            top: null,
            skip: null,
            expandIdentity: null,
            userState: null,
            cancellationToken);
        return teams
            .Select(team => new AdoTeam(team.Id, team.Name, team.Description))
            .OrderBy(team => team.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<IReadOnlyList<Guid>> GetMemberIdsAsync(string project, string team, CancellationToken cancellationToken)
    {
        List<Microsoft.VisualStudio.Services.WebApi.TeamMember> members = await client.GetTeamMembersWithExtendedPropertiesAsync(
            project,
            team,
            top: null,
            skip: null,
            userState: null,
            cancellationToken);
        return [.. members.Select(member => Guid.TryParse(member.Identity?.Id, out Guid id) ? id : Guid.Empty).Where(id => id != Guid.Empty)];
    }

    public async Task<IReadOnlyList<(string Project, string Team)>> GetMyTeamsAsync(CancellationToken cancellationToken)
    {
        List<WebApiTeam> teams = await client.GetAllTeamsAsync(mine: true, top: null, skip: null, expandIdentity: null, userState: null, cancellationToken);
        return [.. teams.Select(team => (team.ProjectName, team.Name)).Order()];
    }
}
