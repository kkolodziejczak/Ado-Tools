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

    [Fact]
    public async Task PipelineList_AndRunList_NameTheScopesWhenTheTokenIsRefused()
    {
        var catalog = new FakeCatalog { Failure = new Microsoft.VisualStudio.Services.WebApi.VssServiceResponseException(System.Net.HttpStatusCode.Unauthorized, "No.", null) };

        (int listed, JsonElement list) = await RunAsync(catalog, "pipeline", "list", "--project", "Payments");
        (int ran, JsonElement runs) = await RunAsync(catalog, "pipeline", "run", "list", "--pipeline", "CI", "--project", "Payments");

        Assert.Equal((ExitCodes.Error, ExitCodes.Error), (listed, ran));
        foreach (JsonElement root in new[] { list, runs })
        {
            JsonElement error = root.GetProperty("errors")[0];
            Assert.Equal("unauthorized", error.GetProperty("code").GetString());
            Assert.Contains("Build (Read)", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PipelineList_AndRunList_TakeOnlyThePipelineNamedExactly()
    {
        var catalog = new FakeCatalog();

        (int listed, _) = await RunAsync(catalog, "pipeline", "list", "--name", "C*", "--project", "Payments");
        (int ran, JsonElement runs) = await RunAsync(catalog, "pipeline", "run", "list", "--pipeline", "C*", "--project", "Payments");

        Assert.Equal((ExitCodes.NotFound, ExitCodes.NotFound), (listed, ran));
        Assert.Equal("pipelineNotFound", runs.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(catalog.RunQueries);
    }

    [Theory]
    [InlineData("pipelineRequired")]
    [InlineData("pipelineRequired", "--pipeline", "\\")]
    [InlineData("conflictingOptions", "--pr", "1", "--pipeline", "CI")]
    public async Task RunList_NeedsEitherAPullRequestOrAPipeline(string code, params string[] options)
    {
        (int exitCode, JsonElement root) = await RunAsync(new FakeCatalog(), ["pipeline", "run", "list", .. options]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, root.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task EnvironmentList_ShowsEachEnvironmentWithItsNewestDeployment()
    {
        (int exitCode, JsonElement root) = await RunAsync(new FakeCatalog(), "pipeline", "environment", "list", "--project", "Payments");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pipelineEnvironmentList", root.GetProperty("kind").GetString());
        JsonElement[] environments = [.. root.GetProperty("results").EnumerateArray()];
        Assert.Equal(["dev", "test"], environments.Select(environment => environment.GetProperty("name").GetString()));
        JsonElement latest = environments[1].GetProperty("latestDeployment");
        Assert.Equal(9002, latest.GetProperty("runId").GetInt32());
        Assert.Equal("Deploy_Test", latest.GetProperty("stage").GetString());
        Assert.Equal("refs/heads/main", latest.GetProperty("branch").GetString());
        Assert.Equal(JsonValueKind.Null, environments[0].GetProperty("latestDeployment").ValueKind);
    }

    [Fact]
    public async Task EnvironmentShow_ReturnsItsNewestDeployments()
    {
        var catalog = new FakeCatalog();

        (int exitCode, JsonElement root) = await RunAsync(catalog, "pipeline", "environment", "show", "TEST", "--top", "3", "--project", "Payments");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pipelineEnvironment", root.GetProperty("kind").GetString());
        Assert.Equal(("TEST", 3), catalog.EnvironmentQueries.Single());
        Assert.Equal(9002, root.GetProperty("results")[0].GetProperty("deployments")[0].GetProperty("runId").GetInt32());
    }

    [Fact]
    public async Task EnvironmentShow_SaysSoWhenTheProjectHasNoSuchEnvironment()
    {
        (int exitCode, JsonElement root) = await RunAsync(new FakeCatalog(), "pipeline", "environment", "show", "prod", "--project", "Payments");

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("environmentNotFound", root.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task EnvironmentList_NamesTheScopesWhenTheTokenIsRefused()
    {
        var catalog = new FakeCatalog { Failure = new Microsoft.VisualStudio.Services.WebApi.VssServiceResponseException(System.Net.HttpStatusCode.Unauthorized, "No.", null) };

        (int exitCode, JsonElement root) = await RunAsync(catalog, "pipeline", "environment", "list", "--project", "Payments");

        Assert.Equal(ExitCodes.Error, exitCode);
        JsonElement error = root.GetProperty("errors")[0];
        Assert.Equal("unauthorized", error.GetProperty("code").GetString());
        Assert.Contains("Environment (Read & manage)", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StageList_ApproverMeListsTheStagesThatWaitForYou()
    {
        var catalog = new FakeCatalog();

        (int exitCode, JsonElement root) = await RunAsync(catalog, "pipeline", "stage", "list", "--approver", "me", "--project", "Payments");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pipelineStageList", root.GetProperty("kind").GetString());
        Assert.Equal([Owner], catalog.Approvers);
        JsonElement stage = root.GetProperty("results")[0];
        Assert.Equal(9002, stage.GetProperty("runId").GetInt32());
        Assert.Equal("Deploy to test", stage.GetProperty("stage").GetString());
    }

    [Theory]
    [InlineData("approverRequired")]
    [InlineData("invalidApprover", "--approver", "ana@example.com")]
    public async Task StageList_NeedsApproverMe(string code, params string[] options)
    {
        (int exitCode, JsonElement root) = await RunAsync(new FakeCatalog(), ["pipeline", "stage", "list", .. options]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, root.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly EnvironmentDeploymentEntry Deployed =
        new(77, 9002, "20261217.1", 31, "Web", "Deploy_Test", "Deploy", "succeeded", "refs/heads/main", "abc123", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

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

        public List<(string Environment, int Top)> EnvironmentQueries { get; } = [];

        public List<Guid> Approvers { get; } = [];

        public Exception? Failure { get; init; }

        public Task<IReadOnlyList<PipelineEnvironmentEntry>> GetEnvironmentsAsync(string project, CancellationToken cancellationToken) =>
            Failure is not null
                ? throw Failure
                : Task.FromResult<IReadOnlyList<PipelineEnvironmentEntry>>([new(3, "dev", project, null, null), new(4, "test", project, Deployed, null)]);

        public Task<PipelineEnvironmentDocument?> GetEnvironmentAsync(string project, string idOrName, int top, CancellationToken cancellationToken)
        {
            EnvironmentQueries.Add((idOrName, top));
            return Task.FromResult(string.Equals(idOrName, "test", StringComparison.OrdinalIgnoreCase) ? new PipelineEnvironmentDocument(4, "test", project, [Deployed], null) : null);
        }

        public Task<IReadOnlyList<PendingStageApprovalEntry>> GetApprovalsWaitingForAsync(string project, Guid person, CancellationToken cancellationToken)
        {
            Approvers.Add(person);
            return Task.FromResult<IReadOnlyList<PendingStageApprovalEntry>>([new(Guid.NewGuid(), 9002, "20261217.1", 31, "Web", "Deploy to test", "refs/heads/main", DateTimeOffset.UnixEpoch, null)]);
        }

        /// <summary>As Azure DevOps matches the name: a pattern, where a trailing * matches more than one name.</summary>
        public Task<IReadOnlyList<PipelineDocument>> GetPipelinesAsync(string project, string? name, CancellationToken cancellationToken) =>
            Failure is not null
                ? throw Failure
                : Task.FromResult<IReadOnlyList<PipelineDocument>>([.. _pipelines.Where(pipeline => name is null
                    || (name.EndsWith('*') ? pipeline.Name.StartsWith(name[..^1], StringComparison.OrdinalIgnoreCase) : pipeline.Name == name))]);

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

            public Task<Guid> GetTokenOwnerIdAsync(CancellationToken cancellationToken) => Task.FromResult(Owner);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
