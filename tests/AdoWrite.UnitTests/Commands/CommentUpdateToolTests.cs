using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Commands;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoWrite.UnitTests.Commands;

/// <summary><c>pr comment update</c> and <c>work-item comment update</c>, driven through the CLI as an agent calls them.</summary>
public sealed class CommentUpdateToolTests
{
    private const string Marker = "<!-- ado-write:how-to-test -->";

    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly StringWriter _output = new();
    private readonly FakeWriteSessionFactory _factory;

    public CommentUpdateToolTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = 7,
            Status = CommentThreadStatus.Active,
            Comments =
            [
                Fabricated.CommentBy(1, $"Retry once on HTTP 429.\n\n{Marker}"),
                Fabricated.CommentBy(2, "Why only once?", Fabricated.Reviewer)
            ]
        });
        _session.FakeWorkItems.Comments.Add(new WorkItemComment(55, "Which markets?", false, Fabricated.Author.Id));
        _session.FakeWorkItems.Comments.Add(new WorkItemComment(56, "All of them.", false, Fabricated.Reviewer.Id));
    }

    [Fact]
    public async Task PullRequestComment_IsReplacedAndKeepsItsMarker()
    {
        int exitCode = await Run("pr", "comment", "update", "42", "--thread", "7", "--comment", "1", "--body", "Retry three times on HTTP 429.");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal([(7, 1, $"Retry three times on HTTP 429.\n\n{Marker}")], _session.FakePullRequests.CommentUpdates);
        Assert.Equal("pullRequestCommentUpdate", Envelope().GetProperty("kind").GetString());
        JsonElement result = Result();
        Assert.Equal("updated", result.GetProperty("outcome").GetString());
        Assert.Equal($"Retry once on HTTP 429.\n\n{Marker}", result.GetProperty("previousText").GetString());
        Assert.Equal(Fabricated.PullRequestTitle, result.GetProperty("targetTitle").GetString());
        Assert.Equal(2, result.GetProperty("thread").GetProperty("commentCount").GetInt32());
    }

    [Fact]
    public async Task DryRun_ShowsBothTextsAndChangesNothing()
    {
        int exitCode = await Run("pr", "comment", "update", "42", "--thread", "7", "--comment", "1", "--body", "Retry three times.", "--agent", "Claude Opus 5.5", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.CommentUpdates);
        Assert.Equal("preview", Result().GetProperty("outcome").GetString());
        Assert.StartsWith("Retry three times.\n\n---\n🤖 *Posted by Claude Opus 5.5 on behalf of Example Author*", Result().GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameTextAgain_SendsNothing()
    {
        int exitCode = await Run("pr", "comment", "update", "42", "--thread", "7", "--comment", "1", "--body", "Retry once on HTTP 429.");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.CommentUpdates);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task SomeoneElsesComment_IsRefused()
    {
        int exitCode = await Run("pr", "comment", "update", "42", "--thread", "7", "--comment", "2", "--body", "Because.");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Empty(_session.FakePullRequests.CommentUpdates);
        Assert.Equal("notYourComment", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("8", "1", "threadNotFound")]
    [InlineData("7", "9", "commentNotFound")]
    public async Task AMissingThreadOrComment_IsNotFound(string thread, string comment, string code)
    {
        int exitCode = await Run("pr", "comment", "update", "42", "--thread", thread, "--comment", comment, "--body", "New.");

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("commentRequired", "pr", "comment", "update", "42", "--thread", "7", "--body", "New.")]
    [InlineData("threadRequired", "pr", "comment", "update", "42", "--comment", "1", "--body", "New.")]
    [InlineData("bodyRequired", "pr", "comment", "update", "42", "--thread", "7", "--comment", "1")]
    [InlineData("invalidBody", "work-item", "comment", "update", "7", "--comment", "55", "--body", "<!-- ado-write:other -->")]
    public async Task InvalidInput_IsRefusedBeforeAnyCall(string code, params string[] args)
    {
        int exitCode = await Run(args);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_factory.Pat);
    }

    [Fact]
    public async Task WorkItemComment_IsReplaced()
    {
        int exitCode = await Run("work-item", "comment", "update", "7", "--comment", "55", "--body", "Which markets does the limit apply to?");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal([(7, 55, "Which markets does the limit apply to?")], _session.FakeWorkItems.CommentUpdates);
        Assert.Equal("workItemCommentUpdate", Envelope().GetProperty("kind").GetString());
        Assert.Equal("Which markets?", Result().GetProperty("previousText").GetString());
        Assert.Equal(Fabricated.WorkItemTitle, Result().GetProperty("targetTitle").GetString());
    }

    [Fact]
    public async Task SomeoneElsesWorkItemComment_IsRefused()
    {
        int exitCode = await Run("work-item", "comment", "update", "7", "--comment", "56", "--body", "Only some.");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Empty(_session.FakeWorkItems.CommentUpdates);
    }

    private Task<int> Run(params string[] args) =>
        new ToolComposition(
                new FixedConfigurationStore(),
                new JsonOutput(_output),
                TimeProvider.System,
                credentialVault: _vault,
                toolKind: ToolKind.Write)
            .CreateUmbrella("ado-write", [PullRequestWriteModule.Create(_factory, WriteApproval.Granted), WorkItemWriteModule.Create(_factory, WriteApproval.Granted)])
            .InvokeAsync([.. args, "--compact"], CancellationToken.None);

    private JsonElement Envelope() => JsonDocument.Parse(_output.ToString()).RootElement;

    private JsonElement Result() => Envelope().GetProperty("results")[0];
}
