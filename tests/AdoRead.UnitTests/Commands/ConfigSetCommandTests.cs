using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Configuration;
using AdoRead.Output;

namespace AdoRead.UnitTests.Commands;

/// <summary><c>config set</c> changes the default project or team and keeps everything else in the file.</summary>
public sealed class ConfigSetCommandTests
{
    private static readonly Uri Organization = new("https://dev.azure.com/fabricated/");

    private readonly Store _store = new();
    private readonly StringWriter _output = new();

    [Fact]
    public async Task SetsTheProjectAndKeepsTheRest()
    {
        _store.Existing = AdoReadConfiguration.Create(Organization, 45, 2, "Old", "Core");

        int exitCode = await Run("config", "set", "--project", "old");

        Assert.Equal(ExitCodes.Success, exitCode);
        AdoReadConfiguration saved = Assert.IsType<AdoReadConfiguration>(_store.Saved);
        Assert.Equal(Organization, saved.OrganizationUrl);
        Assert.Equal(TimeSpan.FromSeconds(45), saved.RequestTimeout);
        Assert.Equal(2, saved.MaxParallelProjects);
        Assert.Equal("old", saved.DefaultProject);
        Assert.Equal("Core", saved.DefaultTeam);
        Assert.True(_store.Overwrote);
        JsonElement result = JsonDocument.Parse(_output.ToString()).RootElement.GetProperty("results")[0];
        Assert.Equal("old", result.GetProperty("defaultProject").GetString());
    }

    [Fact]
    public async Task AnotherProject_ClearsTheTeamOfTheOldOne_UnlessATeamIsGiven()
    {
        _store.Existing = AdoReadConfiguration.Create(Organization, defaultProject: "Old", defaultTeam: "Core");

        await Run("config", "set", "--project", "Other");

        Assert.Null(Assert.IsType<AdoReadConfiguration>(_store.Saved).DefaultTeam);
    }

    [Fact]
    public async Task SetsBoth_AndAnEmptyValueClearsOne()
    {
        _store.Existing = AdoReadConfiguration.Create(Organization, defaultProject: "Old", defaultTeam: "Core");

        await Run("config", "set", "--project", "Next", "--team", "");

        AdoReadConfiguration saved = Assert.IsType<AdoReadConfiguration>(_store.Saved);
        Assert.Equal("Next", saved.DefaultProject);
        Assert.Null(saved.DefaultTeam);
    }

    [Fact]
    public async Task WithoutAValueToSet_ChangesNothing()
    {
        _store.Existing = AdoReadConfiguration.Create(Organization);

        int exitCode = await Run("config", "set");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("nothingToSet", Error());
        Assert.Null(_store.Saved);
    }

    [Fact]
    public async Task WithoutAConfiguration_SaysHowToCreateOne()
    {
        int exitCode = await Run("config", "set", "--project", "New");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("configurationNotFound", Error());
        Assert.Null(_store.Saved);
    }

    private string? Error() =>
        JsonDocument.Parse(_output.ToString()).RootElement.GetProperty("errors")[0].GetProperty("code").GetString();

    private Task<int> Run(params string[] args) =>
        new ToolComposition(_store, new JsonOutput(_output), TimeProvider.System)
            .CreateUmbrella("ado-read", [])
            .InvokeAsync([.. args, "--compact"], CancellationToken.None);

    private sealed class Store : IConfigurationStore
    {
        public AdoReadConfiguration? Existing { get; set; }

        public AdoReadConfiguration? Saved { get; private set; }

        public bool Overwrote { get; private set; }

        public string DefaultPath => "memory/config.json";

        public Task<AdoReadConfiguration> LoadAsync(string? overridePath, CancellationToken cancellationToken) =>
            Existing is { } configuration
                ? Task.FromResult(configuration)
                : throw new ConfigurationException("configurationNotFound", "Configuration was not found.");

        public Task SaveAsync(string? overridePath, AdoReadConfiguration configuration, bool overwrite, CancellationToken cancellationToken)
        {
            Saved = configuration;
            Overwrote = overwrite;
            return Task.CompletedTask;
        }
    }
}
