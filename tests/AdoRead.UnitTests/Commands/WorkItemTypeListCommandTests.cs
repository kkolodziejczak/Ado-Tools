using System.Text.Json;
using AdoRead.AzureDevOps;
using AdoRead.Commands;
using AdoRead.Configuration;
using AdoRead.Output;
using AdoRead.WorkItems;

namespace AdoRead.UnitTests.Commands;

/// <summary><c>work-item type list</c>, driven through the CLI as an agent calls it.</summary>
public sealed class WorkItemTypeListCommandTests
{
    private static readonly WorkItemTypeDocument Bug = new(
        "Bug",
        "Microsoft.VSTS.WorkItemTypes.Bug",
        "Describes a divergence between required and actual behavior.",
        IsDisabled: false,
        States: [new("New", "Proposed"), new("Active", "InProgress"), new("Closed", "Completed")],
        Fields:
        [
            new("System.Title", "Title", AlwaysRequired: true),
            new("Microsoft.VSTS.TCM.ReproSteps", "Repro Steps", AlwaysRequired: false)
        ],
        Transitions: new Dictionary<string, IReadOnlyList<string>> { ["New"] = ["Active", "Closed"] });

    private static readonly WorkItemTypeDocument Defect = new("Defect", "Custom.Defect", null, IsDisabled: false, [], [], new Dictionary<string, IReadOnlyList<string>>());

    [Fact]
    public async Task List_ReturnsTheProjectsTypesByNameWithoutTheirDefinitions()
    {
        var source = new FakeTypeSource { Types = [Defect, Bug] };

        (int exitCode, JsonElement root) = await RunAsync(source, "work-item", "type", "list", "--project", "Payments");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("Payments", source.Project);
        Assert.Equal("workItemTypeSearch", root.GetProperty("kind").GetString());
        Assert.Equal("Payments", root.GetProperty("query").GetProperty("project").GetString());
        JsonElement results = root.GetProperty("results");
        Assert.Equal(["Bug", "Defect"], results.EnumerateArray().Select(type => type.GetProperty("name").GetString()));
        Assert.Equal("Microsoft.VSTS.WorkItemTypes.Bug", results[0].GetProperty("referenceName").GetString());
        Assert.False(results[0].TryGetProperty("fields", out _));
        Assert.False(results[0].TryGetProperty("states", out _));
    }

    [Fact]
    public async Task List_FullAddsStatesFieldsAndTransitions()
    {
        var source = new FakeTypeSource { Types = [Bug] };

        (int exitCode, JsonElement root) = await RunAsync(source, "work-item", "type", "list", "--project", "Payments", "--full");

        Assert.Equal(ExitCodes.Success, exitCode);
        JsonElement bug = root.GetProperty("results")[0];
        Assert.Equal(["New", "Active", "Closed"], bug.GetProperty("states").EnumerateArray().Select(state => state.GetProperty("name").GetString()));
        JsonElement title = bug.GetProperty("fields")[0];
        Assert.Equal("System.Title", title.GetProperty("referenceName").GetString());
        Assert.True(title.GetProperty("alwaysRequired").GetBoolean());
        Assert.Equal(["Active", "Closed"], bug.GetProperty("transitions").GetProperty("New").EnumerateArray().Select(state => state.GetString()));
    }

    [Fact]
    public async Task List_UsesTheConfiguredProjectWhenNoneIsGiven()
    {
        var source = new FakeTypeSource { Types = [Bug] };

        (int exitCode, _) = await RunAsync(source, new ConfiguredStore("Configured"), "work-item", "type", "list");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("Configured", source.Project);
    }

    [Fact]
    public async Task List_AsksForAProjectWhenNoneIsGivenOrConfigured()
    {
        var source = new FakeTypeSource();

        (int exitCode, JsonElement root) = await RunAsync(source, "work-item", "type", "list");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("projectRequired", root.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(source.Project);
    }

    [Fact]
    public async Task List_ReportsAProjectAzureDevOpsDoesNotKnow()
    {
        var source = new FakeTypeSource { Failure = new WorkItemSourceException("notFound", "The Azure DevOps resource was not found.", transient: false) };

        (int exitCode, JsonElement root) = await RunAsync(source, "work-item", "type", "list", "--project", "Nope");

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("notFound", root.GetProperty("status").GetString());
        Assert.Equal("notFound", root.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    private static Task<(int ExitCode, JsonElement Root)> RunAsync(FakeTypeSource source, params string[] args) =>
        RunAsync(source, new ConfiguredStore(null), args);

    private static async Task<(int ExitCode, JsonElement Root)> RunAsync(FakeTypeSource source, IConfigurationStore store, params string[] args)
    {
        var writer = new StringWriter();
        CommandApplication application = TestTool.Umbrella(
            store,
            new JsonOutput(writer),
            TimeProvider.System,
            new FakePatProvider(),
            new FakeSessionFactory(source));
        int exitCode = await application.InvokeAsync([.. args, "--compact"], CancellationToken.None);
        using JsonDocument document = JsonDocument.Parse(writer.ToString());
        return (exitCode, document.RootElement.Clone());
    }

    private sealed class FakeTypeSource : IWorkItemSource
    {
        public IReadOnlyList<WorkItemTypeDocument> Types { get; init; } = [];

        public WorkItemSourceException? Failure { get; init; }

        public string? Project { get; private set; }

        public Task<IReadOnlyList<WorkItemTypeDocument>> GetTypesAsync(string project, CancellationToken cancellationToken)
        {
            Project = project;
            return Failure is null ? Task.FromResult(Types) : throw Failure;
        }

        public Task<SourceWorkItem?> GetAsync(int id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkItemCommentDocument>> GetAllCommentsAsync(string project, int id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Stream> GetAttachmentContentAsync(string project, Guid attachmentId, string fileName, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ConfiguredStore(string? project) : IConfigurationStore
    {
        public string DefaultPath => "unused";

        public Task<AdoReadConfiguration> LoadAsync(string? overridePath, CancellationToken cancellationToken) =>
            Task.FromResult(AdoReadConfiguration.Create(new Uri("https://dev.azure.com/example"), defaultProject: project));

        public Task SaveAsync(string? overridePath, AdoReadConfiguration configuration, bool overwrite, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakePatProvider : IPatProvider
    {
        public string GetRequiredPat(Uri organizationUrl) => "test-pat";
    }

    private sealed class FakeSessionFactory(IWorkItemSource workItems) : IAdoSessionFactory
    {
        public IAdoSession Create(Uri organizationUrl, string pat) => new Session(workItems);

        private sealed class Session(IWorkItemSource workItems) : IAdoSession
        {
            public IWorkItemSource WorkItems { get; } = workItems;

            public IProjectCatalog Projects => throw new NotSupportedException();

            public IPullRequestSource PullRequests => throw new NotSupportedException();

            public ISprintSource Sprints => throw new NotSupportedException();

            public ITeamClient Teams => throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
