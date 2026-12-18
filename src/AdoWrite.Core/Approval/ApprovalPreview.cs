using System.Globalization;
using System.Text.Json;

namespace AdoWrite.Approval;

/// <summary>
/// Reads a write command's JSON envelope for the window: what a dry run says the write will do, and
/// what a real run did.
/// </summary>
public static class ApprovalPreview
{
    /// <summary>
    /// Everything the write sends and what it acts on: the pull request or work item by title, the
    /// thread a reply or status change goes to, repository, reviewers, a new work item's fields, lines,
    /// mentions, attachments, vote, status, state, builds and text.
    /// </summary>
    public static IReadOnlyList<ScreenLine> Lines(JsonElement envelope)
    {
        var lines = new List<ScreenLine>();
        var titles = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement result in Results(envelope))
        {
            // Builds of one pull request each carry its title, which is shown once.
            if (TargetTitle(result) is { } title && titles.Add(title))
            {
                lines.Add(new(title));
            }

            if (String(result, "sourceRefName") is not null && String(result, "repository") is not null)
            {
                lines.Add(new($"Title: {String(result, "title")}"));
                lines.Add(new($"Repository: {String(result, "project")}/{String(result, "repository")}  {Branch(String(result, "sourceRefName"))} → {Branch(String(result, "targetRefName"))}"));
                if (Bool(result, "isDraft"))
                {
                    lines.Add(new("Draft: yes"));
                }

                AddList(lines, "Reviewers", result, "reviewers", PersonName);
                AddList(lines, "Work items", result, "workItems", Number);
            }

            if (String(result, "bodyField") is { } bodyField)
            {
                AddNewWorkItem(lines, result, bodyField);
            }

            if (String(result, "previousVote") is { } previousVote)
            {
                lines.Add(Change("Vote", previousVote, String(result, "vote")));
            }

            if (String(result, "previousState") is not null)
            {
                lines.Add(new($"{String(result, "type")} {Int(result, "workItemId")}: {String(result, "title")}"));
            }

            AddChanges(lines, result);
            if (String(result, "pipeline") is not null)
            {
                AddPipeline(lines, result);
                continue;
            }

            if (String(result, "sourceCommitId") is not null || (String(result, "previousStatus") is not null && Int(result, "threadId") is null))
            {
                AddLifecycle(lines, result);
                continue;
            }

            if (String(result, "previousStatus") is { } previousStatus && Int(result, "threadId") is not null)
            {
                lines.Add(Change("Thread status", previousStatus, String(result, "status")));
            }

            if (String(result, "threadStatus") is { } threadStatus)
            {
                lines.Add(String(result, "previousThreadStatus") switch
                {
                    null => new($"Thread status: {threadStatus} (posted already resolved)"),
                    { } before when before == threadStatus => new($"Thread status: {threadStatus} (already resolved)"),
                    { } before => Change("Thread status", before, threadStatus)
                });
            }

            JsonElement comment = result.TryGetProperty("comment", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object ? nested : result;
            if ((Object(result, "thread") ?? Object(comment, "thread")) is { } thread)
            {
                AddThread(lines, thread);
            }

            if (String(result, "evaluationId") is { } evaluation)
            {
                lines.Add(new($"Build {String(result, "name")} (evaluation {evaluation}, build {Int(result, "buildId") ?? "none yet"}, {String(result, "status")}): {String(result, "outcome")}"));
            }

            if (String(result, "previousText") is { } previousText)
            {
                AddEdit(lines, previousText, String(result, "text") ?? string.Empty);
                continue;
            }

            AddComment(lines, comment);
            if (String(result, "description") is { } description)
            {
                // A description is posted as it stands, so every line of it is shown.
                lines.Add(new(string.Empty));
                lines.AddRange(description.ReplaceLineEndings("\n").Split('\n').Select(line => new ScreenLine(line)));
            }
        }

        return lines.Count > 0 ? lines : [new("(no change)")];
    }

    /// <summary>Each value a work-item update changes, old in red and new in green; a link it adds has no old value.</summary>
    private static void AddChanges(List<ScreenLine> lines, JsonElement result)
    {
        if (!result.TryGetProperty("changes", out JsonElement changes) || changes.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement change in changes.EnumerateArray())
        {
            string field = String(change, "field") ?? string.Empty;
            if (field == "Description")
            {
                TextDiff diff = TextDiff.Of((String(change, "before") ?? string.Empty).ReplaceLineEndings("\n"), String(change, "after") ?? string.Empty);
                lines.Add(new(diff.Size("Description")));
                lines.AddRange(diff.Lines().Select(line => line.Indented("  ")));
                continue;
            }

            lines.Add(String(change, "before") is null && field is "Pull request" or "Reviewer" or "Work item"
                ? new([new($"{field}: "), new(String(change, "after") ?? string.Empty, ScreenTone.After)])
                : Change(field, String(change, "before"), String(change, "after")));
        }
    }

    /// <summary>A pipeline run started or cancelled, or a stage approval: the pipeline, run, branch, stage and what changes.</summary>
    private static void AddPipeline(List<ScreenLine> lines, JsonElement result)
    {
        lines.Add(new($"Pipeline: {String(result, "pipeline")} · project {String(result, "project")}" + (Int(result, "runId") is { } run ? $" · run {run}" : string.Empty)));
        lines.Add(new($"Branch: {Branch(String(result, "branch"))}"));
        if (result.TryGetProperty("parameters", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty parameter in parameters.EnumerateObject())
            {
                lines.Add(new([new($"Parameter {parameter.Name}: "), new(parameter.Value.GetString() ?? string.Empty, ScreenTone.After)]));
            }
        }

        if (String(result, "stage") is { } stage)
        {
            lines.Add(new($"Stage: {stage}"));
            AddList(lines, "Approvers", result, "approvers", approver => approver.GetString());
            AddText(lines, "Instructions", result, "instructions");
            lines.Add(Change("Approval", String(result, "previousStatus"), String(result, "status")));
            AddText(lines, "Comment", result, "comment");
        }
        else if (String(result, "previousStatus") is { } previous)
        {
            lines.Add(Change("Run", previous, String(result, "status")));
        }

        AddText(lines, "Note", result, "notice");
    }

    /// <summary>A merge, abandon or reactivation: the status change, the branches, and for a merge how it merges and the reviews.</summary>
    private static void AddLifecycle(List<ScreenLine> lines, JsonElement result)
    {
        lines.Add(Change("Status", String(result, "previousStatus"), String(result, "status")));
        lines.Add(new($"Branches: {Branch(String(result, "sourceRefName"))} → {Branch(String(result, "targetRefName"))}"));
        if (result.TryGetProperty("autoComplete", out _))
        {
            string commit = String(result, "sourceCommitId") is { } id ? id[..Math.Min(12, id.Length)] : "none yet";
            lines.Add(Bool(result, "autoComplete")
                ? new($"Merges: the newest commit once every required review and build passes, also one pushed later (now {commit})", ScreenTone.Warning)
                : new($"Merges commit: {commit}"));
            lines.Add(new($"Merge strategy: {String(result, "mergeStrategy") ?? "Azure DevOps' default (merge commit)"}"));
            lines.Add(new($"Delete source branch: {(Bool(result, "deleteSourceBranch") ? "yes" : "no")}"));
            if (Bool(result, "autoComplete"))
            {
                lines.Add(new("Auto-complete: Azure DevOps merges it once every required review and build passes", ScreenTone.Warning));
            }

            AddList(lines, "Reviews", result, "reviewers", reviewer => $"{String(reviewer, "name")} {String(reviewer, "vote")}{(Bool(reviewer, "isRequired") ? " (required)" : string.Empty)}");
        }
    }

    /// <summary>A value the write changes: <c>label: before → after</c>, the value now in red and the new one in green.</summary>
    internal static ScreenLine Change(string label, string? before, string? after, string suffix = "") =>
        new([new($"{label}: "), new(before ?? "(none)", ScreenTone.Before), new(" → ", ScreenTone.Dim), new(after ?? "(none)", ScreenTone.After), new(suffix)]);

    /// <summary>Who the write is posted as: the token owner the dry run names.</summary>
    public static string? ActingAs(JsonElement envelope) =>
        Results(envelope)
            .Select(result => String(result, "actingAs")
                ?? (result.TryGetProperty("comment", out JsonElement comment) && comment.ValueKind == JsonValueKind.Object ? String(comment, "actingAs") : null))
            .FirstOrDefault(name => name is not null);

    /// <summary>Whether two dry runs describe the same write, so the post sends what the person read.</summary>
    public static bool SameWrite(JsonElement read, JsonElement now) =>
        Error(read) is null && Error(now) is null
        && read.TryGetProperty("results", out JsonElement before) && now.TryGetProperty("results", out JsonElement after)
        && before.GetRawText() == after.GetRawText();

    /// <summary>
    /// What a real run did, by outcome, with the URL of what it touched: <c>created · https://…</c>, or
    /// <c>unchanged</c> or <c>existing</c> when it found nothing to change, <c>requeued ×2</c> for builds, and
    /// <c>changed, reply created</c> for a status change that replied first.
    /// </summary>
    public static string Done(JsonElement envelope)
    {
        JsonElement[] results = [.. Results(envelope)];
        string outcomes = string.Join(", ", results
            .Select(result => (String(result, "outcome") ?? "done")
                + (result.TryGetProperty("comment", out JsonElement reply) && reply.ValueKind == JsonValueKind.Object && String(reply, "outcome") is { } replied ? $", reply {replied}" : string.Empty))
            .GroupBy(outcome => outcome, StringComparer.Ordinal)
            .Select(group => group.Count() == 1 ? group.Key : $"{group.Key} ×{group.Count()}"));
        string? url = results.Select(result => String(result, "url")).FirstOrDefault(link => link is not null);
        return url is null ? outcomes : $"{outcomes} · {url}";
    }

    /// <summary>The first error of a run that did not fully succeed, as <c>code: message</c>.</summary>
    /// <summary>True when the window refused the write itself, before any request, so nothing reached Azure DevOps.</summary>
    public static bool RefusedBeforeSending(JsonElement envelope) =>
        envelope.TryGetProperty("refusedBeforeSending", out JsonElement refused) && refused.ValueKind == JsonValueKind.True;

    public static string? Error(JsonElement envelope)
    {
        if (String(envelope, "status") == "success")
        {
            return null;
        }

        return envelope.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
            ? $"{String(errors[0], "code")}: {String(errors[0], "message")}"
            : $"The write ended with status {String(envelope, "status")}.";
    }

    /// <summary>Every field a new work item is created with; the body follows as its text.</summary>
    private static void AddNewWorkItem(List<ScreenLine> lines, JsonElement result, string bodyField)
    {
        if (String(result, "outcome") == "existing")
        {
            lines.Add(new($"Already created as work item {Int(result, "workItemId")} (existing), so it is not created again"));
        }

        lines.Add(new($"{String(result, "type")}: {String(result, "title")}"));
        lines.Add(new($"Project: {String(result, "project")}"));
        AddText(lines, "Area", result, "areaPath");
        AddText(lines, "Sprint", result, "iterationPath");
        AddText(lines, "State", result, "state");
        if (result.TryGetProperty("assignedTo", out JsonElement assignee) && assignee.ValueKind == JsonValueKind.Object)
        {
            lines.Add(new($"Assigned to: {PersonName(assignee)}"));
        }

        AddList(lines, "Tags", result, "tags", tag => tag.GetString());
        if (Int(result, "parentId") is { } parent)
        {
            lines.Add(new($"Parent: work item {parent}"));
        }

        AddList(lines, "Pull requests", result, "pullRequests", Number);
        if (result.TryGetProperty("fields", out JsonElement fields) && fields.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty field in fields.EnumerateObject())
            {
                lines.Add(new($"{field.Name}: {field.Value.GetString()}"));
            }
        }

        lines.Add(new($"Body goes to: {bodyField}"));
    }

    private static void AddText(List<ScreenLine> lines, string label, JsonElement element, string name)
    {
        if (String(element, name) is { } value)
        {
            lines.Add(new($"{label}: {value}"));
        }
    }

    private static string? Number(JsonElement item) =>
        item.ValueKind == JsonValueKind.Number ? item.GetInt32().ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>The title of the pull request or work item a write acts on, labelled; null when the result has none.</summary>
    private static string? TargetTitle(JsonElement result) =>
        String(result, "pullRequestTitle") is { } pullRequest ? $"Pull request: {pullRequest}"
        : String(result, "targetTitle") is { } target ? (String(result, "target") == "workItem" ? $"Work item: {target}" : $"Pull request: {target}")
        : null;

    /// <summary>
    /// The thread a reply or status change acts on: where it is attached, its first comment, how many
    /// are between, and its last one, each as the write's result cut them.
    /// </summary>
    private static void AddThread(List<ScreenLine> lines, JsonElement thread)
    {
        if (Object(thread, "anchor") is { } anchor)
        {
            lines.Add(new($"Thread on: {String(anchor, "filePath")} lines {Int(anchor, "startLine")}–{Int(anchor, "endLine")}"));
        }

        int count = thread.TryGetProperty("commentCount", out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
        if (Object(thread, "first") is { } first)
        {
            lines.Add(new(ThreadComment(first)));
        }

        if (count > 2)
        {
            lines.Add(new(count == 3 ? "… 1 more comment …" : $"… {count - 2} more comments …"));
        }

        if (Object(thread, "last") is { } last)
        {
            lines.Add(new(ThreadComment(last)));
        }
    }

    private static string ThreadComment(JsonElement comment) => $"{String(comment, "author")}: {String(comment, "text")}";

    private static JsonElement? Object(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static void AddComment(List<ScreenLine> lines, JsonElement comment)
    {
        if (String(comment, "outcome") == "duplicate")
        {
            lines.Add(new($"Comment: already posted as comment {Int(comment, "commentId")} in thread {Int(comment, "threadId")} (duplicate), so it is not posted again"));
        }

        if (comment.TryGetProperty("anchor", out JsonElement anchor) && anchor.ValueKind == JsonValueKind.Object)
        {
            lines.Add(new($"On: {String(anchor, "filePath")} lines {Int(anchor, "startLine")}–{Int(anchor, "endLine")} ({String(anchor, "side")} side)"));
        }

        AddList(lines, "Mentions", comment, "mentions", PersonName);
        if (comment.TryGetProperty("attachments", out JsonElement attachments) && attachments.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement attachment in attachments.EnumerateArray())
            {
                string sha = String(attachment, "sha256") ?? string.Empty;
                lines.Add(new($"Attachment: {String(attachment, "name")} ({Int(attachment, "length")} bytes, sha256 {sha[..Math.Min(12, sha.Length)]})"));
            }
        }

        if (String(comment, "text") is { } text)
        {
            lines.Add(new(string.Empty));
            lines.AddRange(CommentLines(text).Select(line => new ScreenLine(line)));
        }
    }

    /// <summary>
    /// An edited text as the lines it takes out and puts in, with its size first. The hidden marker,
    /// which an edit keeps, is left out of both.
    /// </summary>
    private static void AddEdit(List<ScreenLine> lines, string before, string after)
    {
        TextDiff diff = EditOf(before, after);
        lines.Add(new(diff.Size("Comment")));
        lines.Add(new(string.Empty));
        lines.AddRange(diff.Lines());
    }

    private static TextDiff EditOf(string before, string after) =>
        TextDiff.Of(string.Join('\n', CommentLines(before)).TrimEnd(), string.Join('\n', CommentLines(after)).TrimEnd());

    /// <summary>What an edit changes, for the line next to the code: <c>2 changes: 1 line removed, 2 added</c>; null for other writes.</summary>
    public static string? EditSummary(JsonElement envelope) =>
        Results(envelope).FirstOrDefault(result => String(result, "previousText") is not null) is { ValueKind: JsonValueKind.Object } edited
            ? EditOf(String(edited, "previousText")!, String(edited, "text") ?? string.Empty).Summary
            : null;

    /// <summary>
    /// The comment's lines without its hidden duplicate marker, which ado-write adds itself: a body that
    /// contains a marker is refused before it is saved, so no other line is left out.
    /// </summary>
    private static IEnumerable<string> CommentLines(string text) =>
        text.ReplaceLineEndings("\n").Split('\n').Where(line => !line.StartsWith("<!-- ado-write:", StringComparison.Ordinal));

    /// <summary>Who is notified: the person's name and, in brackets, how the agent named them.</summary>
    private static string? PersonName(JsonElement person) =>
        String(person, "displayName") is { } name ? $"{name} ({String(person, "input")})" : $"{String(person, "input")} (identity {String(person, "id")}, name unknown)";

    private static void AddList(List<ScreenLine> lines, string label, JsonElement element, string name, Func<JsonElement, string?> item)
    {
        if (element.TryGetProperty(name, out JsonElement values) && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() > 0)
        {
            lines.Add(new($"{label}: {string.Join(", ", values.EnumerateArray().Select(item))}"));
        }
    }

    private static IEnumerable<JsonElement> Results(JsonElement envelope) =>
        envelope.TryGetProperty("results", out JsonElement results) && results.ValueKind == JsonValueKind.Array
            ? results.EnumerateArray()
            : [];

    /// <summary>Where a new pull request goes, for the line next to the keys; null for other writes.</summary>
    public static string? Destination(JsonElement envelope) =>
        Results(envelope).FirstOrDefault(result => String(result, "sourceRefName") is not null) is { ValueKind: JsonValueKind.Object } created
            ? $"{String(created, "project")}/{String(created, "repository")}  {Branch(String(created, "sourceRefName"))} → {Branch(String(created, "targetRefName"))}"
            : null;

    private static string? Branch(string? refName) => refName?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? refName["refs/heads/".Length..] : refName;

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
}
