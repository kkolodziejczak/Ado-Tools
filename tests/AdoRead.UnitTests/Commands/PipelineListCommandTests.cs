using System.Text.Json;
using AdoRead.AzureDevOps;
using AdoRead.Commands;
using AdoRead.Configuration;
using AdoRead.Output;

namespace AdoRead.UnitTests.Commands;

/// <summary><c>pipeline list</c> and <c>pipeline run list --pipeline</c>: a project's pipelines, and one pipeline's newest runs.</summary>
public sealed class PipelineListCommandTests
{
    [Fact]
    public async Task PipelineList_ReturnsTheProjectsPipelinesWithTheirFolders()
    {
        var catalog = new FakeCatalog();

        (int exitCode, JsonElement root) = await RunAsync(catalog, "pipeline", "list", "--project", "Payments");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pipelineList", root.GetProperty("kind").GetString());
        Assert.Equal([@"\:CI", @"\Deploy:Web", @"\Legacy:Web"], root.GetProperty("results").EnumerateArray().Select(pipeline => $"{pipeline.GetProperty("folder").GetString()}:{pipeline.GetProperty("name").GetString()}"));
    }

    [Fact]
    public async Task RunList_WithPipeline_ReturnsItsNewestRunsOnTheBranch()
    {
        var catalog = new FakeCatalog();

        (int exitCode, JsonElement root) = await RunAsync(catalog, "pipeline", "run", "list", "--pipeline", @"\Deploy\Web", "--branch", "main", "--top", "5", "--project", "Payments");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pipelineRunList", root.GetProperty("kind").GetString());
        Assert.Equal([(31, "refs/heads/main", 5)], catalog.RunQueries);
        JsonElement run = root.GetProperty("results")[0];
        Assert.Equal(9002, run.GetProperty("id").GetInt32());
        Assert.Equal("inProgress", run.GetProperty("status").GetString());
        Assert.Equal("manual", run.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task RunList_WithAPipelineNameTwoFoldersShare_IsRefused()
    {
        (int exitCode, JsonElement root) = await RunAsync(new FakeCatalog(), "pipeline", "run", "list", "--pipeline", "Web", "--project", "Payments");

        Assert.NotEqual(ExitCodes.Success, exitCode);
        Assert.Equal("pipelineAmbiguous", root.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("pipelineRequired")]
    [InlineData("conflictingOptions", "--pr", "1", "--pipeline", "CI")]
    public async Task RunList_NeedsEitherAPullRequestOrAPipeline(string code, params string[] options)
    {
        (int exitCode, JsonElement root) = await RunAsync(new FakeCatalog(), ["pipeline", "run", "list", .. options]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, root.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    private static async Task<(int ExitCode, JsonElement Root)> RunAsync(FakeCatalog catalog, params string[] args)
    {
        var writer = new StringWriter();
        CommandApplication application = TestTool.Umbrella(new Store(), new JsonOutput(writer), TimeProvider.System, new Pat(), new Factory(catalog));
        int exitCode = await application.InvokeAsync([.. args, "--compact"], CancellationToken.None);
        using JsonDocument document = JsonDocument.Parse(writer.ToString());
        return (exitCode, document.RootElement.Clone());
    }

    private sealed class FakeCatalog : IPipelineCatalog
    {
        private readonly PipelineDocument[] _pipelines =
        [
            new(30, "CI", @"\", "Payments", null),
            new(31, "Web", @"\Deploy", "Payments", null),
            new(32, "Web", @"\Legacy", "Payments", null)
        ];

        public List<(int PipelineId, string? Branch, int Top)> RunQueries { get; } = [];

        public Task<IReadOnlyList<PipelineDocument>> GetPipelinesAsync(string project, string? name, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PipelineDocument>>([.. _pipelines.Where(pipeline => name is null || pipeline.Name == name)]);

        public Task<IReadOnlyList<PipelineRunEntry>> GetRunsAsync(string project, int pipelineId, string? branch, int top, CancellationToken cancellationToken)
        {
            RunQueries.Add((pipelineId, branch, top));
            return Task.FromResult<IReadOnlyList<PipelineRunEntry>>(
                [new PipelineRunEntry(9002, "20261217.1", pipelineId, "Web", branch, "abc123", "inProgress", null, "manual", DateTimeOffset.UnixEpoch, null, null)]);
        }
    }

    private sealed class Store : IConfigurationStore
    {
        public string DefaultPath => "unused";

        public Task<AdoReadConfiguration> LoadAsync(string? overridePath, CancellationToken cancellationToken) =>
            Task.FromResult(AdoReadConfiguration.Create(new Uri("https://dev.azure.com/example")));

        public Task SaveAsync(string? overridePath, AdoReadConfiguration configuration, bool overwrite, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class Pat : IPatProvider
    {
        public string GetRequiredPat(Uri organizationUrl) => "test-pat";
    }

    private sealed class Factory(FakeCatalog catalog) : IAdoSessionFactory
    {
        public IAdoSession Create(Uri organizationUrl, string pat) => new Session(catalog);

        private sealed class Session(FakeCatalog catalog) : IAdoSession
        {
            public IProjectCatalog Projects => throw new NotSupportedException();

            public IPullRequestSource PullRequests => throw new NotSupportedException();

            public IWorkItemSource WorkItems => throw new NotSupportedException();

            public ISprintSource Sprints => throw new NotSupportedException();

            public ITeamClient Teams => throw new NotSupportedException();

            public IPipelineCatalog PipelineCatalog => catalog;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
