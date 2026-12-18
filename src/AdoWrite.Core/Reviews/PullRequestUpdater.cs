using System.Globalization;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using AdoWrite.WorkItems;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.WebApi.Patch;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace AdoWrite.Reviews;

public static class PullRequestUpdateKinds
{
    public const string PullRequestUpdate = "pullRequestUpdate";
}

/// <summary>
/// The result of <c>pr update</c>. <see cref="Outcome"/> is <c>updated</c>, <c>unchanged</c> or <c>preview</c>.
/// <see cref="Changes"/> lists each value the update changes, before and after; a reviewer or work item it
/// adds has no value before. <see cref="Reviewers"/> are the reviewers it adds, by the identity each input
/// resolved to, which the approval window pins.
/// </summary>
public sealed record UpdatedPullRequestDocument(
    string Outcome,
    int PullRequestId,
    string PullRequestTitle,
    IReadOnlyList<FieldChangeDocument> Changes,
    Uri Url,
    string ActingAs)
{
    public IReadOnlyList<MentionDocument> Reviewers { get; init; } = [];
}

/// <summary>What <c>pr update</c> changes; null leaves a value as it is.</summary>
internal sealed record PullRequestChange(
    string? Title,
    string? Description,
    string? TargetRefName,
    bool? IsDraft,
    IReadOnlyList<string> Reviewers,
    IReadOnlyList<int> WorkItems);

/// <summary>
/// Changes an active pull request: its title, description, target branch and draft state in one request,
/// then adds reviewers who are not reviewers yet and links work items not linked yet. Only what differs is
/// sent, so running it again changes nothing. A new target branch must exist and differ from the source,
/// which lets a pull request that built on another one move to main once that one is merged.
/// </summary>
internal sealed class PullRequestUpdater(IAdoWriteSession session, Uri organizationUrl)
{
    public async Task<UpdatedPullRequestDocument> UpdateAsync(int pullRequestId, PullRequestChange change, bool dryRun, CancellationToken cancellationToken)
    {
        (GitPullRequest pullRequest, PullRequestLocation location) = await PullRequestLookup.FindActiveAsync(session.PullRequests, pullRequestId, cancellationToken);
        Person me = await AzureDevOpsCall.RunAsync(() => session.People.GetSignedInUserAsync(cancellationToken), cancellationToken);
        var changes = new List<FieldChangeDocument>();
        var update = new GitPullRequest();
        if (change.Title is { } title && title != pullRequest.Title)
        {
            update.Title = title;
            changes.Add(new FieldChangeDocument("Title", pullRequest.Title, title));
        }

        if (change.Description is { } description && description != (pullRequest.Description ?? string.Empty).ReplaceLineEndings("\n"))
        {
            update.Description = description;
            changes.Add(new FieldChangeDocument("Description", pullRequest.Description, description));
        }

        if (change.TargetRefName is { } target && target != pullRequest.TargetRefName)
        {
            await CheckTargetAsync(pullRequest, target, cancellationToken);
            update.TargetRefName = target;
            changes.Add(new FieldChangeDocument("Target branch", Branch(pullRequest.TargetRefName), Branch(target)));
        }

        if (change.IsDraft is { } draft && draft != (pullRequest.IsDraft == true))
        {
            update.IsDraft = draft;
            changes.Add(new FieldChangeDocument("Draft", pullRequest.IsDraft == true ? "yes" : "no", draft ? "yes" : "no"));
        }

        IReadOnlyList<MentionDocument> reviewers = await NewReviewersAsync(pullRequest, change.Reviewers, cancellationToken);
        changes.AddRange(reviewers.Select(reviewer => new FieldChangeDocument("Reviewer", null, $"{reviewer.DisplayName ?? reviewer.Input} added")));
        IReadOnlyList<(int Id, string Link)> workItems = await NewWorkItemLinksAsync(pullRequestId, change.WorkItems, cancellationToken);
        changes.AddRange(workItems.Select(item => new FieldChangeDocument("Work item", null, $"work item {item.Id.ToString(CultureInfo.InvariantCulture)} linked")));
        string outcome = changes.Count == 0 ? WorkItemOutcomes.Unchanged : dryRun ? WorkItemOutcomes.Preview : WorkItemOutcomes.Updated;
        if (outcome == WorkItemOutcomes.Updated)
        {
            if (changes.Any(item => item.Field is "Title" or "Description" or "Target branch" or "Draft"))
            {
                await AzureDevOpsCall.RunAsync(() => session.PullRequestUpdates.UpdateAsync(location, update, cancellationToken), cancellationToken);
            }

            foreach (MentionDocument reviewer in reviewers)
            {
                await AzureDevOpsCall.RunAsync(() => session.PullRequestUpdates.AddReviewerAsync(location, reviewer.Id, cancellationToken), cancellationToken);
            }

            foreach ((int id, string link) in workItems)
            {
                JsonPatchDocument patch =
                [
                    new JsonPatchOperation
                    {
                        Operation = Operation.Add,
                        Path = "/relations/-",
                        Value = new WorkItemRelation { Rel = "ArtifactLink", Url = link, Attributes = new Dictionary<string, object> { ["name"] = "Pull Request" } }
                    }
                ];
                await WorkItemCreator.SaveAsync(() => session.WorkItemEdits.UpdateAsync(id, patch, validateOnly: false, cancellationToken), cancellationToken);
            }
        }

        return new UpdatedPullRequestDocument(outcome, pullRequestId, change.Title ?? pullRequest.Title ?? string.Empty, changes, PullRequestLookup.BrowserUrl(organizationUrl, location), me.DisplayName)
        {
            Reviewers = reviewers
        };
    }

    private async Task CheckTargetAsync(GitPullRequest pullRequest, string target, CancellationToken cancellationToken)
    {
        if (target == pullRequest.SourceRefName)
        {
            throw WriteException.Rejected("sameBranch", "--target is the pull request's source branch; a pull request merges into another branch.");
        }

        bool exists = await AzureDevOpsCall.RunAsync(
            () => session.PullRequestCreation.BranchExistsAsync(pullRequest.Repository, target, cancellationToken),
            cancellationToken);
        if (!exists)
        {
            throw WriteException.Rejected("branchNotFound", $"Repository {pullRequest.Repository?.Name} has no branch {Branch(target)}.");
        }
    }

    /// <summary>The people to add: each must match one person, and one who already reviews is left out, since adding them again would reset their vote.</summary>
    private async Task<IReadOnlyList<MentionDocument>> NewReviewersAsync(GitPullRequest pullRequest, IReadOnlyList<string> inputs, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0)
        {
            return [];
        }

        HashSet<Guid> current = [.. (pullRequest.Reviewers ?? []).Select(reviewer => Guid.TryParse(reviewer.Id, out Guid id) ? id : Guid.Empty)];
        return [.. (await CommentComposer.ResolvePeopleAsync(session.People, inputs, "reviewer", cancellationToken)).Where(person => !current.Contains(person.Id))];
    }

    /// <summary>The work items to link, each with the pull request's artifact link; one already linked to it is left out.</summary>
    private async Task<IReadOnlyList<(int Id, string Link)>> NewWorkItemLinksAsync(int pullRequestId, IReadOnlyList<int> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        string link = (await new WorkItemCreator(session.WorkItemEdits, session.People, session.PullRequests, organizationUrl, TimeProvider.System)
            .PullRequestLinksAsync([pullRequestId], cancellationToken))[0];
        var links = new List<(int, string)>(ids.Count);
        foreach (int id in ids)
        {
            WorkItem item = await AzureDevOpsCall.RunAsync(
                () => session.WorkItemEdits.GetWorkItemAsync(id, cancellationToken),
                cancellationToken,
                WriteException.NotFound("workItemNotFound", $"Work item {id} was not found or the token cannot read it."));
            if (!(item.Relations ?? []).Any(relation => string.Equals(relation.Url, link, StringComparison.OrdinalIgnoreCase)))
            {
                links.Add((id, link));
            }
        }

        return links;
    }

    private static string? Branch(string? refName) =>
        refName?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? refName["refs/heads/".Length..] : refName;
}
