using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Commands;
using AdoWrite.Reviews;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoWrite.Comments;

/// <summary>The lines a caller asked to comment on. <see cref="Side"/> is <c>right</c> (new) or <c>left</c> (old).</summary>
public sealed record LineSelection(string FilePath, int StartLine, int EndLine, string Side)
{
    public const string Right = "right";
    public const string Left = "left";
}

/// <summary>
/// Posts pull-request comments: a new thread, general or attached to lines, or a reply in an existing
/// thread. Every post first looks for an earlier comment of the signed-in user with the same key
/// anywhere in the pull request and returns it instead, before the lines are resolved again, so a
/// retry after a later push still finds the comment.
/// </summary>
internal sealed class PullRequestCommenter(IPullRequestCommentClient client, IPeopleDirectory people, Uri organizationUrl)
{
    private const string Target = "pullRequest";

    private readonly CommentComposer _composer = new(people);

    /// <summary>A new thread, left active. With <paramref name="lines"/> it is attached to them in the latest iteration.</summary>
    public async Task<PostedCommentDocument> CommentAsync(
        int pullRequestId,
        LineSelection? lines,
        CommentDraft draft,
        CancellationToken cancellationToken) =>
        (await CommentAsync(pullRequestId, lines, draft, resolved: false, cancellationToken)).Results.Single();

    /// <summary>
    /// A new thread. With <paramref name="lines"/> it is attached to them in the latest iteration. With
    /// <paramref name="resolved"/> it is resolved right after it is created, so it never waits for an
    /// answer; a comment an earlier run already posted gets its thread resolved, unless it already is.
    /// </summary>
    public async Task<WriteOutcome<PostedCommentDocument>> CommentAsync(
        int pullRequestId,
        LineSelection? lines,
        CommentDraft draft,
        bool resolved,
        CancellationToken cancellationToken)
    {
        (GitPullRequest pullRequest, PullRequestLocation location) = await PullRequestLookup.FindAsync(client, pullRequestId, cancellationToken);
        string key = draft.KeyFor(Target, pullRequestId, lines?.FilePath, lines?.Side, lines?.StartLine, lines?.EndLine);
        IDisposable postLock = await PostLock.AcquireAsync(organizationUrl, key, cancellationToken);
        using var releasePostLock = new LockRelease(postLock);
        Person author = await _composer.GetAuthorAsync(cancellationToken);
        if (FindMarked(await GetThreadsAsync(location, cancellationToken), key, author) is { } earlier)
        {
            PostedCommentDocument duplicate = Result(CommentOutcomes.Duplicate, pullRequest, location, earlier.Thread.Id, earlier.Comment.Id, PullRequestThreadDocument.AnchorOf(earlier.Thread), key, author) with
            {
                Notice = CommentComposer.DuplicateNotice(draft, author, earlier.Comment.Content)
            };
            if (!resolved)
            {
                return new([duplicate]);
            }

            // Nothing is posted any more, so the comment's lock goes before the thread's, which 'pr thread
            // resolve' and 'unresolve' take too: they never both decide from the same old status.
            releasePostLock.Release();
            using IDisposable statusLock = await PostLock.AcquireAsync(organizationUrl, $"thread-status:{pullRequestId}:{earlier.Thread.Id}", cancellationToken);
            CommentThreadStatus status = (await GetThreadsAsync(location, cancellationToken)).FirstOrDefault(thread => thread.Id == earlier.Thread.Id)?.Status ?? earlier.Thread.Status;
            return await ResolveAsync(location, earlier.Thread.Id, status, duplicate, draft.DryRun, cancellationToken);
        }

        LineAnchor? anchor = lines is null ? null : await AnchorAsync(location, lines, draft.ApprovedIterationId, cancellationToken);
        ComposedComment comment = await _composer.ComposeAsync(
            draft,
            key,
            author,
            () => UploadAsync(location, draft.Attachments, cancellationToken),
            cancellationToken);
        if (draft.DryRun)
        {
            PostedCommentDocument preview = Result(CommentOutcomes.Preview, pullRequest, location, null, null, anchor?.Document, key, author, comment);
            return new([resolved ? preview with { ThreadStatus = ThreadStatuses.NameOf(CommentThreadStatus.Fixed) } : preview]);
        }

        GitPullRequestCommentThread created = await AzureDevOpsCall.RunAsync(
            () => client.CreateThreadAsync(location, NewThread(comment.Text, anchor), cancellationToken),
            cancellationToken);
        Comment? first = created.Comments?.FirstOrDefault();
        PostedCommentDocument posted = Result(
            CommentOutcomes.Created,
            pullRequest,
            location,
            created.Id,
            first?.Id,
            anchor?.Document,
            key,
            author,
            comment,
            markerKept: CommentMarker.Marks(first?.Content, key));
        return resolved
            ? await ResolveAsync(location, created.Id, CommentThreadStatus.Active, posted, dryRun: false, cancellationToken)
            : new([posted]);
    }

    /// <summary>
    /// Resolves the thread of a posted comment, unless it already is. The comment stays posted when the
    /// status can't be set, so the result is partial and the error says why; running the command again
    /// finds the comment and only resolves its thread.
    /// </summary>
    private async Task<WriteOutcome<PostedCommentDocument>> ResolveAsync(
        PullRequestLocation location,
        int threadId,
        CommentThreadStatus previous,
        PostedCommentDocument comment,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        PostedCommentDocument WithStatus(CommentThreadStatus status) =>
            comment with { ThreadStatus = ThreadStatuses.NameOf(status), PreviousThreadStatus = ThreadStatuses.NameOf(previous) };

        if (ThreadStatuses.IsResolved(previous))
        {
            return new([WithStatus(previous)]);
        }

        if (dryRun)
        {
            return new([WithStatus(CommentThreadStatus.Fixed)]);
        }

        try
        {
            await AzureDevOpsCall.RunAsync(
                () => client.UpdateThreadStatusAsync(location, threadId, CommentThreadStatus.Fixed, cancellationToken),
                cancellationToken);
        }
        catch (WriteException exception)
        {
            return new([WithStatus(previous)], exception.ToError());
        }
        catch (OperationCanceledException)
        {
            // The whole command's time ran out during the status change, which may still have reached Azure DevOps.
            return new([WithStatus(previous)], new SearchError("azureDevOps", null, "timeout", WriteException.TimeoutMessage, true));
        }

        return new([WithStatus(CommentThreadStatus.Fixed)]);
    }

    /// <summary>A reply to the first comment of an existing thread, so a conversation keeps one thread.</summary>
    public async Task<PostedCommentDocument> ReplyAsync(
        int pullRequestId,
        int threadId,
        CommentDraft draft,
        CancellationToken cancellationToken)
    {
        (GitPullRequest pullRequest, PullRequestLocation location) = await PullRequestLookup.FindAsync(client, pullRequestId, cancellationToken);
        string key = draft.KeyFor("pullRequestReply", pullRequestId, threadId);
        using IDisposable postLock = await PostLock.AcquireAsync(organizationUrl, key, cancellationToken);
        IReadOnlyList<GitPullRequestCommentThread> threads = await GetThreadsAsync(location, cancellationToken);
        GitPullRequestCommentThread thread = threads.FirstOrDefault(candidate => candidate.Id == threadId && candidate.IsDeleted != true)
            ?? throw WriteException.NotFound(
                "threadNotFound",
                $"Pull request {pullRequestId} has no thread {threadId}. Read the pull request to find its thread IDs.");
        Person author = await _composer.GetAuthorAsync(cancellationToken);
        if (FindMarked(threads, key, author) is { } earlier)
        {
            return Result(CommentOutcomes.Duplicate, pullRequest, location, earlier.Thread.Id, earlier.Comment.Id, PullRequestThreadDocument.AnchorOf(earlier.Thread), key, author) with
            {
                Notice = CommentComposer.DuplicateNotice(draft, author, earlier.Comment.Content),
                Thread = PullRequestThreadDocument.Of(earlier.Thread)
            };
        }

        PullRequestThreadDocument repliedTo = PullRequestThreadDocument.Of(thread);

        ComposedComment comment = await _composer.ComposeAsync(
            draft,
            key,
            author,
            () => UploadAsync(location, draft.Attachments, cancellationToken),
            cancellationToken);
        if (draft.DryRun)
        {
            return Result(CommentOutcomes.Preview, pullRequest, location, threadId, null, null, key, author, comment) with { Thread = repliedTo };
        }

        var reply = new Comment
        {
            ParentCommentId = RootCommentId(thread),
            Content = comment.Text,
            CommentType = CommentType.Text
        };
        Comment created = await AzureDevOpsCall.RunAsync(
            () => client.CreateCommentAsync(location, threadId, reply, cancellationToken),
            cancellationToken);
        return Result(
            CommentOutcomes.Created,
            pullRequest,
            location,
            threadId,
            created.Id,
            null,
            key,
            author,
            comment,
            markerKept: CommentMarker.Marks(created.Content, key)) with
        { Thread = repliedTo };
    }

    /// <summary>
    /// Uploads the files to the pull request under their hash-prefixed names. A file an earlier,
    /// interrupted run already uploaded is reused, so a retry never uploads it twice.
    /// </summary>
    private async Task<IReadOnlyList<AttachmentLink>> UploadAsync(
        PullRequestLocation location,
        IReadOnlyList<CommentAttachment> files,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<Attachment> existing = await AzureDevOpsCall.RunAsync(
            () => client.GetAttachmentsAsync(location, cancellationToken),
            cancellationToken);
        var links = new List<AttachmentLink>(files.Count);
        foreach (CommentAttachment file in files)
        {
            Attachment? earlier = existing.FirstOrDefault(attachment =>
                string.Equals(attachment.DisplayName, file.StoredName, StringComparison.Ordinal) && attachment.Url is not null);
            if (earlier is not null)
            {
                links.Add(new AttachmentLink(file, new Uri(earlier.Url), Reused: true));
                continue;
            }

            Attachment uploaded = await AzureDevOpsCall.RunAsync(
                async () =>
                {
                    await using Stream content = await file.OpenVerifiedAsync(cancellationToken);
                    return await client.UploadAttachmentAsync(location, file.StoredName, content, cancellationToken);
                },
                cancellationToken);
            links.Add(new AttachmentLink(file, new Uri(uploaded.Url), Reused: false));
        }

        return links;
    }

    private Task<IReadOnlyList<GitPullRequestCommentThread>> GetThreadsAsync(PullRequestLocation location, CancellationToken cancellationToken) =>
        AzureDevOpsCall.RunAsync(() => client.GetThreadsAsync(location, cancellationToken), cancellationToken);

    /// <summary>
    /// Attaches the selection to the latest iteration, compared with the common commit as the pull
    /// request's "all changes" view shows it. The file must be changed by the pull request and have the
    /// selected lines on the chosen side.
    /// </summary>
    /// <param name="approvedIteration">The iteration the person approved the comment on, if it was approved; another one refuses it.</param>
    private async Task<LineAnchor> AnchorAsync(PullRequestLocation location, LineSelection lines, int? approvedIteration, CancellationToken cancellationToken)
    {
        IReadOnlyList<GitPullRequestIteration> iterations = await AzureDevOpsCall.RunAsync(
            () => client.GetIterationsAsync(location, cancellationToken),
            cancellationToken);
        GitPullRequestIteration latest = iterations.Where(iteration => iteration.Id is not null).MaxBy(iteration => iteration.Id)
            ?? throw WriteException.Rejected("noIterations", $"Pull request {location.PullRequestId} has no iterations to comment on.");
        int iterationId = latest.Id!.Value;
        if (approvedIteration is { } approved && approved != iterationId)
        {
            throw WriteException.Rejected(
                "iterationChanged",
                $"Pull request {location.PullRequestId} got new changes (iteration {iterationId}) after you approved the comment on iteration {approved}, so nothing was posted. Ask for it again.");
        }

        IReadOnlyList<GitPullRequestChange> changes = await AzureDevOpsCall.RunAsync(
            () => client.GetChangesAsync(location, iterationId, cancellationToken),
            cancellationToken);
        GitPullRequestChange change = changes.FirstOrDefault(candidate => string.Equals(candidate.Item?.Path, lines.FilePath, StringComparison.Ordinal))
            ?? throw WriteException.Rejected(
                "fileNotInPullRequest",
                $"{lines.FilePath} is not changed by pull request {location.PullRequestId}. Attach the comment to a changed file, or leave a general comment without --file.");
        bool right = lines.Side == LineSelection.Right;
        RejectMissingSide(change, lines, right);

        string? commitId = right ? latest.SourceRefCommit?.CommitId : latest.CommonRefCommit?.CommitId;
        if (string.IsNullOrEmpty(commitId))
        {
            throw WriteException.Rejected("iterationUnavailable", $"Azure DevOps did not say which commit iteration {iterationId} compares.");
        }

        string path = right ? lines.FilePath : change.OriginalPath ?? lines.FilePath;
        string text = await AzureDevOpsCall.RunAsync(
            () => client.GetFileTextAsync(location, path, commitId, cancellationToken),
            cancellationToken);
        string[] fileLines = SplitLines(text);
        if (lines.EndLine > fileLines.Length)
        {
            throw WriteException.Rejected(
                "lineOutOfRange",
                $"{path} has {fileLines.Length} lines on the {lines.Side} side, so lines {lines.StartLine}-{lines.EndLine} are outside it.");
        }

        return new LineAnchor(
            new CommentAnchorDocument(lines.FilePath, lines.Side, lines.StartLine, lines.EndLine, iterationId),
            change.ChangeTrackingId,
            fileLines[lines.EndLine - 1].Length + 1);
    }

    private static void RejectMissingSide(GitPullRequestChange change, LineSelection lines, bool right)
    {
        if (right && change.ChangeType.HasFlag(VersionControlChangeType.Delete))
        {
            throw WriteException.Rejected("lineSideUnavailable", $"{lines.FilePath} is deleted by the pull request, so only --side left has lines.");
        }

        if (!right && change.ChangeType.HasFlag(VersionControlChangeType.Add))
        {
            throw WriteException.Rejected("lineSideUnavailable", $"{lines.FilePath} is added by the pull request, so only --side right has lines.");
        }
    }

    /// <summary>
    /// Lines as Azure DevOps numbers them: split at line feeds only, so a form feed or Unicode line
    /// separator inside a line does not shift the numbers. A final line feed ends the last line.
    /// </summary>
    private static string[] SplitLines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        string[] lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        return lines.Length > 1 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>Only the signed-in user's own comments count, so a person quoting the marker cannot stand in for a post.</summary>
    private static (GitPullRequestCommentThread Thread, Comment Comment)? FindMarked(
        IEnumerable<GitPullRequestCommentThread> threads,
        string key,
        Person author)
    {
        foreach (GitPullRequestCommentThread thread in threads.Where(thread => thread.IsDeleted != true))
        {
            Comment? marked = thread.Comments?.FirstOrDefault(comment =>
                comment.IsDeleted != true
                && Guid.TryParse(comment.Author?.Id, out Guid authorId)
                && authorId == author.Id
                && CommentMarker.Marks(comment.Content, key));
            if (marked is not null)
            {
                return (thread, marked);
            }
        }

        return null;
    }

    private static GitPullRequestCommentThread NewThread(string text, LineAnchor? anchor)
    {
        var thread = new GitPullRequestCommentThread
        {
            Comments = [new Comment { ParentCommentId = 0, Content = text, CommentType = CommentType.Text }],
            Status = CommentThreadStatus.Active
        };
        if (anchor is null)
        {
            return thread;
        }

        CommentAnchorDocument lines = anchor.Document;
        var start = new CommentPosition { Line = lines.StartLine, Offset = 1 };
        var end = new CommentPosition { Line = lines.EndLine, Offset = anchor.EndOffset };
        thread.ThreadContext = lines.Side == LineSelection.Right
            ? new CommentThreadContext { FilePath = lines.FilePath, RightFileStart = start, RightFileEnd = end }
            : new CommentThreadContext { FilePath = lines.FilePath, LeftFileStart = start, LeftFileEnd = end };
        thread.PullRequestThreadContext = new GitPullRequestCommentThreadContext
        {
            ChangeTrackingId = anchor.ChangeTrackingId,
            // Equal iterations compare the latest iteration with the common commit, which is the
            // version the left-side lines were checked against.
            IterationContext = new CommentIterationContext
            {
                FirstComparingIteration = (short)lines.IterationId,
                SecondComparingIteration = (short)lines.IterationId
            }
        };
        return thread;
    }

    private static short RootCommentId(GitPullRequestCommentThread thread) =>
        thread.Comments?.Where(comment => comment.ParentCommentId == 0).Select(comment => comment.Id).DefaultIfEmpty((short)0).Min() ?? 0;

    private PostedCommentDocument Result(
        string outcome,
        GitPullRequest pullRequest,
        PullRequestLocation location,
        int? threadId,
        int? commentId,
        CommentAnchorDocument? anchor,
        string key,
        Person author,
        ComposedComment? comment = null,
        bool? markerKept = null) =>
        new(
            outcome,
            Target,
            location.PullRequestId,
            threadId,
            commentId,
            PullRequestLookup.BrowserUrl(organizationUrl, location, threadId),
            anchor,
            comment?.Mentions ?? [],
            comment?.Attachments ?? [],
            key,
            author.DisplayName,
            markerKept,
            outcome == CommentOutcomes.Preview ? comment?.Text : null)
        {
            TargetTitle = pullRequest.Title
        };

    private sealed record LineAnchor(CommentAnchorDocument Document, int ChangeTrackingId, int EndOffset);
}

/// <summary>Releases a lock once, early or when disposed.</summary>
internal sealed class LockRelease(IDisposable held) : IDisposable
{
    private IDisposable? _held = held;

    public void Release()
    {
        _held?.Dispose();
        _held = null;
    }

    public void Dispose() => Release();
}
