using System.Net;
using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.Commands;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoWrite.UnitTests.Commands;

/// <summary><c>pr resolve</c> and <c>pr unresolve</c>, driven through the CLI as an agent calls them.</summary>
public sealed class PullRequestThreadToolTests
{
    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly StringWriter _output = new();
    private readonly FakeWriteSessionFactory _factory;

    public PullRequestThreadToolTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        _session.FakePullRequests.KeepsCreated = true;
        AddThread(7, CommentThreadStatus.Active);
    }

    [Fact]
    public async Task Resolve_MarksTheThreadResolvedWithoutPostingAComment()
    {
        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal([(7, CommentThreadStatus.Fixed)], _session.FakePullRequests.StatusUpdates);
        Assert.Empty(_session.FakePullRequests.CreatedComments);
        JsonElement envelope = Envelope();
        Assert.Equal("pullRequestResolve", envelope.GetProperty("kind").GetString());
        JsonElement result = envelope.GetProperty("results")[0];
        Assert.Equal("changed", result.GetProperty("outcome").GetString());
        Assert.Equal("fixed", result.GetProperty("status").GetString());
        Assert.Equal("active", result.GetProperty("previousStatus").GetString());
        Assert.Equal(7, result.GetProperty("threadId").GetInt32());
        Assert.Contains("discussionId=7", result.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("comment").ValueKind);
    }

    [Theory]
    [InlineData(CommentThreadStatus.Fixed)]
    [InlineData(CommentThreadStatus.WontFix)]
    [InlineData(CommentThreadStatus.Closed)]
    [InlineData(CommentThreadStatus.ByDesign)]
    public async Task Resolve_LeavesAThreadThatIsAlreadyClosedAlone(CommentThreadStatus status)
    {
        AddThread(8, status);

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "8");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Resolve_WithABodyRepliesInTheThreadThenResolvesIt()
    {
        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed in the last push.");

        Assert.Equal(ExitCodes.Success, exitCode);
        (int threadId, Comment comment) = Assert.Single(_session.FakePullRequests.CreatedComments);
        Assert.Equal(7, threadId);
        Assert.StartsWith("Fixed in the last push.", comment.Content, StringComparison.Ordinal);
        Assert.Equal([(7, CommentThreadStatus.Fixed)], _session.FakePullRequests.StatusUpdates);
        Assert.Equal("created", Result().GetProperty("comment").GetProperty("outcome").GetString());
        Assert.Equal("Please rename this.", Result().GetProperty("thread").GetProperty("first").GetProperty("text").GetString());
        Assert.False(Result().GetProperty("comment").TryGetProperty("thread", out _));
    }

    [Fact]
    public async Task Resolve_RunTwiceWithABodyPostsTheCommentOnce()
    {
        await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed in the last push.");
        _output.GetStringBuilder().Clear();

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed in the last push.");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Single(_session.FakePullRequests.CreatedComments);
        Assert.Single(_session.FakePullRequests.StatusUpdates);
        Assert.Equal("duplicate", Result().GetProperty("comment").GetProperty("outcome").GetString());
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Resolve_IsPartialWhenTheCommentWasPostedButTheStatusCouldNotBeSet()
    {
        _session.FakePullRequests.UpdateThreadFailure = new VssServiceResponseException(HttpStatusCode.Forbidden, "Forbidden.", null);

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed.");

        Assert.Equal(ExitCodes.Partial, exitCode);
        JsonElement envelope = Envelope();
        Assert.Equal("partial", envelope.GetProperty("status").GetString());
        Assert.Equal("failed", Result().GetProperty("outcome").GetString());
        Assert.Equal("created", Result().GetProperty("comment").GetProperty("outcome").GetString());
        Assert.Equal("forbidden", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Resolve_ChangesNoStatusWhenTheReplyFails()
    {
        _session.FakePullRequests.CreateCommentFailure = new VssServiceResponseException(HttpStatusCode.Forbidden, "Forbidden.", null);

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed.");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
    }

    [Fact]
    public async Task Resolve_LeavesAThreadSomeoneElseClosedWhileTheReplyWasPosted()
    {
        _session.FakePullRequests.AfterCreateComment = () => _session.FakePullRequests.ChangeStatusElsewhere(7, CommentThreadStatus.WontFix);

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed.");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
        Assert.Equal("wontFix", Result().GetProperty("status").GetString());
    }

    [Fact]
    public async Task Resolve_RefusesAKeyWhoseReplyIsInAnotherThread()
    {
        AddThread(8, CommentThreadStatus.Active);
        await Run("pr", "comment", "create", "42", "--thread", "8", "--body", "Answer.", "--key", "round-1");
        _output.GetStringBuilder().Clear();

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed.", "--key", "round-1");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("keyUsedInOtherThread", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
    }

    [Fact]
    public async Task Resolve_KeepsThePostedReplyWhenTheStatusChangeMayNotHaveFinished()
    {
        _session.FakePullRequests.UpdateThreadFailure = new OperationCanceledException();

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed.");

        Assert.Equal(ExitCodes.Partial, exitCode);
        Assert.Equal("uncertain", Result().GetProperty("outcome").GetString());
        Assert.Equal("created", Result().GetProperty("comment").GetProperty("outcome").GetString());
        Assert.Equal("timeout", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(CommentThreadStatus.Pending, "resolve", true)]
    [InlineData(CommentThreadStatus.Unknown, "resolve", true)]
    [InlineData(CommentThreadStatus.Pending, "unresolve", false)]
    [InlineData(CommentThreadStatus.Unknown, "unresolve", false)]
    public async Task PendingAndUnknownThreadsCountAsOpen(CommentThreadStatus status, string verb, bool changes)
    {
        AddThread(8, status);

        int exitCode = await Run("pr", "thread", verb, "42", "--thread", "8");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(changes, _session.FakePullRequests.StatusUpdates.Count == 1);
    }

    [Fact]
    public async Task Unresolve_MakesAResolvedThreadActiveAgain()
    {
        AddThread(8, CommentThreadStatus.Fixed);

        int exitCode = await Run("pr", "thread", "unresolve", "42", "--thread", "8");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal([(8, CommentThreadStatus.Active)], _session.FakePullRequests.StatusUpdates);
        Assert.Equal("pullRequestUnresolve", Envelope().GetProperty("kind").GetString());
        Assert.Equal("active", Result().GetProperty("status").GetString());
        Assert.Equal("fixed", Result().GetProperty("previousStatus").GetString());
    }

    [Fact]
    public async Task Unresolve_LeavesAnActiveThreadAlone()
    {
        int exitCode = await Run("pr", "thread", "unresolve", "42", "--thread", "7");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Resolve_DryRunChangesNothing()
    {
        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Fixed.", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.Empty(_session.FakePullRequests.CreatedComments);
        Assert.Equal("preview", Result().GetProperty("outcome").GetString());
        Assert.Equal("fixed", Result().GetProperty("status").GetString());
        Assert.Equal("preview", Result().GetProperty("comment").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Resolve_NeedsAThread()
    {
        int exitCode = await Run("pr", "thread", "resolve", "42");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("threadRequired", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Resolve_ReportsAThreadThePullRequestDoesNotHave()
    {
        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "99");

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("threadNotFound", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
    }

    [Fact]
    public async Task Resolve_RefusesCommentOptionsWithoutABody()
    {
        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--mention", "someone@example.com");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("bodyRequired", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
    }

    [Fact]
    public async Task Resolve_DescribesTheThreadByItsFirstAndLastCommentCutToAHundredCharacters()
    {
        string longAnswer = "Renamed it to UploadRetryPolicy and " + new string('x', 120);
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = 9,
            Status = CommentThreadStatus.Active,
            Comments =
            [
                Fabricated.CommentBy(1, "Please rename\n\nthis   class.", Fabricated.Reviewer),
                Fabricated.CommentBy(2, "Which name?", parentId: 1),
                new Comment { Id = 3, Content = "Status changed", CommentType = CommentType.System },
                new Comment { Id = 4, Content = "Removed", IsDeleted = true, Author = new IdentityRef { DisplayName = "Example Reviewer" } },
                Fabricated.CommentBy(5, longAnswer, parentId: 1)
            ]
        });

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "9", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        JsonElement thread = Result().GetProperty("thread");
        Assert.Equal(3, thread.GetProperty("commentCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, thread.GetProperty("anchor").ValueKind);
        Assert.Equal(Fabricated.Reviewer.DisplayName, thread.GetProperty("first").GetProperty("author").GetString());
        Assert.Equal("Please rename this class.", thread.GetProperty("first").GetProperty("text").GetString());
        Assert.Equal(longAnswer[..100] + "…", thread.GetProperty("last").GetProperty("text").GetString());
        Assert.Equal(Fabricated.PullRequestTitle, Result().GetProperty("pullRequestTitle").GetString());
        Assert.Equal(Fabricated.Author.DisplayName, Result().GetProperty("actingAs").GetString());
    }

    [Fact]
    public async Task Resolve_ReportsAnErrorAndChangesNothingWhenItCannotTellWhoItActsAs()
    {
        _session.FakePeople.SignedInFailure = new VssServiceResponseException(HttpStatusCode.Unauthorized, "Expired.", null);

        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Equal("error", Envelope().GetProperty("status").GetString());
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
    }

    [Fact]
    public async Task Reply_RunTwice_StillDescribesTheThread()
    {
        await Run("pr", "comment", "create", "42", "--thread", "7", "--body", "Renamed.");
        _output.GetStringBuilder().Clear();

        int exitCode = await Run("pr", "comment", "create", "42", "--thread", "7", "--body", "Renamed.");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("duplicate", Result().GetProperty("outcome").GetString());
        Assert.Equal("Please rename this.", Result().GetProperty("thread").GetProperty("first").GetProperty("text").GetString());
    }

    [Fact]
    public async Task Resolve_AThreadWithOneComment_HasNoLastComment()
    {
        int exitCode = await Run("pr", "thread", "resolve", "42", "--thread", "7", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(1, Result().GetProperty("thread").GetProperty("commentCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, Result().GetProperty("thread").GetProperty("last").ValueKind);
    }

    [Fact]
    public async Task CommentResolved_CreatesTheThreadThenResolvesIt()
    {
        int exitCode = await Run("pr", "comment", "create", "42", "--body", "How to test.", "--resolved");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(CommentThreadStatus.Active, Assert.Single(_session.FakePullRequests.CreatedThreads).Status);
        Assert.Equal([(900, CommentThreadStatus.Fixed)], _session.FakePullRequests.StatusUpdates);
        Assert.Equal("created", Result().GetProperty("outcome").GetString());
        Assert.Equal("fixed", Result().GetProperty("threadStatus").GetString());
        Assert.Equal("active", Result().GetProperty("previousThreadStatus").GetString());
    }

    [Fact]
    public async Task CommentResolved_DryRunPostsNothing()
    {
        int exitCode = await Run("pr", "comment", "create", "42", "--body", "How to test.", "--resolved", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.Equal("fixed", Result().GetProperty("threadStatus").GetString());
        Assert.False(Result().TryGetProperty("previousThreadStatus", out _));
    }

    [Fact]
    public async Task CommentResolved_IsPartialWhenTheThreadWasCreatedButNotResolved_AndARetryOnlyResolvesIt()
    {
        _session.FakePullRequests.UpdateThreadFailure = new VssServiceResponseException(HttpStatusCode.Forbidden, "Forbidden.", null);

        int failed = await Run("pr", "comment", "create", "42", "--body", "How to test.", "--resolved");
        string firstRun = _output.ToString();
        _output.GetStringBuilder().Clear();
        _session.FakePullRequests.UpdateThreadFailure = null;
        int retried = await Run("pr", "comment", "create", "42", "--body", "How to test.", "--resolved");

        Assert.Equal(ExitCodes.Partial, failed);
        JsonElement partial = JsonDocument.Parse(firstRun).RootElement;
        Assert.Equal("created", partial.GetProperty("results")[0].GetProperty("outcome").GetString());
        Assert.Equal("active", partial.GetProperty("results")[0].GetProperty("threadStatus").GetString());
        Assert.Equal("forbidden", partial.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(ExitCodes.Success, retried);
        Assert.Single(_session.FakePullRequests.CreatedThreads);
        Assert.Equal([(900, CommentThreadStatus.Fixed)], _session.FakePullRequests.StatusUpdates);
        Assert.Equal("duplicate", Result().GetProperty("outcome").GetString());
        Assert.Equal("fixed", Result().GetProperty("threadStatus").GetString());
    }

    [Fact]
    public async Task CommentWithoutResolved_LeavesTheThreadActive()
    {
        int exitCode = await Run("pr", "comment", "create", "42", "--body", "Question.");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.False(Result().TryGetProperty("threadStatus", out _));
    }

    private void AddThread(int id, CommentThreadStatus status) =>
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = id,
            Status = status,
            Comments = [Fabricated.CommentBy(1, "Please rename this.", Fabricated.Reviewer)]
        });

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
