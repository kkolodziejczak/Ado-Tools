using System.Text.Json.Serialization;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Reviews;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoWrite.Comments;

/// <summary>
/// The result of <c>comment update</c>. <see cref="Outcome"/> is <c>updated</c>, <c>unchanged</c> (the
/// comment already says this) or <c>preview</c> (a dry run). <see cref="PreviousText"/> is the comment
/// as it was read, and <see cref="Text"/> as it is or will be after the edit, both in Markdown with
/// ado-write's hidden marker, which an edit keeps.
/// </summary>
public sealed record EditedCommentDocument(
    string Outcome,
    string Target,
    int TargetId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ThreadId,
    int CommentId,
    Uri Url,
    string PreviousText,
    string Text,
    string ActingAs)
{
    /// <summary>The title of the pull request or work item the comment is on.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetTitle { get; init; }

    /// <summary>The thread a pull-request comment is in, as it was before the edit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PullRequestThreadDocument? Thread { get; init; }
}

public static class CommentEditOutcomes
{
    public const string Updated = "updated";
    public const string Unchanged = "unchanged";
    public const string Preview = "preview";
}

public static class CommentEditKinds
{
    public const string PullRequestCommentUpdate = "pullRequestCommentUpdate";
    public const string WorkItemCommentUpdate = "workItemCommentUpdate";
}

/// <summary>
/// Replaces the text of a comment the token owner wrote, which is the only kind Azure DevOps lets them
/// edit. The new text is the body, the footer when <c>--agent</c> names one, and the hidden marker the
/// comment already carried, so a retry of the command that posted it still finds it. A comment that
/// already says the new text is left alone, so running the edit again changes nothing.
/// </summary>
/// <param name="approvedPrevious">From the approval window: the text the person saw being replaced; a comment that says anything else by then is not edited.</param>
internal sealed class CommentEditor(IPeopleDirectory people, Uri organizationUrl, string? approvedPrevious = null)
{
    public async Task<EditedCommentDocument> EditPullRequestCommentAsync(
        IPullRequestCommentClient client,
        int pullRequestId,
        int threadId,
        int commentId,
        CommentDraft draft,
        CancellationToken cancellationToken)
    {
        (GitPullRequest pullRequest, PullRequestLocation location) = await PullRequestLookup.FindAsync(client, pullRequestId, cancellationToken);
        using IDisposable editLock = await PostLock.AcquireAsync(organizationUrl, $"comment-edit:{pullRequestId}:{threadId}:{commentId}", cancellationToken);
        IReadOnlyList<GitPullRequestCommentThread> threads = await AzureDevOpsCall.RunAsync(
            () => client.GetThreadsAsync(location, cancellationToken),
            cancellationToken);
        GitPullRequestCommentThread thread = threads.FirstOrDefault(candidate => candidate.Id == threadId && candidate.IsDeleted != true)
            ?? throw WriteException.NotFound(
                "threadNotFound",
                $"Pull request {pullRequestId} has no thread {threadId}. Read the pull request to find its thread IDs.");
        Comment comment = thread.Comments?.FirstOrDefault(candidate => candidate.Id == commentId && candidate.IsDeleted != true)
            ?? throw WriteException.NotFound(
                "commentNotFound",
                $"Thread {threadId} of pull request {pullRequestId} has no comment {commentId}. Read the pull request to find its comment IDs.");
        Person author = await GetAuthorAsync(cancellationToken);
        string previous = comment.Content ?? string.Empty;
        CheckAuthor(comment.Author?.Id, author);
        CheckUnchanged(previous);
        string text = Compose(draft, author, previous);
        var document = new EditedCommentDocument(
            OutcomeOf(draft, previous, text),
            "pullRequest",
            pullRequestId,
            threadId,
            commentId,
            PullRequestLookup.BrowserUrl(organizationUrl, location, threadId),
            previous,
            text,
            author.DisplayName)
        {
            TargetTitle = pullRequest.Title,
            Thread = PullRequestThreadDocument.Of(thread)
        };
        if (document.Outcome == CommentEditOutcomes.Updated)
        {
            await AzureDevOpsCall.RunAsync(
                () => client.UpdateCommentAsync(location, threadId, commentId, text, cancellationToken),
                cancellationToken);
        }

        return document;
    }

    public async Task<EditedCommentDocument> EditWorkItemCommentAsync(
        IWorkItemCommentClient client,
        int workItemId,
        int commentId,
        CommentDraft draft,
        CancellationToken cancellationToken)
    {
        WriteException notFound = WriteException.NotFound("workItemNotFound", $"Work item {workItemId} was not found or the token cannot read it.");
        WorkItemTarget workItem = await AzureDevOpsCall.RunAsync(() => client.GetWorkItemAsync(workItemId, cancellationToken), cancellationToken, notFound);
        string project = string.IsNullOrWhiteSpace(workItem.Project) ? throw notFound : workItem.Project;
        using IDisposable editLock = await PostLock.AcquireAsync(organizationUrl, $"comment-edit:wi:{workItemId}:{commentId}", cancellationToken);
        IReadOnlyList<WorkItemComment> comments = await AzureDevOpsCall.RunAsync(
            () => client.GetCommentsAsync(project, workItemId, cancellationToken),
            cancellationToken);
        WorkItemComment comment = comments.FirstOrDefault(candidate => candidate.Id == commentId && !candidate.IsDeleted)
            ?? throw WriteException.NotFound(
                "commentNotFound",
                $"Work item {workItemId} has no comment {commentId}. Read the work item to find its comment IDs.");
        Person author = await GetAuthorAsync(cancellationToken);
        string previous = comment.Text ?? string.Empty;
        CheckAuthor(comment.AuthorId?.ToString(), author);
        CheckUnchanged(previous);
        string text = Compose(draft, author, previous);
        var document = new EditedCommentDocument(
            OutcomeOf(draft, previous, text),
            "workItem",
            workItemId,
            ThreadId: null,
            commentId,
            new Uri(organizationUrl, $"{Uri.EscapeDataString(project)}/_workitems/edit/{workItemId}"),
            previous,
            text,
            author.DisplayName)
        {
            TargetTitle = workItem.Title
        };
        if (document.Outcome == CommentEditOutcomes.Updated)
        {
            await AzureDevOpsCall.RunAsync(
                () => client.UpdateCommentAsync(project, workItemId, commentId, text, cancellationToken),
                cancellationToken);
        }

        return document;
    }

    private Task<Person> GetAuthorAsync(CancellationToken cancellationToken) =>
        AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);

    private void CheckUnchanged(string previous)
    {
        if (approvedPrevious is not null && !Same(approvedPrevious, previous.ReplaceLineEndings("\n")))
        {
            throw new WriteException(
                "azureDevOps",
                "commentChanged",
                "The comment changed after you approved the edit, so it was not edited. Read it again and ask for the edit again.",
                ExitCodes.Error);
        }
    }

    private static void CheckAuthor(string? authorId, Person author)
    {
        if (!Guid.TryParse(authorId, out Guid id) || id != author.Id)
        {
            throw new WriteException(
                "azureDevOps",
                "notYourComment",
                $"Only its author can edit a comment, and this one is not by {author.DisplayName}, whom the token belongs to.",
                ExitCodes.Error);
        }
    }

    private static string OutcomeOf(CommentDraft draft, string previous, string text) =>
        Same(previous, text) ? CommentEditOutcomes.Unchanged
        : draft.DryRun ? CommentEditOutcomes.Preview
        : CommentEditOutcomes.Updated;

    /// <summary>Azure DevOps may store line endings its own way, which is no change of the text.</summary>
    private static bool Same(string previous, string text) =>
        previous.ReplaceLineEndings("\n").TrimEnd() == text.TrimEnd();

    /// <summary>The body, the footer when the draft names an agent, and the marker the comment carried.</summary>
    internal static string Compose(CommentDraft draft, Person author, string previous)
    {
        string text = draft.Body + (draft.Agent is null ? string.Empty : CommentComposer.Footer(draft.Agent, author.DisplayName));
        return Marker(previous) is { } marker ? $"{text}\n\n{marker}" : text;
    }

    /// <summary>The comment's hidden <c>&lt;!-- ado-write:KEY --&gt;</c> line, or null when it has none.</summary>
    private static string? Marker(string text) =>
        text.ReplaceLineEndings("\n").Split('\n').LastOrDefault(line => line.StartsWith(CommentMarker.Prefix, StringComparison.Ordinal) && line.EndsWith("-->", StringComparison.Ordinal));
}
