using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AdoWrite.AzureDevOps;

namespace AdoWrite.Comments;

/// <summary>
/// Turns a draft into the Markdown that is posted: mentions, the body, the attached files, a visible
/// footer naming the agent and the person it posts for when the draft names an agent, and a hidden marker that lets a retry find the
/// comment instead of posting it twice. Mentions are resolved before anything is uploaded, so a bad
/// mention leaves no orphaned files.
/// </summary>
internal sealed class CommentComposer(IPeopleDirectory people)
{
    /// <summary>The token owner: the comments are posted as them, and earlier posts are theirs.</summary>
    public Task<Person> GetAuthorAsync(CancellationToken cancellationToken) =>
        AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);

    /// <summary>A dry run uploads nothing; its links name the files instead of pointing at them.</summary>
    public async Task<ComposedComment> ComposeAsync(
        CommentDraft draft,
        string key,
        Person author,
        Func<Task<IReadOnlyList<AttachmentLink>>> uploadAsync,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MentionDocument> mentions = await ResolvePeopleAsync(people, draft.Mentions, "mention", cancellationToken);
        IReadOnlyList<AttachmentLink> links = draft.DryRun || draft.Attachments.Count == 0
            ? draft.Attachments.Select(file => new AttachmentLink(file, null, Reused: false)).ToArray()
            : await uploadAsync();
        return new ComposedComment(
            Render(draft, mentions, links, author.DisplayName, key),
            mentions,
            links.Select(link => link.ToDocument()).ToArray());
    }

    /// <summary>
    /// People named by a <paramref name="role"/> option, <c>mention</c> or <c>reviewer</c>: an identity ID
    /// is used as given, with the person's name when Azure DevOps can say it; anything else must match
    /// exactly one active person. The names let the approval window show who is notified. A person named
    /// twice, for example by mail address and by ID, is kept once, the first time.
    /// </summary>
    public static async Task<IReadOnlyList<MentionDocument>> ResolvePeopleAsync(
        IPeopleDirectory people,
        IReadOnlyList<string> inputs,
        string role,
        CancellationToken cancellationToken)
    {
        var resolved = new List<MentionDocument>(inputs.Count);
        foreach (string input in inputs)
        {
            if (Guid.TryParse(input, out Guid id))
            {
                if (resolved.All(person => person.Id != id))
                {
                    resolved.Add(new MentionDocument(input, id, await DisplayNameAsync(people, id, cancellationToken)));
                }

                continue;
            }

            IReadOnlyList<Person> matches = await AzureDevOpsCall.RunAsync(
                () => people.FindAsync(input, cancellationToken),
                cancellationToken);
            string how = role == "mention" ? "Mention" : $"Name each {role}";
            MentionDocument person = matches.Count switch
            {
                1 => new MentionDocument(input, matches[0].Id, matches[0].DisplayName),
                0 => throw WriteException.Rejected(
                    $"{role}NotFound",
                    $"No active person matches the {role} '{input}'. {how} by mail address or identity ID."),
                _ => throw WriteException.Rejected(
                    $"{role}Ambiguous",
                    $"{matches.Count} people match the {role} '{input}'. {how} by mail address or identity ID.")
            };
            if (resolved.All(earlier => earlier.Id != person.Id))
            {
                resolved.Add(person);
            }
        }

        return resolved;
    }

    /// <summary>The name of the person with this ID; null when it can't be read, which never stops the write.</summary>
    private static async Task<string?> DisplayNameAsync(IPeopleDirectory people, Guid id, CancellationToken cancellationToken)
    {
        try
        {
            return (await AzureDevOpsCall.RunAsync(() => people.GetAsync(id, cancellationToken), cancellationToken))?.DisplayName;
        }
        catch (WriteException)
        {
            return null;
        }
    }

    private static string Render(
        CommentDraft draft,
        IReadOnlyList<MentionDocument> mentions,
        IReadOnlyList<AttachmentLink> links,
        string onBehalfOf,
        string key)
    {
        var text = new StringBuilder();
        if (mentions.Count > 0)
        {
            text.AppendJoin(' ', mentions.Select(mention => $"@<{mention.Id.ToString("D").ToUpperInvariant()}>"));
            text.Append("\n\n");
        }

        text.Append(draft.Body);
        if (links.Count > 0)
        {
            text.Append('\n');
        }

        foreach (AttachmentLink link in links)
        {
            string label = LinkLabel(link.File.Name);
            // Parentheses would end the Markdown link early, and an absolute URI keeps them unescaped.
            string target = (link.Url?.AbsoluteUri ?? $"attachment:{Uri.EscapeDataString(link.File.Name)}")
                .Replace("(", "%28", StringComparison.Ordinal)
                .Replace(")", "%29", StringComparison.Ordinal);
            text.Append('\n');
            text.Append(link.File.IsImage ? $"![{label}]({target})" : $"📎 [{label}]({target})");
        }

        if (draft.Agent is not null)
        {
            text.Append(Footer(draft.Agent, onBehalfOf));
        }

        text.Append("\n\n");
        text.Append(CommentMarker.Render(key));
        return text.ToString();
    }

    /// <summary>
    /// A file name as link text. Brackets would end the label early, and <c>&lt;</c> as an entity keeps
    /// a name such as <c>&lt;!-- ado-write:KEY --&gt;</c> from planting the marker of another post.
    /// </summary>
    private static string LinkLabel(string name) =>
        name.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal);

    private const string FooterStart = "\n\n---\n🤖 *Posted by ";

    /// <summary>The names sit inside <c>*…*</c>, so their own emphasis marks are escaped and shown as typed.</summary>
    internal static string Footer(string agent, string onBehalfOf) =>
        $"{FooterStart}{EscapeEmphasis(agent)} on behalf of {EscapeEmphasis(onBehalfOf)}*";

    internal static string EscapeEmphasis(string name) =>
        name.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("*", "\\*", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>
    /// The notice for a duplicate whose earlier comment has another footer than <paramref name="draft"/>
    /// would add (none where one was asked for, another agent, or one where none was asked for), else null.
    /// The key leaves the footer out on purpose, so a retry never posts twice.
    /// </summary>
    public static string? DuplicateNotice(CommentDraft draft, Person author, string? earlierText)
    {
        bool differs = draft.Agent is null
            ? earlierText?.Contains(FooterStart, StringComparison.Ordinal) == true
            : earlierText?.Contains(Footer(draft.Agent, author.DisplayName), StringComparison.Ordinal) != true;
        return differs
            ? "An earlier comment of yours carries the same key, so nothing was posted. Its footer differs from the one this command asked for with --agent. To post it again with that footer, pass a new --key."
            : null;
    }
}

internal sealed record ComposedComment(
    string Text,
    IReadOnlyList<MentionDocument> Mentions,
    IReadOnlyList<AttachmentDocument> Attachments);

/// <summary>The hidden <c>&lt;!-- ado-write:KEY --&gt;</c> line at the end of every posted comment.</summary>
internal static partial class CommentMarker
{
    public const string Prefix = "<!-- ado-write:";

    public static string Render(string key) => $"{Prefix}{key} -->";

    /// <summary>The attachment comment that ties a work-item attachment to the post with <paramref name="key"/> and to the file's content.</summary>
    public static string AttachmentTag(string key, CommentAttachment file) => $"ado-write:{key} sha256:{file.Sha256}";

    public static bool Marks(string? text, string key) =>
        text?.Contains(Render(key), StringComparison.Ordinal) == true;

    public static bool IsValidKey(string key) => KeyPattern().IsMatch(key);

    /// <summary>
    /// A key derived from the parts of a write. Each part is length-prefixed, so text moving from one part
    /// to the next cannot produce the same key.
    /// </summary>
    public static string Hash(IEnumerable<string> parts)
    {
        string identity = string.Concat(parts.Select(part => $"{part.Length}:{part}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
    }

    /// <summary>Colons let a caller namespace keys, such as <c>refine-it:123:r2</c>; nothing can close the HTML comment.</summary>
    [GeneratedRegex("^[A-Za-z0-9._:-]{1,64}$")]
    private static partial Regex KeyPattern();
}
