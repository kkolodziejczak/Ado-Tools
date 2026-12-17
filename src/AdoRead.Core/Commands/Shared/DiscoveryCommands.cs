using System.CommandLine;
using AdoRead.AzureDevOps;
using AdoRead.Output;
using AdoRead.Privacy;
using AdoRead.Sprints;

namespace AdoRead.Commands.Shared;

/// <summary>
/// Project, team and repository discovery. These sit at the top level of every tool because a caller who does
/// not yet know the project or team starts here before any feature command needs one.
/// </summary>
public static class DiscoveryCommands
{
    public static IReadOnlyDictionary<Command, string> Configure(
        Command target,
        ToolCommandNames names,
        CommandServices services)
    {
        var context = new ReadCommandContext(services, names.Root);
        Command projects = CreateProjectsCommand(context, services);
        Command teams = CreateTeamsCommand(context, services);
        Command repositories = CreateRepositoriesCommand(context, services);
        target.Subcommands.Add(new Command("project", "Projects in the organization.") { Subcommands = { projects } });
        target.Subcommands.Add(new Command("team", "Teams in a project.") { Subcommands = { teams } });
        target.Subcommands.Add(new Command("repository", "Git repositories in the organization.") { Subcommands = { repositories } });
        return new Dictionary<Command, string>
        {
            [projects] = "projectSearch",
            [teams] = "teamSearch",
            [repositories] = "repositorySearch"
        };
    }

    private static Command CreateProjectsCommand(ReadCommandContext context, CommandServices services)
    {
        Option<string?> configOption = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command("list", "List every accessible project in the organization.");
        command.Options.Add(configOption);
        privacyOptions.AddTo(command);
        command.SetAction(async (parseResult, cancellationToken) => await context.RunAsync(
            "projectSearch",
            parseResult.GetValue(configOption),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            async (session, configuration, privacy, token) =>
            {
                IReadOnlyList<AdoProject> projects = await session.Projects.GetAllAsync(token);
                var envelope = new SearchEnvelope<ProjectDocument>(
                    "1.0",
                    "projectSearch",
                    projects.Count > 0 ? "success" : "notFound",
                    new { organizationUrl = configuration.OrganizationUrl },
                    services.TimeProvider.GetUtcNow(),
                    projects.Select(project => new ProjectDocument(project.Id, project.Name, project.Url)).ToArray(),
                    []);
                return PrivacyEnvelopes.Describe(envelope, privacy, []);
            },
            cancellationToken));
        return command;
    }

    private static Command CreateRepositoriesCommand(ReadCommandContext context, CommandServices services)
    {
        Option<string?> configOption = ReadCommandContext.CreateConfigOption();
        var projectOption = new Option<string?>("--project") { Description = "Only repositories of this project. Omit to list every accessible project's." };
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command("list", "List the Git repositories you can read, with their project and default branch.");
        command.Options.Add(configOption);
        command.Options.Add(projectOption);
        privacyOptions.AddTo(command);
        command.SetAction(async (parseResult, cancellationToken) => await context.RunAsync(
            "repositorySearch",
            parseResult.GetValue(configOption),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            async (session, configuration, privacy, token) =>
            {
                string? project = string.IsNullOrWhiteSpace(parseResult.GetValue(projectOption)) ? null : parseResult.GetValue(projectOption)!.Trim();
                IReadOnlyList<RepositoryDocument> repositories = await session.Repositories.GetAllAsync(project, token);
                var envelope = new SearchEnvelope<RepositoryDocument>(
                    "1.0",
                    "repositorySearch",
                    repositories.Count > 0 ? "success" : "notFound",
                    new RepositoryQuery(configuration.OrganizationUrl, project),
                    services.TimeProvider.GetUtcNow(),
                    repositories,
                    []);
                return PrivacyEnvelopes.Describe(envelope, privacy, []);
            },
            cancellationToken));
        return command;
    }

    private sealed record RepositoryQuery(
        Uri OrganizationUrl,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Project);

    private static Command CreateTeamsCommand(ReadCommandContext context, CommandServices services)
    {
        Option<string?> configOption = ReadCommandContext.CreateConfigOption();
        Option<string?> projectOption = ReadCommandContext.CreateProjectOption();
        var privacyOptions = new PrivacyRequestOptions();
        var allOption = new Option<bool>("--all")
        {
            Description = "Include teams you are not a member of."
        };
        var command = new Command("list", "List teams in a project.");
        command.Options.Add(configOption);
        command.Options.Add(projectOption);
        command.Options.Add(allOption);
        privacyOptions.AddTo(command);
        command.SetAction(async (parseResult, cancellationToken) => await context.RunAsync(
            "teamSearch",
            parseResult.GetValue(configOption),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            async (session, configuration, privacy, token) =>
            {
                string project = context.RequireProject(parseResult.GetValue(projectOption), configuration);
                bool mineOnly = !parseResult.GetValue(allOption);
                IReadOnlyList<AdoTeam> teams = await session.Teams.GetTeamsAsync(project, mineOnly, token);
                var envelope = new SearchEnvelope<TeamDocument>(
                    "1.0",
                    "teamSearch",
                    teams.Count > 0 ? "success" : "notFound",
                    new TeamQuery(configuration.OrganizationUrl, project, mineOnly),
                    services.TimeProvider.GetUtcNow(),
                    teams.Select(team => new TeamDocument(team.Id, team.Name, team.Description)).ToArray(),
                    []);
                return PrivacyEnvelopes.Filter(envelope, privacy, TeamPrivacy.Categories, team => TeamPrivacy.Apply(team, privacy));
            },
            cancellationToken));
        return command;
    }
}
