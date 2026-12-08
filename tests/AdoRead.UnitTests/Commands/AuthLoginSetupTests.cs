using System.Text.Json;
using AdoRead.AzureDevOps;
using AdoRead.Commands;
using AdoRead.Configuration;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoRead.UnitTests.Credentials;
using AdoRead.UnitTests.Terminal;

namespace AdoRead.UnitTests.Commands;

/// <summary>
/// With no configuration yet, login is the whole setup: it takes the organization from --organization or
/// asks for it, stores the token and privacy level, offers a default project and team, and writes the
/// configuration, but only once Azure DevOps accepted the token. An existing configuration is never changed.
/// </summary>
public sealed class AuthLoginSetupTests
{
    private const string Token = "fabricated-token-value-1234";
    private const string OrganizationText = "https://dev.azure.com/fabricated";

    private static readonly Uri Organization = new("https://dev.azure.com/fabricated/");

    private readonly MemoryCredentialVault _vault = new();
    private readonly MemoryStore _store = new();
    private readonly FakeTokenOwners _owners = new();
    private readonly FakeSessionFactory _sessions = new();
    private readonly StringWriter _output = new();

    [Fact]
    public async Task WithoutConfiguration_AsksForTheOrganizationAndWritesTheWholeSetup()
    {
        _sessions.Projects = [Project("Alpha"), Project("Beta")];
        _sessions.Teams["Beta"] = [Team("Beta Core"), Team("Beta Web")];
        var terminal = new ScriptedTerminalInput(isInputRedirected: false, answer: Token, OrganizationText, "2", "2", "2");

        int exitCode = await Login(terminal);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(Token, _vault.Read(CredentialAccount.For(Organization)));
        AdoReadConfiguration saved = Assert.IsType<AdoReadConfiguration>(_store.Saved);
        Assert.Equal(Organization, saved.OrganizationUrl);
        Assert.Equal("Beta", saved.DefaultProject);
        Assert.Equal("Beta Web", saved.DefaultTeam);
        Assert.Contains("Organization URL", terminal.LinePrompts[0], StringComparison.Ordinal);
        Assert.Contains("2 Beta", terminal.LinePrompts[2], StringComparison.Ordinal);
        Assert.Contains("2 Beta Web", terminal.LinePrompts[3], StringComparison.Ordinal);
        Assert.Equal([Token], _sessions.Tokens);
        JsonElement result = Result();
        Assert.True(result.GetProperty("configurationCreated").GetBoolean());
        Assert.Equal("Beta", result.GetProperty("defaultProject").GetString());
        Assert.Equal("Beta Web", result.GetProperty("defaultTeam").GetString());
    }

    [Fact]
    public async Task WithoutConfiguration_TheOrganizationOptionIsUsedAndAProjectCanBeSkipped()
    {
        _sessions.Projects = [Project("Alpha")];
        var terminal = new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1", "");

        int exitCode = await Login(terminal, "--organization", OrganizationText);

        Assert.Equal(ExitCodes.Success, exitCode);
        AdoReadConfiguration saved = Assert.IsType<AdoReadConfiguration>(_store.Saved);
        Assert.Equal(Organization, saved.OrganizationUrl);
        Assert.Null(saved.DefaultProject);
        Assert.Null(saved.DefaultTeam);
        Assert.DoesNotContain(terminal.LinePrompts, prompt => prompt.Contains("Organization URL", StringComparison.Ordinal));
        Assert.Equal(2, terminal.LinePrompts.Count);
    }

    [Fact]
    public async Task AProjectCanBeNamedInsteadOfNumbered_AndYourOnlyTeamIsTakenWithoutAsking()
    {
        _sessions.Projects = [Project("Alpha"), Project("Beta")];
        _sessions.Teams["Beta"] = [Team("Beta Core")];
        var terminal = new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1", " beta ");

        await Login(terminal, "--organization", OrganizationText);

        AdoReadConfiguration saved = Assert.IsType<AdoReadConfiguration>(_store.Saved);
        Assert.Equal("Beta", saved.DefaultProject);
        Assert.Equal("Beta Core", saved.DefaultTeam);
        Assert.Equal(2, terminal.LinePrompts.Count);
    }

    [Fact]
    public async Task AnAnswerThatNamesNoProject_SetsNone()
    {
        _sessions.Projects = [Project("Alpha")];

        await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1", "7"), "--organization", OrganizationText);

        Assert.Null(Assert.IsType<AdoReadConfiguration>(_store.Saved).DefaultProject);
        Assert.Contains("config set", Result().GetProperty("notice").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenProjectsCanNotBeListed_TheConfigurationIsStillWrittenAndTheResultSaysHowToSetOne()
    {
        _sessions.ProjectFailure = new ProjectCatalogException("unauthorized", "The token can't read projects.", transient: false);

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1"), "--organization", OrganizationText);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(Organization, Assert.IsType<AdoReadConfiguration>(_store.Saved).OrganizationUrl);
        string notice = Result().GetProperty("notice").GetString()!;
        Assert.Contains("can't read projects", notice, StringComparison.Ordinal);
        Assert.Contains("config set --project", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedToken_WritesNoConfiguration()
    {
        _owners.Failure = new TokenOwnerException("unauthorized", "Rejected.", transient: false);

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, OrganizationText));

        Assert.NotEqual(ExitCodes.Success, exitCode);
        Assert.Null(_store.Saved);
        Assert.Null(_vault.Read(CredentialAccount.For(Organization)));
    }

    [Fact]
    public async Task AnInvalidOrganizationAnswer_StoresNothing()
    {
        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "fabricated"));

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("invalidOrganizationUrl", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_store.Saved);
        Assert.Empty(_owners.CheckedTokens);
    }

    [Fact]
    public async Task AnExistingConfiguration_IsNeverChangedAndNoDefaultsAreOffered()
    {
        _store.Existing = AdoReadConfiguration.Create(Organization, defaultProject: "Kept");
        var terminal = new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1");

        int exitCode = await Login(terminal, "--organization", "https://dev.azure.com/second");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Null(_store.Saved);
        Assert.Single(terminal.LinePrompts);
        Assert.False(Result().TryGetProperty("configurationCreated", out _));
        Assert.Empty(_sessions.Tokens);
    }

    [Fact]
    public async Task ATeamLookupFailure_LeavesTheTeamUnsetAndSaysHowToSetOne()
    {
        _sessions.Projects = [Project("Alpha")];
        _sessions.TeamFailure = new HttpRequestException("Teams unavailable.");

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1", "1"), "--organization", OrganizationText);

        Assert.Equal(ExitCodes.Success, exitCode);
        AdoReadConfiguration saved = Assert.IsType<AdoReadConfiguration>(_store.Saved);
        Assert.Equal("Alpha", saved.DefaultProject);
        Assert.Null(saved.DefaultTeam);
        Assert.Contains("config set --team", Result().GetProperty("notice").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnansweredTeamQuestion_SaysHowToSetOne()
    {
        _sessions.Projects = [Project("Alpha")];
        _sessions.Teams["Alpha"] = [Team("Core"), Team("Web")];

        await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1", "1", ""), "--organization", OrganizationText);

        Assert.Null(Assert.IsType<AdoReadConfiguration>(_store.Saved).DefaultTeam);
        Assert.Contains("config set --team", Result().GetProperty("notice").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConfigurationCreatedWhileLoggingIn_IsKeptAndTheResultSaysSo()
    {
        _store.SaveFailure = new ConfigurationException("configurationExists", "Configuration already exists. Use --force to replace it.");

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1"), "--organization", OrganizationText);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(Token, _vault.Read(CredentialAccount.For(Organization)));
        JsonElement result = Result();
        Assert.False(result.TryGetProperty("configurationCreated", out _));
        string notice = result.GetProperty("notice").GetString()!;
        Assert.Contains("kept", notice, StringComparison.Ordinal);
        Assert.DoesNotContain("--force", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConfigurationThatCanNotBeWritten_SaysTheTokenWasStored()
    {
        _store.SaveFailure = new ConfigurationException("configurationWriteFailed", "Disk full.");

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1"), "--organization", OrganizationText);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        JsonElement error = Envelope().GetProperty("errors")[0];
        Assert.Equal("configurationWriteFailed", error.GetProperty("code").GetString());
        Assert.Contains("token was stored", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("Disk full.", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnreadableConfiguration_IsLeftAloneAndTheResultSaysSo()
    {
        _store.LoadFailure = new ConfigurationException("invalidConfiguration", "The configuration file is not valid JSON.");

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1"), "--organization", OrganizationText);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Null(_store.Saved);
        Assert.Contains("not valid JSON", Result().GetProperty("notice").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoggingInToAnotherOrganization_SaysWhichOneTheConfigurationStillUses()
    {
        _store.Existing = AdoReadConfiguration.Create(Organization);

        await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1"), "--organization", "https://dev.azure.com/second");

        Assert.Contains(Organization.ToString(), Result().GetProperty("notice").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongListIsChosenFromByNameOnly_SoANumericNameIsNotReadAsAPosition()
    {
        _sessions.Projects = [Project("2"), .. Enumerable.Range(0, 50).Select(index => Project($"Project {index:00}"))];

        await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1", "2"), "--organization", OrganizationText);

        Assert.Equal("2", Assert.IsType<AdoReadConfiguration>(_store.Saved).DefaultProject);
    }

    [Fact]
    public async Task StoppingLoginDuringTheTeamLookup_WritesNoConfiguration()
    {
        using var stop = new CancellationTokenSource();
        _sessions.Projects = [Project("Alpha")];
        _sessions.TeamFailure = new TaskCanceledException();
        _sessions.BeforeTeams = stop.Cancel;

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1", "1"), stop.Token, "--organization", OrganizationText);

        Assert.Equal(ExitCodes.Cancelled, exitCode);
        Assert.Null(_store.Saved);
    }

    [Fact]
    public async Task AProjectListThatTimesOut_LeavesTheProjectUnsetAndSaysSo()
    {
        _sessions.ProjectsTimeOut = true;

        int exitCode = await Login(new ScriptedTerminalInput(isInputRedirected: false, answer: Token, "1"), "--organization", OrganizationText);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Null(Assert.IsType<AdoReadConfiguration>(_store.Saved).DefaultProject);
        Assert.Contains("in time", Result().GetProperty("notice").GetString(), StringComparison.Ordinal);
    }

    private Task<int> Login(ScriptedTerminalInput terminal, params string[] options) =>
        Login(terminal, CancellationToken.None, options);

    private Task<int> Login(ScriptedTerminalInput terminal, CancellationToken cancellationToken, params string[] options) =>
        new ToolComposition(
                _store,
                new JsonOutput(_output),
                TimeProvider.System,
                patProvider: null,
                sessionFactory: _sessions,
                credentialVault: _vault,
                terminalInput: terminal,
                tokenOwners: _owners)
            .CreateUmbrella("ado-read", [])
            .InvokeAsync(["auth", "login", .. options, "--compact"], cancellationToken);

    private JsonElement Envelope() => JsonDocument.Parse(_output.ToString()).RootElement;

    private JsonElement Result() => Envelope().GetProperty("results")[0];

    private static AdoProject Project(string name) => new(Guid.NewGuid(), name, null);

    private static AdoTeam Team(string name) => new(Guid.NewGuid(), name, null);

    /// <summary>No configuration until one is saved, unless <see cref="Existing"/> is set.</summary>
    private sealed class MemoryStore : IConfigurationStore
    {
        public AdoReadConfiguration? Existing { get; set; }

        public AdoReadConfiguration? Saved { get; private set; }

        public ConfigurationException? LoadFailure { get; set; }

        public ConfigurationException? SaveFailure { get; set; }

        public string DefaultPath => "memory/config.json";

        public Task<AdoReadConfiguration> LoadAsync(string? overridePath, CancellationToken cancellationToken) =>
            LoadFailure is { } failure ? throw failure
            : Existing is { } configuration ? Task.FromResult(configuration)
            : throw new ConfigurationException("configurationNotFound", "Configuration was not found.");

        public Task SaveAsync(string? overridePath, AdoReadConfiguration configuration, bool overwrite, CancellationToken cancellationToken)
        {
            Assert.False(overwrite);
            if (SaveFailure is { } failure)
            {
                throw failure;
            }

            Saved = configuration;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSessionFactory : IAdoSessionFactory
    {
        public IReadOnlyList<AdoProject> Projects { get; set; } = [];

        public Dictionary<string, IReadOnlyList<AdoTeam>> Teams { get; } = [];

        public ProjectCatalogException? ProjectFailure { get; set; }

        public Exception? TeamFailure { get; set; }

        public Action? BeforeTeams { get; set; }

        /// <summary>The project list ends as a request whose own timeout ran out.</summary>
        public bool ProjectsTimeOut { get; set; }

        public List<string> Tokens { get; } = [];

        public IAdoSession Create(Uri organizationUrl, string pat)
        {
            Tokens.Add(pat);
            return new Session(this);
        }

        private sealed class Session(FakeSessionFactory factory) : IAdoSession, IProjectCatalog, ITeamClient
        {
            public IProjectCatalog Projects => this;

            public ITeamClient Teams => this;

            public IPullRequestSource PullRequests => throw new NotSupportedException();

            public IWorkItemSource WorkItems => throw new NotSupportedException();

            public ISprintSource Sprints => throw new NotSupportedException();

            public Task<IReadOnlyList<AdoProject>> GetAllAsync(CancellationToken cancellationToken) =>
                factory.ProjectsTimeOut ? throw new OperationCanceledException()
                : factory.ProjectFailure is { } failure ? throw failure
                : Task.FromResult(factory.Projects);

            public Task<IReadOnlyList<AdoTeam>> GetTeamsAsync(string project, bool mine, CancellationToken cancellationToken)
            {
                Assert.True(mine);
                factory.BeforeTeams?.Invoke();
                if (factory.TeamFailure is { } failure)
                {
                    throw failure;
                }

                return Task.FromResult(factory.Teams.TryGetValue(project, out IReadOnlyList<AdoTeam>? teams) ? teams : []);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
