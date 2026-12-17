using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.Commands;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoWrite.UnitTests.Commands;

/// <summary><c>pr merge</c>, <c>pr abandon</c>, <c>pr reactivate</c> and <c>pr update</c>, driven through the CLI as an agent calls them.</summary>
public sealed class PullRequestLifecycleToolTests
{
    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly StringWriter _output = new();
    private readonly FakeWriteSessionFactory _factory;

    public PullRequestLifecycleToolTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        _session.FakePullRequests.Reviewers.Add(new IdentityRefWithVote { Id = Fabricated.Reviewer.Id.ToString(), DisplayName = Fabricated.Reviewer.DisplayName, Vote = 10, IsRequired = true });
    }

    [Fact]
    public async Task Merge_CompletesTheCommitItReadWithTheChosenStrategy()
    {
        int exitCode = await Run("pr", "merge", "42", "--merge-strategy", "squash", "--delete-source-branch");

        Assert.Equal(ExitCodes.Success, exitCode);
        GitPullRequest update = Assert.Single(_session.FakeUpdates.Updates);
        Assert.Equal(PullRequestStatus.Completed, update.Status);
        Assert.Equal(Fabricated.SourceCommit, update.LastMergeSourceCommit.CommitId);
        Assert.Equal(GitPullRequestMergeStrategy.Squash, update.CompletionOptions.MergeStrategy);
        Assert.True(update.CompletionOptions.DeleteSourceBranch);
        Assert.Equal("pullRequestMerge", Envelope().GetProperty("kind").GetString());
        JsonElement result = Result();
        Assert.Equal("merged", result.GetProperty("outcome").GetString());
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("active", result.GetProperty("previousStatus").GetString());
        Assert.Equal("approve", result.GetProperty("reviewers")[0].GetProperty("vote").GetString());
    }

    [Fact]
    public async Task Merge_IsRefusedWithWhatBlocksIt_AndAutoSetsAutoCompleteInstead()
    {
        _session.FakeReviews.Evaluations.Add(FakePullRequestReviewClient.Build(Guid.NewGuid(), PolicyEvaluationStatus.Running, displayName: "PR build"));

        int refused = await Run("pr", "merge", "42");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, refused);
        Assert.Contains("PR build is running", Envelope().GetProperty("errors")[0].GetProperty("message").GetString());
        Assert.Empty(_session.FakeUpdates.Updates);

        _output.GetStringBuilder().Clear();
        int exitCode = await Run("pr", "merge", "42", "--auto", "--merge-strategy", "squash");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("autoCompleteSet", Result().GetProperty("outcome").GetString());
        GitPullRequest update = Assert.Single(_session.FakeUpdates.Updates);
        Assert.Equal(Fabricated.Author.Id.ToString(), update.AutoCompleteSetBy.Id);
        Assert.Equal(PullRequestStatus.NotSet, update.Status);
    }

    [Theory]
    [InlineData(PullRequestAsyncStatus.Conflicts, "merge conflicts")]
    [InlineData(PullRequestAsyncStatus.Queued, "still checking")]
    public async Task Merge_IsRefusedWhileItDoesNotMergeCleanly(PullRequestAsyncStatus status, string reason)
    {
        _session.FakePullRequests.MergeStatus = status;

        int exitCode = await Run("pr", "merge", "42", "--dry-run");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Contains(reason, Envelope().GetProperty("errors")[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task Merge_ThatAzureDevOpsQueues_IsNotReportedAsMerged()
    {
        _session.FakeUpdates.QueuesCompletion = true;

        int exitCode = await Run("pr", "merge", "42");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("completionQueued", Result().GetProperty("outcome").GetString());
        Assert.Equal("active", Result().GetProperty("status").GetString());
    }

    [Fact]
    public async Task Merge_KeepsTheCompletionOptionsSetInThePortal_ButNeverABypass()
    {
        _session.FakePullRequests.CompletionOptions = new GitPullRequestCompletionOptions { MergeCommitMessage = "Retry uploads", TransitionWorkItems = true, BypassPolicy = true };

        await Run("pr", "merge", "42", "--merge-strategy", "squash");

        GitPullRequestCompletionOptions sent = Assert.Single(_session.FakeUpdates.Updates).CompletionOptions;
        Assert.Equal(("Retry uploads", true, false), (sent.MergeCommitMessage, sent.TransitionWorkItems, sent.BypassPolicy));
    }

    [Fact]
    public async Task Merge_OfAMergedPullRequest_ChangesNothing()
    {
        _session.FakePullRequests.Status = PullRequestStatus.Completed;

        int exitCode = await Run("pr", "merge", "42");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
        Assert.Empty(_session.FakeUpdates.Updates);
    }

    [Fact]
    public async Task Merge_OfADraft_IsRefused()
    {
        _session.FakePullRequests.IsDraft = true;

        int exitCode = await Run("pr", "merge", "42");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("pullRequestIsDraft", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task AbandonThenReactivate_MovesTheStatusAndEachIsSafeToRunAgain()
    {
        Assert.Equal(ExitCodes.Success, await Run("pr", "abandon", "42"));
        Assert.Equal("abandoned", Result().GetProperty("outcome").GetString());
        _output.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Success, await Run("pr", "abandon", "42"));
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
        _output.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Success, await Run("pr", "reactivate", "42"));
        Assert.Equal("reactivated", Result().GetProperty("outcome").GetString());

        Assert.Equal([PullRequestStatus.Abandoned, PullRequestStatus.Active], _session.FakeUpdates.Updates.Select(update => update.Status));
    }

    [Fact]
    public async Task Abandon_OfAMergedPullRequest_IsRefused()
    {
        _session.FakePullRequests.Status = PullRequestStatus.Completed;

        int exitCode = await Run("pr", "abandon", "42");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("pullRequestCompleted", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Update_MovesTheTargetAndPublishesTheDraftInOneRequest()
    {
        _session.FakePullRequests.IsDraft = true;
        _session.FakePullRequests.TargetRefName = "refs/heads/feature/core";

        int exitCode = await Run("pr", "update", "42", "--target", "main", "--draft", "false");

        Assert.Equal(ExitCodes.Success, exitCode);
        GitPullRequest update = Assert.Single(_session.FakeUpdates.Updates);
        Assert.Equal("refs/heads/main", update.TargetRefName);
        Assert.False(update.IsDraft);
        Assert.Null(update.Title);
        Assert.Equal(
            ["Target branch: feature/core → main", "Draft: yes → no"],
            Result().GetProperty("changes").EnumerateArray().Select(change => $"{change.GetProperty("field").GetString()}: {change.GetProperty("before").GetString()} → {change.GetProperty("after").GetString()}"));
    }

    [Fact]
    public async Task Update_AddsOnlyNewReviewersAndChangesNothingAlreadySet()
    {
        _session.FakePeople.Matches["lead@example.com"] = [Fabricated.Author];

        int exitCode = await Run("pr", "update", "42", "--reviewer", "reviewer@example.com", "--reviewer", "lead@example.com", "--target", "main");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal([Fabricated.Author.Id], _session.FakeUpdates.AddedReviewers);
        Assert.Empty(_session.FakeUpdates.Updates);
        Assert.Single(Result().GetProperty("changes").EnumerateArray());
    }

    [Theory]
    [InlineData("changeRequired", "42")]
    [InlineData("invalidDraft", "42", "--draft", "maybe")]
    [InlineData("invalidMergeStrategy", "42", "--merge-strategy", "octopus")]
    public async Task InvalidInput_IsRefusedBeforeAnyCall(string code, params string[] args)
    {
        int exitCode = await Run(["pr", code == "invalidMergeStrategy" ? "merge" : "update", .. args]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_factory.Pat);
    }

    [Fact]
    public async Task Update_ToAMissingBranch_IsRefused()
    {
        _session.FakeCreation.MissingBranches.Add("refs/heads/nowhere");

        int exitCode = await Run("pr", "update", "42", "--target", "nowhere");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("branchNotFound", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(_session.FakeUpdates.Updates);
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
