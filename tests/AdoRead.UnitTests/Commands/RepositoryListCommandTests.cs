using System.Text.Json;
using AdoRead.AzureDevOps;
using AdoRead.Commands;
using AdoRead.Configuration;
using AdoRead.Output;

namespace AdoRead.UnitTests.Commands;

/// <summary><c>repository list</c>: the repositories of every project, or of one.</summary>
public sealed class RepositoryListCommandTests
{
    private static readonly RepositoryDocument Api = new(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"), "Payments.Api", "Payments", "refs/heads/main", false, new Uri("https://dev.azure.com/example/Payments/_git/Payments.Api"));
    private static readonly RepositoryDocument Old = new(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"), "Billing.Legacy", "Billing", null, true, null);

    [Fact]
    public async Task List_ReturnsEveryRepositoryWithItsProjectAndDefaultBranch()
    {
        var catalog = new FakeRepositories();

        (int exitCode, JsonElement root) = await RunAsync(catalog, "repository", "list");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("repositorySearch", root.GetProperty("kind").GetString());
        Assert.Equal(["Payments.Api", "Billing.Legacy"], root.GetProperty("results").EnumerateArray().Select(repository => repository.GetProperty("name").GetString()));
        JsonElement api = root.GetProperty("results")[0];
        Assert.Equal("Payments", api.GetProperty("project").GetString());
        Assert.Equal("refs/heads/main", api.GetProperty("defaultBranch").GetString());
        Assert.False(api.GetProperty("isDisabled").GetBoolean());
        Assert.Equal([null], catalog.Projects);
    }

    [Fact]
    public async Task List_WithProject_AsksForThatProjectOnly()
    {
        var catalog = new FakeRepositories();

        (int exitCode, JsonElement root) = await RunAsync(catalog, "repository", "list", "--project", "Payments");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(["Payments"], catalog.Projects);
        Assert.Equal("Payments", root.GetProperty("query").GetProperty("project").GetString());
    }

    [Fact]
    public async Task List_NamesTheScopeWhenTheTokenIsRefused()
    {
        var catalog = new FakeRepositories { Failure = new Microsoft.VisualStudio.Services.WebApi.VssServiceResponseException(System.Net.HttpStatusCode.Forbidden, "No.", null) };

        (int exitCode, JsonElement root) = await RunAsync(catalog, "repository", "list");

        Assert.Equal(ExitCodes.Error, exitCode);
        JsonElement error = root.GetProperty("errors")[0];
        Assert.Equal("forbidden", error.GetProperty("code").GetString());
        Assert.Contains("Code (Read)", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, JsonElement Root)> RunAsync(FakeRepositories catalog, params string[] args)
    {
        var writer = new StringWriter();
        CommandApplication application = TestTool.Umbrella(new Store(), new JsonOutput(writer), TimeProvider.System, new Pat(), new Factory(catalog));
        int exitCode = await application.InvokeAsync([.. args, "--compact"], CancellationToken.None);
        using JsonDocument document = JsonDocument.Parse(writer.ToString());
        return (exitCode, document.RootElement.Clone());
    }

    private sealed class FakeRepositories : IRepositoryCatalog
    {
        public List<string?> Projects { get; } = [];

        public Exception? Failure { get; init; }

        public Task<IReadOnlyList<RepositoryDocument>> GetAllAsync(string? project, CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Projects.Add(project);
            return Task.FromResult<IReadOnlyList<RepositoryDocument>>(project is null ? [Api, Old] : [Api]);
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

    private sealed class Factory(FakeRepositories catalog) : IAdoSessionFactory
    {
        public IAdoSession Create(Uri organizationUrl, string pat) => new Session(catalog);

        private sealed class Session(FakeRepositories catalog) : IAdoSession
        {
            public IProjectCatalog Projects => throw new NotSupportedException();

            public IPullRequestSource PullRequests => throw new NotSupportedException();

            public IWorkItemSource WorkItems => throw new NotSupportedException();

            public ISprintSource Sprints => throw new NotSupportedException();

            public ITeamClient Teams => throw new NotSupportedException();

            public IRepositoryCatalog Repositories => catalog;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
