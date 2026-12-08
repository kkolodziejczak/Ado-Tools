using System.CommandLine;
using AdoRead.Configuration;
using AdoRead.Output;

namespace AdoRead.Commands.Shared;

public static class ConfigCommands
{
    public static IReadOnlyDictionary<Command, string> Configure(
        Command target,
        ToolCommandNames names,
        CommandServices services)
    {
        var configCommand = new Command("config", "Manage non-secret configuration.");
        configCommand.Subcommands.Add(CreateInitCommand(names, services));
        configCommand.Subcommands.Add(CreateShowCommand(services));
        configCommand.Subcommands.Add(CreateSetCommand(names, services));
        target.Subcommands.Add(configCommand);
        return new Dictionary<Command, string> { [configCommand] = "configuration" };
    }

    private static Command CreateInitCommand(ToolCommandNames names, CommandServices services)
    {
        var organizationOption = new Option<string>("--organization")
        {
            Description = "Azure DevOps organization URL.",
            Required = true
        };
        var configOption = CreateConfigOption();
        var forceOption = new Option<bool>("--force")
        {
            Description = "Replace an existing configuration file."
        };
        var projectOption = new Option<string?>("--project")
        {
            Description = $"Default project for the sprint and wiki commands. Discover one with '{Discovery(names, services, "project list")}'."
        };
        var teamOption = new Option<string?>("--team")
        {
            Description = $"Default team for the sprint commands. Discover one with '{Discovery(names, services, "team list")}'."
        };
        var command = new Command("init", "Create configuration.");
        command.Options.Add(organizationOption);
        command.Options.Add(configOption);
        command.Options.Add(forceOption);
        command.Options.Add(projectOption);
        command.Options.Add(teamOption);
        command.SetAction(async (parseResult, cancellationToken) => await InitializeAsync(
            parseResult.GetValue(organizationOption),
            parseResult.GetValue(configOption),
            parseResult.GetValue(forceOption),
            parseResult.GetValue(projectOption),
            parseResult.GetValue(teamOption),
            parseResult.GetValue(services.CompactOption),
            services,
            cancellationToken));
        return command;
    }

    private static async Task<int> InitializeAsync(
        string? organization,
        string? configPath,
        bool force,
        string? project,
        string? team,
        bool compact,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        try
        {
            AdoReadConfiguration configuration = CreateConfiguration(organization, project, team);
            await services.ConfigurationStore.SaveAsync(configPath, configuration, force, cancellationToken);
            await WriteSuccessAsync(configuration, compact, services, cancellationToken);
            return ExitCodes.Success;
        }
        catch (Exception exception) when (exception is ConfigurationException or UriFormatException)
        {
            SearchError error = exception is UriFormatException
                ? new SearchError(
                    "configuration",
                    null,
                    "invalidOrganizationUrl",
                    "The organization URL must use the form https://dev.azure.com/{organization}.",
                    false)
                : SearchError.FromException(exception);
            await WriteErrorAsync(error, compact, services, cancellationToken);
            return ExitCodes.InvalidInputOrConfiguration;
        }
    }

    private static AdoReadConfiguration CreateConfiguration(string? organization, string? project, string? team)
    {
        if (string.IsNullOrWhiteSpace(organization)
            || !Uri.TryCreate(organization, UriKind.Absolute, out Uri? organizationUrl))
        {
            throw new ConfigurationException(
                "invalidOrganizationUrl",
                "The organization URL must use the form https://dev.azure.com/{organization}.");
        }

        return AdoReadConfiguration.Create(
            organizationUrl,
            AdoReadConfiguration.DefaultRequestTimeoutSeconds,
            AdoReadConfiguration.DefaultMaxParallelProjects,
            project,
            team);
    }

    private static Command CreateShowCommand(CommandServices services)
    {
        var configOption = CreateConfigOption();
        var command = new Command("show", "Show configuration without credentials.");
        command.Options.Add(configOption);
        command.SetAction(async (parseResult, cancellationToken) => await ShowAsync(
            parseResult.GetValue(configOption),
            parseResult.GetValue(services.CompactOption),
            services,
            cancellationToken));
        return command;
    }

    private static Command CreateSetCommand(ToolCommandNames names, CommandServices services)
    {
        var configOption = CreateConfigOption();
        var projectOption = new Option<string?>("--project")
        {
            Description = $"Default project for the sprint and wiki commands; empty clears it. Discover one with '{Discovery(names, services, "project list")}'."
        };
        var teamOption = new Option<string?>("--team")
        {
            Description = $"Default team for the sprint commands; empty clears it. Discover one with '{Discovery(names, services, "team list")}'."
        };
        var command = new Command("set", "Change the default project or team, and keep the rest of the configuration.");
        command.Options.Add(configOption);
        command.Options.Add(projectOption);
        command.Options.Add(teamOption);
        command.SetAction(async (parseResult, cancellationToken) => await SetAsync(
            parseResult.GetValue(configOption),
            parseResult.GetResult(projectOption) is null ? null : new Setting(parseResult.GetValue(projectOption)),
            parseResult.GetResult(teamOption) is null ? null : new Setting(parseResult.GetValue(teamOption)),
            parseResult.GetValue(services.CompactOption),
            services,
            cancellationToken));
        return command;
    }

    /// <summary>A value given on the command line; an empty one clears the setting.</summary>
    private sealed record Setting(string? Value);

    private static async Task<int> SetAsync(
        string? configPath,
        Setting? project,
        Setting? team,
        bool compact,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        try
        {
            if (project is null && team is null)
            {
                throw new ConfigurationException("nothingToSet", "Name what to change: --project, --team or both.");
            }

            AdoReadConfiguration current = await services.ConfigurationStore.LoadAsync(configPath, cancellationToken);
            // A team belongs to its project, so another project drops the old project's team unless a team is given.
            bool otherProject = project is not null
                && !string.Equals(project.Value?.Trim(), current.DefaultProject, StringComparison.OrdinalIgnoreCase);
            AdoReadConfiguration changed = AdoReadConfiguration.Create(
                current.OrganizationUrl,
                checked((int)current.RequestTimeout.TotalSeconds),
                current.MaxParallelProjects,
                project is null ? current.DefaultProject : project.Value,
                team is not null ? team.Value : otherProject ? null : current.DefaultTeam);
            await services.ConfigurationStore.SaveAsync(configPath, changed, overwrite: true, cancellationToken);
            await WriteSuccessAsync(changed, compact, services, cancellationToken);
            return ExitCodes.Success;
        }
        catch (ConfigurationException exception)
        {
            await WriteErrorAsync(SearchError.FromException(exception), compact, services, cancellationToken);
            return ExitCodes.InvalidInputOrConfiguration;
        }
    }

    private static async Task<int> ShowAsync(
        string? configPath,
        bool compact,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        try
        {
            AdoReadConfiguration configuration = await services.ConfigurationStore.LoadAsync(configPath, cancellationToken);
            await WriteSuccessAsync(configuration, compact, services, cancellationToken);
            return ExitCodes.Success;
        }
        catch (ConfigurationException exception)
        {
            await WriteErrorAsync(SearchError.FromException(exception), compact, services, cancellationToken);
            return ExitCodes.InvalidInputOrConfiguration;
        }
    }

    private static async Task WriteSuccessAsync(
        AdoReadConfiguration configuration,
        bool compact,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        var view = new ConfigurationView(
            configuration.SchemaVersion,
            configuration.OrganizationUrl,
            checked((int)configuration.RequestTimeout.TotalSeconds),
            configuration.MaxParallelProjects,
            configuration.DefaultProject,
            configuration.DefaultTeam);
        SearchEnvelope<ConfigurationView> envelope = SearchEnvelopeFactory.Success(
            "configuration",
            [view],
            services.TimeProvider.GetUtcNow());
        await services.JsonOutput.WriteAsync(envelope, compact, cancellationToken);
    }

    private static async Task WriteErrorAsync(
        SearchError error,
        bool compact,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        SearchEnvelope<object> envelope = SearchEnvelopeFactory.Error(
            "configuration",
            [error],
            services.TimeProvider.GetUtcNow());
        await services.JsonOutput.WriteAsync(envelope, compact, cancellationToken);
    }

    /// <summary>Where to find a project or team: the write tools have no discovery commands, so they name the read tool's.</summary>
    private static string Discovery(ToolCommandNames names, CommandServices services, string command) =>
        services.ToolKind == ToolKind.Write ? $"ado-read {command}" : names.Invocation(command);

    private static Option<string?> CreateConfigOption() => new("--config")
    {
        Description = "Override the default ~/.ado-read/config.json path."
    };

    private sealed record ConfigurationView(
        int SchemaVersion,
        Uri OrganizationUrl,
        int RequestTimeoutSeconds,
        int MaxParallelProjects,
        string? DefaultProject,
        string? DefaultTeam);
}
