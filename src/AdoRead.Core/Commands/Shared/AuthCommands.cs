using System.CommandLine;
using System.Text.Json.Serialization;
using AdoRead.AzureDevOps;
using AdoRead.Configuration;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoRead.Privacy;

namespace AdoRead.Commands.Shared;

/// <summary>
/// Stores, checks and removes the personal access token of one organization in the OS credential
/// vault. No command accepts a token value: login reads it from a masked terminal prompt. Read and write
/// tools share the token. Login and status ask Azure DevOps whose token it is, so login stores only a
/// token Azure DevOps accepts, and status finds one that has expired. Login in a read tool also asks a
/// person for the privacy level when the organization has none yet; a write tool asks for none, because
/// it returns no Azure DevOps content. Without a configuration file, login is the whole setup: it takes
/// the organization from --organization or asks for it, offers a default project and team, and writes the
/// file once Azure DevOps accepted the token. It never changes an existing file.
/// </summary>
public static class AuthCommands
{
    private const string PrivacyLevelPrompt =
        "Choose what AI agents may receive from this organization:\n"
        + "  1 minimal   metadata only: ids, titles, states, paths, dates, counts and links\n"
        + "  2 standard  metadata plus text, comments, test messages and stack traces; people are aliased\n"
        + "  3 full      everything, including custom fields, images, people and build logs\n"
        + "Privacy level 1, 2 or 3 (empty keeps content withheld): ";

    public static IReadOnlyDictionary<Command, string> Configure(Command target, ToolCommandNames names, CommandServices services)
    {
        var authCommand = new Command("auth", "Store, check or remove the token of an organization in the OS credential vault.");
        Command login = CreateLoginCommand(names, services);
        Command status = CreateStatusCommand(names, services);
        Command logout = CreateLogoutCommand(services);
        authCommand.Subcommands.Add(login);
        authCommand.Subcommands.Add(status);
        authCommand.Subcommands.Add(logout);
        target.Subcommands.Add(authCommand);
        return new Dictionary<Command, string>
        {
            [login] = "authLogin",
            [status] = "authStatus",
            [logout] = "authLogout"
        };
    }

    private static Command CreateLoginCommand(ToolCommandNames names, CommandServices services)
    {
        Option<string?> organizationOption = CreateOrganizationOption();
        Option<string?> configOption = ReadCommandContext.CreateConfigOption();
        var command = new Command(
            "login",
            "Store a personal access token for an organization. The token is typed at a masked prompt, never passed as an argument.");
        command.Options.Add(organizationOption);
        command.Options.Add(configOption);
        command.SetAction(async (parseResult, cancellationToken) => await LoginAsync(
            parseResult.GetValue(organizationOption),
            parseResult.GetValue(configOption),
            parseResult.GetValue(services.CompactOption),
            names,
            services,
            cancellationToken));
        return command;
    }

    private static Command CreateStatusCommand(ToolCommandNames names, CommandServices services)
    {
        Option<string?> organizationOption = CreateOrganizationOption();
        Option<string?> configOption = ReadCommandContext.CreateConfigOption();
        var command = new Command("status", "Report whether a token is stored for an organization, in which vault, and whose it is.");
        command.Options.Add(organizationOption);
        command.Options.Add(configOption);
        command.SetAction(async (parseResult, cancellationToken) => await RunAsync(
            "authStatus",
            () => OrganizationSelection.ResolveAsync(parseResult.GetValue(organizationOption), parseResult.GetValue(configOption), services.ConfigurationStore, cancellationToken),
            parseResult.GetValue(services.CompactOption),
            services,
            organizationUrl => ReadTokenStateAsync(organizationUrl, names, services, cancellationToken),
            cancellationToken));
        return command;
    }

    private static Command CreateLogoutCommand(CommandServices services)
    {
        Option<string?> organizationOption = CreateOrganizationOption();
        Option<string?> configOption = ReadCommandContext.CreateConfigOption();
        var command = new Command("logout", "Remove the token stored for an organization from the OS credential vault.");
        command.Options.Add(organizationOption);
        command.Options.Add(configOption);
        command.SetAction(async (parseResult, cancellationToken) => await RunAsync(
            "authLogout",
            () => OrganizationSelection.ResolveAsync(parseResult.GetValue(organizationOption), parseResult.GetValue(configOption), services.ConfigurationStore, cancellationToken),
            parseResult.GetValue(services.CompactOption),
            services,
            organizationUrl => Task.FromResult(RemoveToken(organizationUrl, services)),
            cancellationToken));
        return command;
    }

    private static async Task<int> LoginAsync(
        string? organization,
        string? configPath,
        bool compact,
        ToolCommandNames names,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        if (services.TerminalInput.IsInputRedirected)
        {
            return await WriteErrorAsync(
                "authLogin",
                new SearchError(
                    "command",
                    null,
                    "interactiveTerminalRequired",
                    "auth login reads the token from an interactive terminal. Run it in a terminal; a token is never accepted as an argument, a file or an environment variable.",
                    false),
                ExitCodes.InvalidInputOrConfiguration,
                compact,
                services,
                cancellationToken);
        }

        LoginOrganization? target = null;
        return await RunAsync(
            "authLogin",
            async () =>
            {
                target = await ResolveLoginOrganizationAsync(organization, configPath, services, cancellationToken);
                return target.Url;
            },
            compact,
            services,
            organizationUrl => LoginAsync(target!, configPath, names, services, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// The organization to log in to, whether no configuration file exists yet, so login writes one, and
    /// what the person should know about the file. Without --organization it is the configured one, or,
    /// with no file, the one the person types. A file that can't be read is left alone: with
    /// --organization login goes on and says so, without it login fails as before.
    /// </summary>
    private static async Task<LoginOrganization> ResolveLoginOrganizationAsync(
        string? organization,
        string? configPath,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        bool given = !string.IsNullOrWhiteSpace(organization);
        AdoReadConfiguration? configuration = null;
        string? unreadable = null;
        try
        {
            configuration = await services.ConfigurationStore.LoadAsync(configPath, cancellationToken);
        }
        catch (ConfigurationException exception) when (exception.Code == "configurationNotFound")
        {
        }
        catch (ConfigurationException exception) when (given)
        {
            unreadable = $"The configuration file can't be read, so it was left unchanged: {exception.Message}";
        }

        if (!given && configuration is not null)
        {
            return new LoginOrganization(configuration.OrganizationUrl, CreatesConfiguration: false, Notice: null);
        }

        Uri url = OrganizationSelection.Parse(given ? organization! : services.TerminalInput.ReadLine("Organization URL (https://dev.azure.com/<name>): "));
        string? notice = configuration is not null && configuration.OrganizationUrl != url
            ? $"The configuration still uses {configuration.OrganizationUrl}; other commands use it unless they get --organization."
            : unreadable;
        return new LoginOrganization(url, CreatesConfiguration: configuration is null && unreadable is null, notice);
    }

    /// <param name="CreatesConfiguration">True when no configuration file exists, so login writes one.</param>
    private sealed record LoginOrganization(Uri Url, bool CreatesConfiguration, string? Notice);

    private static async Task<int> RunAsync<TView>(
        string kind,
        Func<Task<Uri>> resolveOrganization,
        bool compact,
        CommandServices services,
        Func<Uri, Task<TView>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            Uri organizationUrl = await resolveOrganization();
            TView view = await operation(organizationUrl);
            var envelope = new SearchEnvelope<TView>(
                "1.0",
                kind,
                "success",
                new OrganizationQuery(organizationUrl),
                services.TimeProvider.GetUtcNow(),
                [view],
                []);
            await services.JsonOutput.WriteAsync(envelope, compact, cancellationToken);
            return ExitCodes.Success;
        }
        catch (ConfigurationException exception)
        {
            return await WriteErrorAsync(
                kind,
                new SearchError("configuration", null, exception.Code, exception.Message, false),
                ExitCodes.InvalidInputOrConfiguration,
                compact,
                services,
                cancellationToken);
        }
        catch (CredentialException exception)
        {
            return await WriteErrorAsync(
                kind,
                new SearchError("authentication", null, exception.Code, exception.Message, false),
                ExitCodes.Error,
                compact,
                services,
                cancellationToken);
        }
        catch (TokenOwnerException exception)
        {
            return await WriteErrorAsync(
                kind,
                new SearchError("azureDevOps", null, exception.Code, exception.Message, exception.Transient),
                ExitCodes.Error,
                compact,
                services,
                cancellationToken);
        }
    }

    private static async Task<LoginView> LoginAsync(
        LoginOrganization target,
        string? configPath,
        ToolCommandNames names,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        (LoginView view, string token) = await StoreTokenAsync(target.Url, names, services, cancellationToken);
        view = view.WithNotice(target.Notice);
        return target.CreatesConfiguration
            ? await WriteConfigurationAsync(view, target.Url, token, configPath, names, services, cancellationToken)
            : view;
    }

    private static async Task<(LoginView View, string Token)> StoreTokenAsync(
        Uri organizationUrl,
        ToolCommandNames names,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        string account = CredentialAccount.For(organizationUrl);
        string token = services.TerminalInput.ReadMaskedLine($"Personal access token for {account}: ").Trim();
        if (token.Length == 0)
        {
            throw new ConfigurationException("tokenRequired", "No token was entered, so nothing was stored.");
        }

        string actingAs;
        try
        {
            actingAs = await services.TokenOwners.FindDisplayNameAsync(organizationUrl, token, cancellationToken);
        }
        catch (TokenOwnerException exception)
        {
            throw new TokenOwnerException(exception.Code, $"{Explain(exception)} Nothing was stored.", exception.Transient, exception);
        }

        string? stored = services.CredentialVault.Read(account);
        bool? replacedStoredToken = !string.IsNullOrEmpty(stored) && stored != token ? true : null;
        services.CredentialVault.Write(account, token);
        bool? legacyWriteTokenRemoved = RemoveLegacyWriteToken(organizationUrl, services);
        if (services.ToolKind == ToolKind.Write)
        {
            return (new LoginView(services.CredentialVault.Kind, TokenStored: true, actingAs, PrivacyConfigured: null, Notice: null, replacedStoredToken, legacyWriteTokenRemoved), token);
        }

        bool privacyConfigured;
        try
        {
            privacyConfigured = EnsurePrivacyLevel(organizationUrl, services);
        }
        catch (CredentialException exception)
        {
            throw new CredentialException(
                exception.Code,
                $"The token was stored and every Ado-Tools tool now uses it, but the privacy level could not be checked or saved. {exception.Message}");
        }

        return (new LoginView(
            services.CredentialVault.Kind,
            TokenStored: true,
            actingAs,
            PrivacyConfigured: privacyConfigured,
            Notice: privacyConfigured
                ? null
                : $"No privacy level was set, so content stays withheld until '{names.Invocation("privacy set <minimal|standard|full>")}' is run in an interactive terminal.",
            replacedStoredToken,
            legacyWriteTokenRemoved), token);
    }

    /// <summary>Offers a default project and team, then writes the configuration. Defaults that can't be listed are left unset, and the notice says how to set them.</summary>
    private static async Task<LoginView> WriteConfigurationAsync(
        LoginView view,
        Uri organizationUrl,
        string token,
        string? configPath,
        ToolCommandNames names,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        Defaults defaults = await ChooseDefaultsAsync(organizationUrl, token, services, cancellationToken);
        try
        {
            await services.ConfigurationStore.SaveAsync(
                configPath,
                AdoReadConfiguration.Create(organizationUrl, defaultProject: defaults.Project, defaultTeam: defaults.Team),
                overwrite: false,
                cancellationToken);
        }
        catch (ConfigurationException exception) when (exception.Code == "configurationExists")
        {
            return view.WithNotice("A configuration file was created while you logged in, so it was kept and nothing was written.");
        }
        catch (ConfigurationException exception)
        {
            throw new ConfigurationException(
                exception.Code,
                $"The token was stored and every Ado-Tools tool now uses it, but the configuration could not be written: {exception.Message}",
                exception);
        }

        return (view with { ConfigurationCreated = true, DefaultProject = defaults.Project, DefaultTeam = defaults.Team })
            .WithNotice(defaults.Project is null
                ? $"No default project was set{Because(defaults.Problem)}. Set one with '{names.Invocation("config set --project <name>")}'."
                : null)
            .WithNotice(defaults.Project is not null && defaults.Team is null && defaults.TeamExpected
                ? $"No default team was set{Because(defaults.Problem)}. Set one with '{names.Invocation("config set --team <name>")}'."
                : null);
    }

    private static string Because(string? problem) => problem is null ? "" : $": {problem}";

    /// <param name="TeamExpected">True when the project has teams of yours, so a missing team is worth a notice.</param>
    /// <param name="Problem">Why a default could not be offered.</param>
    private sealed record Defaults(string? Project, string? Team, bool TeamExpected, string? Problem);

    private static async Task<Defaults> ChooseDefaultsAsync(
        Uri organizationUrl,
        string token,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        await using IAdoSession session = services.SessionFactory.Create(organizationUrl, token);
        IReadOnlyList<AdoProject> projects;
        try
        {
            projects = await WithinRequestTimeoutAsync(session.Projects.GetAllAsync, cancellationToken);
        }
        catch (ProjectCatalogException exception)
        {
            return new Defaults(null, null, TeamExpected: false, exception.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Defaults(null, null, TeamExpected: false, NoAnswerInTime);
        }

        string? project = Choose("Default project for the sprint and wiki commands", [.. projects.Select(item => item.Name)], services);
        if (project is null)
        {
            return new Defaults(null, null, TeamExpected: false, Problem: null);
        }

        IReadOnlyList<AdoTeam> teams;
        try
        {
            teams = await WithinRequestTimeoutAsync(token => session.Teams.GetTeamsAsync(project, mine: true, token), cancellationToken);
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception) && !cancellationToken.IsCancellationRequested)
        {
            return new Defaults(
                project,
                null,
                TeamExpected: true,
                exception is OperationCanceledException ? NoAnswerInTime : AdoReadExceptionTranslator.ProjectFailure(exception).Message);
        }

        string? team = teams.Count == 1
            ? teams[0].Name
            : Choose("Default team for the sprint commands", [.. teams.Select(item => item.Name)], services);
        return new Defaults(project, team, TeamExpected: teams.Count > 0, Problem: null);
    }

    private const string NoAnswerInTime = "Azure DevOps didn't answer in time";

    /// <summary>One request for the defaults, bounded like every other request; the person's answers in between are not.</summary>
    private static async Task<T> WithinRequestTimeoutAsync<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(AdoReadConfiguration.DefaultRequestTimeoutSeconds));
        return await request(timeout.Token);
    }

    private const int MostChoicesListed = 50;

    /// <summary>
    /// One of <paramref name="choices"/>, by its number in the printed list or by name in any case; null for
    /// an empty answer, one that names none, or when there is nothing to choose. A long list is not printed,
    /// so it is chosen from by name only.
    /// </summary>
    private static string? Choose(string title, IReadOnlyList<string> choices, CommandServices services)
    {
        if (choices.Count == 0)
        {
            return null;
        }

        bool listed = choices.Count <= MostChoicesListed;
        string prompt = listed
            ? $"{title}:\n{string.Concat(choices.Select((choice, index) => $"  {index + 1} {choice}\n"))}Number or name (empty for none): "
            : $"{title}, by name (empty for none): ";
        string answer = services.TerminalInput.ReadLine(prompt).Trim();
        return listed && int.TryParse(answer, out int number) && number >= 1 && number <= choices.Count
            ? choices[number - 1]
            : choices.FirstOrDefault(choice => string.Equals(choice, answer, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when a token from the separate write account of earlier prereleases was removed, otherwise null.</summary>
    private static bool? RemoveLegacyWriteToken(Uri organizationUrl, CommandServices services) =>
        services.CredentialVault.Remove(CredentialAccount.ForLegacyWriteToken(organizationUrl)) ? true : null;

    /// <summary>Asks for a level when the organization has none. An empty or invalid answer stores nothing.</summary>
    private static bool EnsurePrivacyLevel(Uri organizationUrl, CommandServices services)
    {
        if (FindPolicy(organizationUrl, services) is not null)
        {
            return true;
        }

        PrivacyLevel? level = ParseLevelChoice(services.TerminalInput.ReadLine(PrivacyLevelPrompt));
        if (level is null)
        {
            return false;
        }

        services.PrivacyPolicies.Save(organizationUrl, StoredPrivacyPolicy.CreateNew(new PrivacyPolicy(level.Value)));
        return true;
    }

    /// <summary>An unreadable stored policy counts as none, so the person is asked again and the new answer replaces it.</summary>
    private static StoredPrivacyPolicy? FindPolicy(Uri organizationUrl, CommandServices services)
    {
        try
        {
            return services.PrivacyPolicies.Find(organizationUrl);
        }
        catch (PrivacyException)
        {
            return null;
        }
    }

    private static PrivacyLevel? ParseLevelChoice(string answer) => answer.Trim() switch
    {
        "1" => PrivacyLevel.Minimal,
        "2" => PrivacyLevel.Standard,
        "3" => PrivacyLevel.Full,
        _ => null
    };

    /// <summary>A failure keeps its code; its message says that a token is stored and, when it was rejected, how to replace it.</summary>
    private static async Task<TokenStateView> ReadTokenStateAsync(
        Uri organizationUrl,
        ToolCommandNames names,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        string? token = services.CredentialVault.Read(CredentialAccount.For(organizationUrl));
        if (string.IsNullOrEmpty(token))
        {
            return new TokenStateView(services.CredentialVault.Kind, TokenStored: false, ActingAs: null);
        }

        try
        {
            string actingAs = await services.TokenOwners.FindDisplayNameAsync(organizationUrl, token, cancellationToken);
            return new TokenStateView(services.CredentialVault.Kind, TokenStored: true, actingAs);
        }
        catch (TokenOwnerException exception)
        {
            string message = exception.Code == "unauthorized"
                ? $"A token is stored, but {TokenScopeHint.RejectedOnConnecting(names.Invocation("auth login"))}"
                : $"A token is stored, but it could not be checked: {exception.Message}";
            throw new TokenOwnerException(exception.Code, message, exception.Transient, exception);
        }
    }

    private static string Explain(TokenOwnerException exception) =>
        exception.Code == "unauthorized"
            ? TokenScopeHint.Rejected
            : exception.Message;

    private static TokenRemovalView RemoveToken(Uri organizationUrl, CommandServices services) =>
        new(
            services.CredentialVault.Kind,
            TokenRemoved: services.CredentialVault.Remove(CredentialAccount.For(organizationUrl)),
            RemoveLegacyWriteToken(organizationUrl, services));

    private static async Task<int> WriteErrorAsync(
        string kind,
        SearchError error,
        int exitCode,
        bool compact,
        CommandServices services,
        CancellationToken cancellationToken)
    {
        SearchEnvelope<object> envelope = SearchEnvelopeFactory.Error(kind, [error], services.TimeProvider.GetUtcNow());
        await services.JsonOutput.WriteAsync(envelope, compact, cancellationToken);
        return exitCode;
    }

    private static Option<string?> CreateOrganizationOption() => new("--organization")
    {
        Description = "Azure DevOps organization URL. Defaults to the organization in the configuration."
    };

    private sealed record OrganizationQuery(Uri OrganizationUrl);

    private sealed record TokenStateView(
        string Vault,
        bool TokenStored,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActingAs);

    private sealed record LoginView(
        string Vault,
        bool TokenStored,
        string ActingAs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PrivacyConfigured,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Notice,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ReplacedStoredToken,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? LegacyWriteTokenRemoved)
    {
        /// <summary>True when login wrote the configuration file, which it does only when there was none.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ConfigurationCreated { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DefaultProject { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DefaultTeam { get; init; }

        /// <summary>This view with <paramref name="notice"/> added after any notice it has.</summary>
        public LoginView WithNotice(string? notice) =>
            notice is null ? this : this with { Notice = Notice is null ? notice : $"{Notice} {notice}" };
    }

    private sealed record TokenRemovalView(
        string Vault,
        bool TokenRemoved,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? LegacyWriteTokenRemoved);
}
