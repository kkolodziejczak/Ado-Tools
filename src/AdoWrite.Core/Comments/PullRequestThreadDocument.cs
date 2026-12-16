using System.Text.RegularExpressions;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoWrite.Comments;

/// <summary>
/// A pull-request thread as a write that acts on it shows it: the lines it is attached to, how many
/// comments people wrote in it, and the first and last of them, each cut to
/// <see cref="ThreadCommentDocument.MaxTextLength"/> characters. <see cref="Last"/> is null when the
/// thread has only one comment.
/// </summary>
public sealed record PullRequestThreadDocument(
    CommentAnchorDocument? Anchor,
    int CommentCount,
    ThreadCommentDocument? First,
    ThreadCommentDocument? Last)
{
    /// <summary>
    /// The thread's comments without deleted ones and without the notes Azure DevOps writes itself, such
    /// as a status change.
    /// </summary>
    internal static PullRequestThreadDocument Of(GitPullRequestCommentThread thread)
    {
        Comment[] written = [.. (thread.Comments ?? [])
            .Where(comment => comment.IsDeleted != true && comment.CommentType != CommentType.System)
            .OrderBy(comment => comment.PublishedDate)
            .ThenBy(comment => comment.Id)];
        return new(
            AnchorOf(thread),
            written.Length,
            written.Length > 0 ? ThreadCommentDocument.Of(written[0]) : null,
            written.Length > 1 ? ThreadCommentDocument.Of(written[^1]) : null);
    }

    /// <summary>The lines a thread is attached to, as Azure DevOps stored them; null for a general thread.</summary>
    internal static CommentAnchorDocument? AnchorOf(GitPullRequestCommentThread thread)
    {
        CommentThreadContext? context = thread.ThreadContext;
        bool right = context?.RightFileStart is not null;
        CommentPosition? start = right ? context!.RightFileStart : context?.LeftFileStart;
        CommentPosition? end = right ? context!.RightFileEnd : context?.LeftFileEnd;
        return context?.FilePath is null || start is null || end is null
            ? null
            : new CommentAnchorDocument(
                context.FilePath,
                right ? LineSelection.Right : LineSelection.Left,
                start.Line,
                end.Line,
                thread.PullRequestThreadContext?.IterationContext?.SecondComparingIteration ?? 0);
    }
}

/// <summary>One comment of a thread: its author's name and the start of its text on one line.</summary>
public sealed partial record ThreadCommentDocument(string Author, string Text)
{
    public const int MaxTextLength = 100;

    internal static ThreadCommentDocument Of(Comment comment) =>
        new(comment.Author?.DisplayName ?? comment.Author?.Id ?? "unknown", Excerpt(comment.Content ?? string.Empty));

    /// <summary>
    /// The text without HTML comments, such as ado-write's duplicate marker, on one line, and cut with
    /// an ellipsis when it is longer than <see cref="MaxTextLength"/>.
    /// </summary>
    private static string Excerpt(string content)
    {
        string text = Whitespace().Replace(HtmlComment().Replace(content, " "), " ").Trim();
        return text.Length <= MaxTextLength ? text : text[..MaxTextLength].TrimEnd() + "…";
    }

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
