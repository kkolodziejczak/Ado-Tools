using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoWrite.AzureDevOps;

/// <summary>The calls behind <c>pr update</c>, <c>pr merge</c>, <c>pr abandon</c> and <c>pr reactivate</c>.</summary>
public interface IPullRequestUpdateClient
{
    /// <summary>Sends the properties <paramref name="update"/> sets, and nothing else, as Azure DevOps' PATCH does.</summary>
    Task<GitPullRequest> UpdateAsync(PullRequestLocation location, GitPullRequest update, CancellationToken cancellationToken);

    /// <summary>Adds one reviewer, with no vote; only for a person who is not a reviewer yet, whose vote it would reset.</summary>
    Task AddReviewerAsync(PullRequestLocation location, Guid reviewerId, CancellationToken cancellationToken);
}

public sealed class SdkPullRequestUpdateClient(GitHttpClient client) : IPullRequestUpdateClient
{
    public Task<GitPullRequest> UpdateAsync(PullRequestLocation location, GitPullRequest update, CancellationToken cancellationToken) =>
        client.UpdatePullRequestAsync(update, location.ProjectId, location.RepositoryId, location.PullRequestId, userState: null, cancellationToken);

    public Task AddReviewerAsync(PullRequestLocation location, Guid reviewerId, CancellationToken cancellationToken) =>
        client.CreatePullRequestReviewerAsync(
            new IdentityRefWithVote { Id = reviewerId.ToString(), Vote = 0 },
            location.ProjectId,
            location.RepositoryId,
            location.PullRequestId,
            reviewerId.ToString(),
            userState: null,
            cancellationToken);
}
