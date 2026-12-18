using System.Globalization;
using System.Text;
using System.Text.Json;
using AdoWrite.Comments;
using AdoWrite.Pipelines;
using AdoWrite.Reviews;
using AdoWrite.WorkItems;

namespace AdoWrite.Approval;

public enum ScreenTone
{
    Normal,
    Dim,
    Warning,
    Posted,
    Failed,

    /// <summary>The code that posts a write, drawn to stand out.</summary>
    Code,

    /// <summary>A value as it is now, which the write replaces: red.</summary>
    Before,

    /// <summary>The value the write sets: green.</summary>
    After,

    /// <summary>A line of text the write takes out: red on a dark red band.</summary>
    Removed,

    /// <summary>A line of text the write puts in: green on a dark green band.</summary>
    Added
}

/// <summary>A part of a line, drawn in its own tone.</summary>
public sealed record ScreenSpan(string Text, ScreenTone Tone = ScreenTone.Normal);

/// <summary>One line of the window, in parts that each have a tone.</summary>
public sealed record ScreenLine(IReadOnlyList<ScreenSpan> Spans)
{
    public ScreenLine(string text, ScreenTone tone = ScreenTone.Normal)
        : this([new ScreenSpan(text, tone)])
    {
    }

    public string Text => string.Concat(Spans.Select(span => span.Text));

    /// <summary>The line with <paramref name="prefix"/> before it, in the tone of its first part.</summary>
    public ScreenLine Indented(string prefix) => new([new ScreenSpan(prefix, Spans[0].Tone), .. Spans]);

    /// <summary>The line with every part made printable.</summary>
    public ScreenLine Printable() => new([.. Spans.Select(span => span with { Text = ApprovalScreen.Printable(span.Text) })]);
}

/// <summary>The batch a write is shown in: the batch ID, the write's place in it from 0, and every write with its state.</summary>
public sealed record BatchView(string Id, int Index, IReadOnlyList<BatchItemOutcome> Items)
{
    public string Title => $"Batch {Id[..8]}";
}

/// <summary>Where the window is with its one write.</summary>
public enum PromptStage
{
    /// <summary>The dry run is running.</summary>
    Loading,

    /// <summary>The dry run is shown; Enter posts it.</summary>
    Ready,

    /// <summary>The dry run run again before posting differs from the one read, which is shown now; Enter posts it.</summary>
    Changed,

    /// <summary>The write is checked once more and posted.</summary>
    Posting,

    /// <summary>The dry run failed, so the write cannot be posted.</summary>
    PreviewFailed,

    Posted,
    NotPosted,

    /// <summary>The window refused to post before sending anything.</summary>
    Refused
}

/// <summary>
/// The approval window as lines of text: what the write is and where it goes, the dry run, and the
/// keys, which come last so a long text never pushes them off the screen. Every text an agent chose is
/// made printable first, so it cannot move the cursor, clear the screen or reorder what is shown.
/// Pure, so the screen is tested without a console.
/// </summary>
public static class ApprovalScreen
{
    /// <summary>The keys that post or cancel a write whose code is <paramref name="code"/>.</summary>
    public static string PostKeys(string code) => $"To post, type {code} and press Enter.    To cancel, press Esc, then Enter.";

    /// <summary>The keys that post or skip one write of a batch whose code is <paramref name="code"/>.</summary>
    public static string BatchKeys(string code) => $"To post this one, type {code} and press Enter.    To skip it, press Esc, then Enter.";

    public const string CloseKey = "[any key] close";

    /// <param name="preview">The dry-run envelope; null while it loads.</param>
    /// <param name="note">The error of a failed dry run or post, or what a posted write did.</param>
    /// <param name="enterIn">Seconds before the code is shown, while the write is shown to be read first.</param>
    /// <param name="entry">The code to type and what was typed, once the write was read.</param>
    /// <param name="batch">The batch the write is in, whose writes are listed above it; null for a write of its own.</param>
    public static IReadOnlyList<ScreenLine> Render(
        ApprovalRequest request,
        PromptStage stage,
        JsonElement? preview,
        string? note = null,
        int enterIn = 0,
        CodeEntry? entry = null,
        BatchView? batch = null)
    {
        var lines = new List<ScreenLine>
        {
            new(batch is null ? Describe(request, preview) : $"{batch.Title} · write {batch.Index + 1} of {batch.Items.Count}"),
            new($"Organization: {request.Organization}", ScreenTone.Dim),
            new($"Posted as: {(preview is { } envelope ? ApprovalPreview.ActingAs(envelope) : null) ?? "the owner of the token"}", ScreenTone.Dim),
            new($"Requested by: {request.Option("--agent") ?? "an agent that gave no --agent"} · {request.RequestedAtUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}", ScreenTone.Dim),
        };
        if (request.Option("--config") is { } configuration)
        {
            lines.Add(new($"Configuration: {configuration}", ScreenTone.Dim));
        }

        lines.Add(new(string.Empty));
        if (batch is not null)
        {
            lines.AddRange(ItemLines(batch));
            lines.Add(new(string.Empty));
        }

        if (stage == PromptStage.Changed)
        {
            lines.Add(new("It changed since you read it. Read it again before you post.", ScreenTone.Warning));
            lines.Add(new(string.Empty));
        }

        if (stage is PromptStage.Ready or PromptStage.Changed && preview is { } planned && request.Pinned(planned) is null)
        {
            lines.Add(new("Nothing would change: it already exists, is already set, or no build needs a requeue. Posting sends nothing.", ScreenTone.Warning));
            lines.Add(new(string.Empty));
        }

        lines.AddRange(stage switch
        {
            PromptStage.Loading => [new ScreenLine("Running the dry run…", ScreenTone.Dim)],
            PromptStage.PreviewFailed => [new ScreenLine($"The dry run failed, so this write can't be posted: {note}", ScreenTone.Failed)],
            _ when preview is { } shown => ApprovalPreview.Lines(shown).Select(line => line.Indented("  ")),
            _ => []
        });
        lines.Add(new(string.Empty));

        // Repeated next to the keys, so a text longer than the window can't scroll it out of sight.
        string destination = preview is { } where && (ApprovalPreview.Destination(where) ?? ApprovalPreview.EditSummary(where)) is { } detail ? $" · {detail}" : string.Empty;
        lines.Add(new($"{Describe(request, preview)}{destination} · {request.Organization}", ScreenTone.Dim));
        lines.AddRange(stage switch
        {
            PromptStage.Ready or PromptStage.Changed when entry is null =>
                [new ScreenLine($"Read it first: the code to post it shows in {Math.Max(enterIn, 1)}…", ScreenTone.Dim)],
            PromptStage.Ready or PromptStage.Changed => CodeLines(entry, batch is null ? PostKeys(entry.Code) : BatchKeys(entry.Code)),
            PromptStage.Posting => [new ScreenLine("Checking it is unchanged, then posting…", ScreenTone.Dim)],
            PromptStage.Posted => [new ScreenLine($"Done: {note}", ScreenTone.Posted), new ScreenLine(CloseKey)],
            PromptStage.Refused =>
            [
                new ScreenLine($"Not posted: {note}", ScreenTone.Failed),
                new ScreenLine(CloseKey)
            ],
            PromptStage.NotPosted =>
            [
                new ScreenLine($"Not posted, or only partly: {note}", ScreenTone.Failed),
                new ScreenLine("Part of it may have reached Azure DevOps. Check there before you ask for it again.", ScreenTone.Failed),
                new ScreenLine(CloseKey)
            ],
            PromptStage.PreviewFailed => [new ScreenLine(CloseKey)],
            _ => []
        });
        return [.. lines.Select(line => line.Printable())];
    }

    /// <summary>
    /// The code in large digits, the keys, a wrong code typed last, and what is typed now. Nothing here
    /// comes from the agent.
    /// </summary>
    private static IEnumerable<ScreenLine> CodeLines(CodeEntry entry, string keys)
    {
        yield return new(string.Empty);
        foreach (string row in BigDigits.Rows(entry.Code))
        {
            yield return new("  " + row, ScreenTone.Code);
        }

        yield return new(string.Empty);
        if (entry.Wrong is { } wrong)
        {
            yield return new($"Code {wrong} is not {entry.Code}. Type it again.", ScreenTone.Failed);
        }

        int at = keys.IndexOf(entry.Code, StringComparison.Ordinal);
        yield return new([new(keys[..at]), new(entry.Code, ScreenTone.Code), new(keys[(at + entry.Code.Length)..])]);
        yield return new($"Code: {entry.Typed}_" + (entry.CancelArmed ? "    Esc pressed: Enter cancels, any other key goes back." : string.Empty));
    }

    /// <summary>
    /// Every write of the batch with its state, the one shown now marked with <c>&gt;</c>. A write's
    /// description holds the target the agent gave, so it is made printable with the rest.
    /// </summary>
    private static IEnumerable<ScreenLine> ItemLines(BatchView batch)
    {
        int width = batch.Items.Max(item => item.Write.Length);
        return batch.Items.Select((item, index) =>
        {
            string state = index == batch.Index ? "now" : item.State;
            return new ScreenLine(
            [
                new($"{(index == batch.Index ? ">" : " ")} {item.Item,2}  {item.Write.PadRight(width)}    "),
                new(state, state switch
                {
                    "now" => ScreenTone.Warning,
                    BatchItemStates.Posted => ScreenTone.Posted,
                    BatchItemStates.Failed or BatchItemStates.NotPosted => ScreenTone.Failed,
                    _ => ScreenTone.Dim
                })
            ]);
        });
    }

    /// <summary>The window's last screen for a batch: what happened to each write, with why when one wasn't posted.</summary>
    public static IReadOnlyList<ScreenLine> BatchSummary(BatchView batch)
    {
        var lines = new List<ScreenLine>
        {
            new($"{batch.Title} · done: {batch.Items.Count(item => item.State == BatchItemStates.Posted)} of {batch.Items.Count} posted"),
            new(string.Empty)
        };
        foreach ((ScreenLine line, BatchItemOutcome item) in ItemLines(batch with { Index = -1 }).Zip(batch.Items))
        {
            lines.Add(line);
            if (item.Detail is { } detail)
            {
                lines.Add(new($"       {detail}", item.State is BatchItemStates.Posted ? ScreenTone.Dim : ScreenTone.Failed));
            }
        }

        lines.Add(new(string.Empty));
        lines.Add(new("The agent reads this with 'batch show'.", ScreenTone.Dim));
        lines.Add(new(CloseKey));
        return [.. lines.Select(line => line.Printable())];
    }

    /// <summary>A screen with one message, for a write that cannot be shown.</summary>
    public static IReadOnlyList<ScreenLine> Message(string message) =>
        [new(Printable(message), ScreenTone.Failed), new(string.Empty), new(CloseKey)];

    /// <summary>
    /// One line naming the target and what the write does. The target is the ID the dry run resolved,
    /// the same one the write goes to; before the dry run, the ID or URL as given.
    /// </summary>
    public static string Describe(ApprovalRequest request, JsonElement? preview = null)
    {
        string target = (preview is { } envelope ? ResolvedId(envelope) : null) ?? request.Target ?? string.Empty;
        return request.Kind switch
        {
            CommentKinds.PullRequestComment when request.Option("--file") is { } file =>
                $"PR {target} · comment on {file}:{request.Option("--line")}{(request.Flag("--resolved") ? ", resolved" : string.Empty)}",
            CommentKinds.PullRequestComment => $"PR {target} · comment{(request.Flag("--resolved") ? ", resolved" : string.Empty)}",
            CommentKinds.PullRequestReply => $"PR {target} · reply in thread {request.Option("--thread")}",
            ThreadKinds.PullRequestResolve => $"PR {target} · resolve thread {request.Option("--thread")}",
            ThreadKinds.PullRequestUnresolve => $"PR {target} · unresolve thread {request.Option("--thread")}",
            ReviewKinds.PullRequestVote => $"PR {target} · vote {request.Option("--vote")}",
            ReviewKinds.PullRequestRequeue => $"PR {target} · requeue builds",
            CreateKinds.PullRequestCreate => "New pull request",
            PullRequestUpdateKinds.PullRequestUpdate => $"PR {target} · update",
            LifecycleKinds.PullRequestMerge when request.Flag("--auto") => $"PR {target} · merge when ready (auto-complete)",
            LifecycleKinds.PullRequestMerge => $"PR {target} · merge",
            LifecycleKinds.PullRequestAbandon => $"PR {target} · abandon",
            LifecycleKinds.PullRequestReactivate => $"PR {target} · reactivate",
            CommentKinds.WorkItemComment => $"Work item {target} · comment",
            CommentEditKinds.PullRequestCommentUpdate => $"PR {target} · edit comment {request.Option("--comment")} in thread {request.Option("--thread")}",
            CommentEditKinds.WorkItemCommentUpdate => $"Work item {target} · edit comment {request.Option("--comment")}",
            WorkItemKinds.WorkItemCreate => $"New work item · {request.Option("--type")}",
            PipelineKinds.RunCreate => $"Pipeline {target} · start a run on {request.Option("--branch")}",
            PipelineKinds.RunCancel => $"Run {target} · cancel",
            PipelineKinds.StageApprove => $"Run {target} · approve stage {request.Option("--stage")}",
            PipelineKinds.StageReject => $"Run {target} · reject stage {request.Option("--stage")}",
            WorkItemKinds.WorkItemUpdate => $"Work item {target} · update" + (request.Option("--state") is { } state ? $", state {state}" : string.Empty),
            _ => request.Kind
        };
    }

    /// <summary>
    /// The text with every character a terminal draws as nothing or as something else shown as its code,
    /// such as <c>^[</c> for escape and <c>&lt;U+202E&gt;</c> for a direction override: control, format and
    /// line-separator characters, variation selectors and other invisible marks, unassigned and private
    /// code points. Accents that combine with a letter stay.
    /// </summary>
    public static string Printable(string text)
    {
        var printable = new StringBuilder(text.Length);

        // By code point, so a format character outside the first plane, such as a tag character, is caught too.
        foreach (Rune character in text.EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(character))
            {
                case UnicodeCategory.Control when character.Value < ' ':
                    printable.Append('^').Append((char)(character.Value + '@'));
                    break;
                case UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or UnicodeCategory.Surrogate:
                case UnicodeCategory.NonSpacingMark or UnicodeCategory.OtherLetter when IsInvisible(character.Value):
                    printable.Append(CultureInfo.InvariantCulture, $"<U+{character.Value:X4}>");
                    break;
                default:
                    printable.Append(character.ToString());
                    break;
            }
        }

        return printable.ToString();
    }

    /// <summary>
    /// Default-ignorable marks and letters, which draw nothing: the combining grapheme joiner, Hangul and
    /// Khmer fillers, Mongolian and other variation selectors.
    /// </summary>
    private static bool IsInvisible(int codePoint) => codePoint is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x3164 or 0xFFA0
        or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);

    /// <summary>The pull request or work item the dry run acts on.</summary>
    private static string? ResolvedId(JsonElement envelope) =>
        envelope.TryGetProperty("results", out JsonElement results) && results.ValueKind == JsonValueKind.Array
            ? results.EnumerateArray()
                .Select(result => (result.TryGetProperty("targetId", out JsonElement id) || result.TryGetProperty("pullRequestId", out id) || result.TryGetProperty("workItemId", out id) || result.TryGetProperty("runId", out id))
                    && id.ValueKind == JsonValueKind.Number
                    ? id.GetRawText()
                    : null)
                .FirstOrDefault(id => id is not null)
            : null;
}
