using System.Text.Json.Serialization;

namespace AdoWrite.Comments;

/// <summary>
/// The result of one comment command. <see cref="Outcome"/> is <c>created</c>, <c>duplicate</c> (an
/// earlier comment carries the same key, so nothing was posted) or <c>preview</c> (a dry run). Only a
/// preview carries <see cref="Text"/>. <see cref="Attachments"/> lists the uploaded files; a reused one
/// was already uploaded with the same name and content, for example by a run that did not finish.
/// <see cref="MarkerKept"/> is false when Azure DevOps dropped the
/// hidden marker, so a retry could not detect this comment. <see cref="ActingAs"/> is the display
/// name of the token owner, whom the comment is posted as. A duplicate carries a <see cref="Notice"/>
/// when the earlier comment's footer differs from the one this command asked for.
/// </summary>
public sealed record PostedCommentDocument(
    string Outcome,
    string Target,
    int TargetId,
    int? ThreadId,
    int? CommentId,
    Uri? Url,
    CommentAnchorDocument? Anchor,
    IReadOnlyList<MentionDocument> Mentions,
    IReadOnlyList<AttachmentDocument> Attachments,
    string Key,
    string ActingAs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MarkerKept = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Notice = null)
{
    /// <summary>The title of the pull request or work item the comment is on.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetTitle { get; init; }

    /// <summary>The thread a reply goes to, as it was before the reply.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PullRequestThreadDocument? Thread { get; init; }

    /// <summary>
    /// With <c>--resolved</c>: the thread's status after the command, <c>fixed</c> when it was resolved, and
    /// before it. A new thread starts <c>active</c>; a preview of a new thread has no previous status.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreadStatus { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousThreadStatus { get; init; }
}

/// <summary>The lines a pull-request comment is attached to. <see cref="Side"/> is <c>right</c> (new) or <c>left</c> (old).</summary>
public sealed record CommentAnchorDocument(string FilePath, string Side, int StartLine, int EndLine, int IterationId);

/// <summary>A person as the caller named them, the identity it resolved to, and that person's name when Azure DevOps gave it.</summary>
public sealed record MentionDocument(
    string Input,
    Guid Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayName = null);

public static class CommentOutcomes
{
    public const string Created = "created";
    public const string Duplicate = "duplicate";
    public const string Preview = "preview";
}

public static class CommentKinds
{
    public const string PullRequestComment = "pullRequestComment";
    public const string PullRequestReply = "pullRequestReply";
    public const string WorkItemComment = "workItemComment";
}
