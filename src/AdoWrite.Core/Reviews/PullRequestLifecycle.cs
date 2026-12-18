using System.Text.Json.Serialization;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoWrite.Reviews;

public static class LifecycleKinds
{
    public const string PullRequestMerge = "pullRequestMerge";
    public const string PullRequestAbandon = "pullRequestAbandon";
    public const string PullRequestReactivate = "pullRequestReactivate";
}

public static class LifecycleOutcomes
{
    public const string Merged = "merged";
    public const string AutoCompleteSet = "autoCompleteSet";

    /// <summary>Azure DevOps took the merge and is still completing it; read the pull request again to see it merged, or why not.</summary>
    public const string CompletionQueued = "completionQueued";
    public const string Abandoned = "abandoned";
    public const string Reactivated = "reactivated";
    public const string Unchanged = "unchanged";
    public const string Preview = "preview";
}

/// <summary>
/// The result of <c>pr merge</c>, <c>pr abandon</c> or <c>pr reactivate</c>. <see cref="Status"/> is the
/// pull request's status after the command, or the one it would get in a preview, and
/// <see cref="PreviousStatus"/> the one it had. <see cref="SourceCommitId"/> is the commit a merge
/// completes, which the approval window pins. A merge carries the reviewers' votes, its strategy, and
/// whether it deletes the source branch or only sets auto-complete.
/// </summary>
public sealed record PullRequestLifecycleDocument(
    string Outcome,
    int PullRequestId,
    string PullRequestTitle,
    string Status,
    string PreviousStatus,
    string SourceRefName,
    string TargetRefName,
    string? SourceCommitId,
    Uri Url,
    string ActingAs)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewerVoteDocument>? Reviewers { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MergeStrategy { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DeleteSourceBranch { get; init; }

    /// <summary>True when the merge only sets auto-complete, so Azure DevOps merges once every policy passes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoComplete { get; init; }
}

/// <summary>A reviewer's vote by the name <c>pr vote</c> uses; <see cref="IsRequired"/> marks a required reviewer.</summary>
public sealed record ReviewerVoteDocument(string Name, string Vote, bool IsRequired);

/// <summary>How a merge combines the branches, by the name the CLI uses and Azure DevOps' strategy.</summary>
public sealed record MergeStrategyName(string Name, GitPullRequestMergeStrategy Strategy)
{
    public static readonly IReadOnlyList<MergeStrategyName> All =
    [
        new("squash", GitPullRequestMergeStrategy.Squash),
        new("merge", GitPullRequestMergeStrategy.NoFastForward),
        new("rebase", GitPullRequestMergeStrategy.Rebase),
        new("rebase-merge", GitPullRequestMergeStrategy.RebaseMerge)
    ];

    public static MergeStrategyName? Parse(string? name) =>
        All.FirstOrDefault(strategy => string.Equals(strategy.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string? NameOf(GitPullRequestMergeStrategy? strategy) =>
        strategy is null ? null : All.FirstOrDefault(known => known.Strategy == strategy)?.Name;
}

/// <summary>What <c>pr merge</c> asks for. Null <see cref="Strategy"/> keeps the one auto-complete set, or Azure DevOps' default.</summary>
/// <summary>
/// What <c>pr merge</c> asks for. Null <see cref="Strategy"/> keeps the one auto-complete set, or Azure DevOps'
/// default. From the approval window <see cref="ApprovedTargetRefName"/> is set, and the commit and target
/// the person saw must still be the pull request's, a missing commit included.
/// </summary>
internal sealed record MergeRequest(MergeStrategyName? Strategy, bool DeleteSourceBranch, bool AutoComplete, string? ApprovedSourceCommit, string? ApprovedTargetRefName = null);

/// <summary>
/// Completes, abandons or reactivates a pull request. A pull request already in the asked status is left
/// alone, so each is safe to run again. A merge first checks what Azure DevOps would refuse it for: a draft,
/// conflicts, and blocking policies that have not passed, such as required reviewers or a build; with
/// <c>--auto</c> it sets auto-complete instead, so Azure DevOps merges once they pass. From the approval
/// window a merge completes only the commit the person saw.
/// </summary>
internal sealed class PullRequestLifecycle(
    IPullRequestCommentClient pullRequests,
    IPullRequestReviewClient reviews,
    IPullRequestUpdateClient updates,
    IPeopleDirectory people,
    Uri organizationUrl)
{
    public async Task<PullRequestLifecycleDocument> MergeAsync(int pullRequestId, MergeRequest request, bool dryRun, CancellationToken cancellationToken)
    {
        (GitPullRequest pullRequest, PullRequestLocation location) = await PullRequestLookup.FindAsync(pullRequests, pullRequestId, cancellationToken);
        Person me = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);
        GitPullRequestMergeStrategy? strategy = request.Strategy?.Strategy ?? pullRequest.CompletionOptions?.MergeStrategy;
        PullRequestLifecycleDocument Document(string outcome, PullRequestStatus status) =>
            this.Document(outcome, pullRequest, location, status, me) with
            {
                Reviewers = [.. (pullRequest.Reviewers ?? []).Select(reviewer => new ReviewerVoteDocument(reviewer.DisplayName ?? reviewer.UniqueName ?? reviewer.Id, PullRequestVote.NameOf(reviewer.Vote), reviewer.IsRequired))],
                MergeStrategy = MergeStrategyName.NameOf(strategy),
                DeleteSourceBranch = request.DeleteSourceBranch,
                AutoComplete = request.AutoComplete
            };

        if (pullRequest.Status == PullRequestStatus.Completed)
        {
            return Document(LifecycleOutcomes.Unchanged, PullRequestStatus.Completed);
        }

        if (pullRequest.Status != PullRequestStatus.Active)
        {
            throw WriteException.Rejected("pullRequestNotActive", $"Pull request {pullRequestId} is {StatusName(pullRequest.Status)}; reactivate it first with 'pr reactivate'.");
        }

        if (pullRequest.IsDraft == true)
        {
            throw WriteException.Rejected("pullRequestIsDraft", $"Pull request {pullRequestId} is a draft; publish it first with 'pr update --draft false'.");
        }

        if (request.ApprovedTargetRefName is { } target
            && (target != pullRequest.TargetRefName || request.ApprovedSourceCommit != pullRequest.LastMergeSourceCommit?.CommitId))
        {
            throw WriteException.Rejected("pullRequestChanged", $"Pull request {pullRequestId} got new commits or another target branch after you approved the merge, so nothing was merged. Read it again and ask for the merge again.");
        }

        // The options set in the portal, such as the merge commit message and closing linked work items, are
        // kept; a policy bypass is never carried over, since the person approved no bypass.
        GitPullRequestCompletionOptions? current = pullRequest.CompletionOptions;
        var options = new GitPullRequestCompletionOptions
        {
            MergeStrategy = strategy,
            DeleteSourceBranch = request.DeleteSourceBranch,
            MergeCommitMessage = current?.MergeCommitMessage,
            TransitionWorkItems = current?.TransitionWorkItems ?? false,
            AutoCompleteIgnoreConfigIds = current?.AutoCompleteIgnoreConfigIds
        };
        if (request.AutoComplete)
        {
            bool alreadySet = Guid.TryParse(pullRequest.AutoCompleteSetBy?.Id, out Guid setBy) && setBy == me.Id
                && pullRequest.CompletionOptions?.MergeStrategy == strategy
                && pullRequest.CompletionOptions?.DeleteSourceBranch == request.DeleteSourceBranch;
            if (alreadySet || dryRun)
            {
                return Document(alreadySet ? LifecycleOutcomes.Unchanged : LifecycleOutcomes.Preview, PullRequestStatus.Active);
            }

            await AzureDevOpsCall.RunAsync(
                () => updates.UpdateAsync(location, new GitPullRequest { AutoCompleteSetBy = new IdentityRef { Id = me.Id.ToString() }, CompletionOptions = options }, cancellationToken),
                cancellationToken);
            return Document(LifecycleOutcomes.AutoCompleteSet, PullRequestStatus.Active);
        }

        IReadOnlyList<string> blockers = await BlockersAsync(pullRequest, location, cancellationToken);
        if (blockers.Count > 0)
        {
            throw WriteException.Rejected(
                "notReadyToMerge",
                $"Pull request {pullRequestId} can't be merged yet: {string.Join("; ", blockers)}. Pass --auto to merge it once they pass.");
        }

        if (dryRun)
        {
            return Document(LifecycleOutcomes.Preview, PullRequestStatus.Completed);
        }

        GitPullRequest saved = await AzureDevOpsCall.RunAsync(
            () => updates.UpdateAsync(
                location,
                new GitPullRequest { Status = PullRequestStatus.Completed, LastMergeSourceCommit = pullRequest.LastMergeSourceCommit, CompletionOptions = options },
                cancellationToken),
            cancellationToken);
        // Azure DevOps may queue the completion and answer while the pull request is still active; it is merged only once completed.
        return saved.Status == PullRequestStatus.Completed
            ? Document(LifecycleOutcomes.Merged, PullRequestStatus.Completed)
            : Document(LifecycleOutcomes.CompletionQueued, saved.Status == PullRequestStatus.NotSet ? PullRequestStatus.Active : saved.Status);
    }

    /// <summary>What Azure DevOps would refuse a merge for now: conflicts, and each blocking policy that hasn't passed.</summary>
    private async Task<IReadOnlyList<string>> BlockersAsync(GitPullRequest pullRequest, PullRequestLocation location, CancellationToken cancellationToken)
    {
        var blockers = new List<string>();
        switch (pullRequest.MergeStatus)
        {
            case PullRequestAsyncStatus.Conflicts:
                blockers.Add("it has merge conflicts");
                break;
            case PullRequestAsyncStatus.Queued:
                blockers.Add("Azure DevOps is still checking whether it merges cleanly");
                break;
            case PullRequestAsyncStatus.Failure or PullRequestAsyncStatus.RejectedByPolicy:
                blockers.Add($"its last merge attempt failed ({pullRequest.MergeFailureMessage ?? pullRequest.MergeStatus.ToString()})");
                break;
        }

        IReadOnlyList<PolicyEvaluationRecord> evaluations = await AzureDevOpsCall.RunAsync(
            () => reviews.GetPolicyEvaluationsAsync(location, cancellationToken),
            cancellationToken);
        blockers.AddRange(evaluations
            .Where(evaluation => evaluation.Configuration is { IsBlocking: true }
                && evaluation.Status is not (PolicyEvaluationStatus.Approved or PolicyEvaluationStatus.NotApplicable))
            .Select(evaluation => $"{PolicyName(evaluation)} is {evaluation.Status?.ToString().ToLowerInvariant() ?? "not evaluated"}"));
        return blockers;
    }

    private static string PolicyName(PolicyEvaluationRecord evaluation) =>
        evaluation.Configuration?.Settings?.Value<string>("displayName") is { Length: > 0 } name
            ? name
            : evaluation.Configuration?.Type?.DisplayName ?? "a policy";

    public Task<PullRequestLifecycleDocument> AbandonAsync(int pullRequestId, bool dryRun, CancellationToken cancellationToken) =>
        SetStatusAsync(pullRequestId, PullRequestStatus.Abandoned, PullRequestStatus.Active, LifecycleOutcomes.Abandoned, dryRun, cancellationToken);

    public Task<PullRequestLifecycleDocument> ReactivateAsync(int pullRequestId, bool dryRun, CancellationToken cancellationToken) =>
        SetStatusAsync(pullRequestId, PullRequestStatus.Active, PullRequestStatus.Abandoned, LifecycleOutcomes.Reactivated, dryRun, cancellationToken);

    /// <summary>Moves a pull request from <paramref name="from"/> to <paramref name="to"/>; one already there is left alone, and a completed one can't move.</summary>
    private async Task<PullRequestLifecycleDocument> SetStatusAsync(
        int pullRequestId,
        PullRequestStatus to,
        PullRequestStatus from,
        string outcome,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        (GitPullRequest pullRequest, PullRequestLocation location) = await PullRequestLookup.FindAsync(pullRequests, pullRequestId, cancellationToken);
        Person me = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);
        if (pullRequest.Status == to)
        {
            return Document(LifecycleOutcomes.Unchanged, pullRequest, location, to, me);
        }

        if (pullRequest.Status != from)
        {
            throw WriteException.Rejected("pullRequestCompleted", $"Pull request {pullRequestId} is {StatusName(pullRequest.Status)}, so its status can't change any more.");
        }

        if (dryRun)
        {
            return Document(LifecycleOutcomes.Preview, pullRequest, location, to, me);
        }

        await AzureDevOpsCall.RunAsync(() => updates.UpdateAsync(location, new GitPullRequest { Status = to }, cancellationToken), cancellationToken);
        return Document(outcome, pullRequest, location, to, me);
    }

    private PullRequestLifecycleDocument Document(string outcome, GitPullRequest pullRequest, PullRequestLocation location, PullRequestStatus status, Person me) =>
        new(
            outcome,
            location.PullRequestId,
            pullRequest.Title ?? string.Empty,
            StatusName(status),
            StatusName(pullRequest.Status),
            pullRequest.SourceRefName ?? string.Empty,
            pullRequest.TargetRefName ?? string.Empty,
            pullRequest.LastMergeSourceCommit?.CommitId,
            PullRequestLookup.BrowserUrl(organizationUrl, location),
            me.DisplayName);

    internal static string StatusName(PullRequestStatus status) => status.ToString().ToLowerInvariant();
}
