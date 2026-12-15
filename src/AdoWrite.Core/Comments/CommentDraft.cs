using System.Globalization;
using System.Text.RegularExpressions;

namespace AdoWrite.Comments;

/// <summary>
/// What the agent asked to post, validated before any Azure DevOps call. <see cref="Key"/> is the
/// caller's duplicate key; without one, the target and content derive it, so an identical retry is
/// recognised as the same comment. <see cref="Agent"/> is null when the comment names no AI agent.
/// </summary>
public sealed partial record CommentDraft(
    string Body,
    string? Agent,
    IReadOnlyList<string> Mentions,
    string? Key,
    bool DryRun,
    IReadOnlyList<CommentAttachment> Attachments)
{
    /// <summary>For the approval window's post of a line comment: the iteration the person approved it on.</summary>
    public int? ApprovedIterationId { get; init; }

    private const int MaxAgentLength = 64;
    private const int MaxMentions = 20;

    public static CommentDraft Create(
        string? body,
        string? agent,
        IReadOnlyList<string> mentions,
        string? key,
        bool dryRun,
        IReadOnlyList<CommentAttachment>? attachments = null)
    {
        string normalizedBody = TrimBlankLines((body ?? string.Empty).ReplaceLineEndings("\n"));
        if (normalizedBody.Length == 0)
        {
            throw WriteException.Rejected("bodyRequired", "The comment body is empty.");
        }

        if (normalizedBody.Contains(CommentMarker.Prefix, StringComparison.Ordinal))
        {
            throw WriteException.Rejected("invalidBody", "The comment body must not contain an ado-write marker.");
        }

        string? normalizedAgent = CheckAgent(agent);

        string[] normalizedMentions = mentions
            .Select(mention => mention.Trim())
            .Where(mention => mention.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedMentions.Length > MaxMentions || normalizedMentions.Any(mention => mention.Any(char.IsWhiteSpace)))
        {
            throw WriteException.Rejected(
                "invalidMention",
                $"Mention up to {MaxMentions} people, each by mail address or identity ID.");
        }

        string? normalizedKey = key?.Trim();
        if (normalizedKey is not null && !CommentMarker.IsValidKey(normalizedKey))
        {
            throw WriteException.Rejected(
                "invalidKey",
                "--key must be 1 to 64 letters, digits, dots, colons, dashes or underscores.");
        }

        IReadOnlyList<CommentAttachment> files = attachments ?? [];
        if (files.Count > CommentAttachment.MaxFiles
            || files.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
        {
            throw WriteException.Rejected(
                "invalidAttachments",
                $"Attach up to {CommentAttachment.MaxFiles} files with distinct file names.");
        }

        return new CommentDraft(normalizedBody, normalizedAgent, normalizedMentions, normalizedKey, dryRun, files);
    }

    /// <summary>
    /// The duplicate key: the caller's, or a hash of the target, the mentions, the attached files and the body. A key names
    /// one comment per pull request or work item. Each hashed part is length-prefixed, so text moving
    /// between the mentions and the body cannot produce the same key.
    /// </summary>
    public string KeyFor(params object?[] target)
    {
        if (Key is not null)
        {
            return Key;
        }

        // Files join the key only when there are some, so a comment without files keeps the key it had
        // before attachments existed.
        IEnumerable<string> files = Attachments.Count == 0
            ? []
            : Attachments.Select(file => $"{file.Name}|{file.Sha256}").Prepend($"files:{Attachments.Count}");
        return CommentMarker.Hash(target.Select(part => part?.ToString() ?? string.Empty)
            .Append(Mentions.Count.ToString(CultureInfo.InvariantCulture))
            .Concat(Mentions.Select(mention => mention.ToLowerInvariant()))
            .Concat(files)
            .Append(Body));
    }

    /// <summary>Drops blank lines around the text and trailing spaces, but keeps the first line's indentation, which Markdown can need.</summary>
    private static string TrimBlankLines(string text)
    {
        string trimmed = text.TrimEnd();
        int firstLine = 0;
        for (int index = 0; index < trimmed.Length && char.IsWhiteSpace(trimmed[index]); index++)
        {
            if (trimmed[index] == '\n')
            {
                firstLine = index + 1;
            }
        }

        return trimmed[firstLine..];
    }

    /// <summary>
    /// The <c>--agent</c> name, trimmed, or null when none is given. It goes into a visible footer, so it
    /// is refused when it could break out of the footer's emphasis or plant a marker.
    /// </summary>
    internal static string? CheckAgent(string? agent)
    {
        string? normalized = agent?.Trim();
        return normalized is null || (normalized.Length is > 0 and <= MaxAgentLength && AgentPattern().IsMatch(normalized))
            ? normalized
            : throw WriteException.Rejected(
                "invalidAgent",
                $"--agent names the AI agent and model that wrote it, for example \"Claude Opus 5.5\". Use up to {MaxAgentLength} letters, digits, spaces and . - _ ( ) + /.");
    }

    [GeneratedRegex(@"^[\p{L}\p{N} ._()+/-]+$")]
    private static partial Regex AgentPattern();
}
