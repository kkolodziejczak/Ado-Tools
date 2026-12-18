using System.Text.Json;
using System.Text.Json.Serialization;
using AdoWrite.Comments;
using AdoWrite.Pipelines;
using AdoWrite.Reviews;

namespace AdoWrite.Approval;

/// <summary>
/// A write waiting for approval: its kind, the arguments of the write command with every file input
/// already copied in (<c>--body=</c> text, <c>--attach=</c> copies), and the organization it was
/// checked against, so it runs as the agent asked and nowhere else.
/// </summary>
public sealed record ApprovalRequest(string Id, string Kind, IReadOnlyList<string> Arguments, Uri Organization, DateTimeOffset RequestedAtUtc)
{
    /// <summary>Only the kinds of <see cref="ApprovalRules.Commands"/> run: a request of any other kind is never shown or posted.</summary>
    public static bool IsKnownKind(string kind) => ApprovalRules.IsWriteKind(kind);

    /// <summary>The command this kind runs, such as <c>pr</c>, <c>comment</c>.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Command => ApprovalRules.CommandOf(Kind).Split(' ');

    /// <summary>What the person approved, set by <see cref="Pinned"/>: the post checks it before it sends.</summary>
    [JsonIgnore]
    public ApprovedPlan? Approved { get; init; }

    /// <summary>The value of <c>--name=value</c>, the form every option is stored in.</summary>
    public string? Option(string name) =>
        Arguments.FirstOrDefault(argument => argument.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    /// <summary>Whether a flag such as <c>--resolved</c> is on: given alone, or with the value true.</summary>
    public bool Flag(string name) =>
        Arguments.Contains(name, StringComparer.Ordinal) || (bool.TryParse(Option(name), out bool on) && on);

    /// <summary>
    /// The write as the person approved it, or null when its dry run plans no change, so nothing is sent:
    /// a pull request or comment that already exists, a status or vote that is already set, builds that
    /// are not requeued. What the dry run resolved by itself is fixed in the arguments, so the post can't
    /// choose otherwise: the target branch of a new pull request, the builds a requeue showed, mentioned
    /// people and reviewers by their identity, and a comment's duplicate key. <see cref="Approved"/> carries
    /// what the post reads again: the attached files and a line comment's iteration.
    /// </summary>
    public ApprovalRequest? Pinned(JsonElement preview)
    {
        JsonElement[] results = preview.TryGetProperty("results", out JsonElement values) && values.ValueKind == JsonValueKind.Array
            ? [.. values.EnumerateArray()]
            : [];
        if (!results.Any(PlansAChange))
        {
            return null;
        }

        // A comment an earlier --resolved run posted, whose thread is still open: only that thread is
        // resolved, so the post can't send text or files the dry run didn't show, even if the comment is
        // gone by then.
        if (Kind == CommentKinds.PullRequestComment
            && results is [var posted]
            && Text(posted, "outcome") == CommentOutcomes.Duplicate
            && posted.TryGetProperty("threadId", out JsonElement thread) && thread.ValueKind == JsonValueKind.Number)
        {
            return this with
            {
                Kind = ThreadKinds.PullRequestResolve,
                Arguments = [Target!, "--thread=" + thread.GetRawText(), .. Arguments.Where(argument => argument.StartsWith("--config=", StringComparison.Ordinal))],
                Approved = ApprovedPlan.From(preview)
            };
        }

        JsonElement[] comments = [.. results.Select(result => Object(result, "comment") ?? result)];
        string[] pinned = Kind switch
        {
            CreateKinds.PullRequestCreate =>
            [
                .. Without("--target", "--reviewer"),
                .. results.Select(result => Text(result, "targetRefName")).OfType<string>().Take(1).Select(target => "--target=" + target),
                .. Identities(results, "reviewers").Select(id => "--reviewer=" + id)
            ],
            ReviewKinds.PullRequestRequeue =>
            [
                .. Without("--evaluation"),
                .. results
                    .Where(result => Text(result, "outcome") == RequeueOutcomes.Preview)
                    .Select(result => Text(result, "evaluationId"))
                    .OfType<string>()
                    .Select(id => "--evaluation=" + id)
            ],
            // The strategy the dry run resolved, which may come from auto-complete, so the post can't merge another way.
            LifecycleKinds.PullRequestMerge =>
            [
                .. Without("--merge-strategy"),
                .. results.Select(result => Text(result, "mergeStrategy")).OfType<string>().Take(1).Select(strategy => "--merge-strategy=" + strategy)
            ],
            // The pipeline and project the dry run found, so a pipeline renamed meanwhile can't stand in for it.
            PipelineKinds.RunCreate when results is [var run] && Number(run, "pipelineId") is { } pipelineId && Text(run, "project") is { } project =>
            [
                pipelineId,
                .. Without("--project").Skip(1),
                "--project=" + project
            ],
            // The sprint by the path the dry run resolved its name to, so a sprint renamed meanwhile can't stand in for it.
            WorkItems.WorkItemKinds.WorkItemUpdate when results is [var update] && ChangeTo(update, "Sprint") is { } sprint =>
            [
                .. Without("--sprint"),
                "--sprint=" + sprint
            ],
            // Reviewers by the identity the dry run resolved, as for a new pull request.
            PullRequestUpdateKinds.PullRequestUpdate =>
            [
                .. Without("--reviewer"),
                .. Identities(results, "reviewers").Select(id => "--reviewer=" + id)
            ],
            // The reply the dry run found already posted is left out, so the post only sets the status.
            ThreadKinds.PullRequestResolve or ThreadKinds.PullRequestUnresolve
                when results.Select(result => Object(result, "comment")).OfType<JsonElement>().Any(reply => Text(reply, "outcome") != PlannedOutcome) =>
            [
                .. Without("--body", "--attach", "--mention", "--key", "--agent")
            ],
            _ =>
            [
                .. Without("--mention", "--key"),
                .. Identities(comments, "mentions").Select(id => "--mention=" + id),
                .. (Option("--key") ?? comments.Select(comment => Text(comment, "key")).OfType<string>().FirstOrDefault()) is { } key ? ["--key=" + key] : Array.Empty<string>()
            ]
        };
        return this with { Arguments = pinned, Approved = ApprovedPlan.From(preview) };
    }

    /// <summary>
    /// A dry-run result, or the reply it posts first, that would send something: every write's dry run
    /// says <c>preview</c> for what it would send, and names what it would leave alone otherwise. A
    /// comment posted before with <c>--resolved</c> still plans a change while its thread is not resolved.
    /// </summary>
    private static bool PlansAChange(JsonElement result) =>
        Text(result, "outcome") == PlannedOutcome
        || (Object(result, "comment") is { } reply && Text(reply, "outcome") == PlannedOutcome)
        || (Text(result, "previousThreadStatus") is { } previous && Text(result, "threadStatus") != previous);

    private const string PlannedOutcome = CommentOutcomes.Preview;

    /// <summary>The arguments without the named options, in either form <see cref="PendingWrites"/> saves them.</summary>
    private List<string> Without(params string[] names)
    {
        var kept = new List<string>(Arguments.Count);
        for (int index = 0; index < Arguments.Count; index++)
        {
            string argument = Arguments[index];
            if (names.Contains(argument, StringComparer.Ordinal))
            {
                // --name followed by its empty value.
                index++;
            }
            else if (!names.Any(name => argument.StartsWith(name + "=", StringComparison.Ordinal)))
            {
                kept.Add(argument);
            }
        }

        return kept;
    }

    /// <summary>The identity IDs the dry run resolved the people in <paramref name="name"/> to.</summary>
    private static IEnumerable<string> Identities(IEnumerable<JsonElement> elements, string name) =>
        elements
            .SelectMany(element => element.TryGetProperty(name, out JsonElement people) && people.ValueKind == JsonValueKind.Array ? people.EnumerateArray() : [])
            .Select(person => Text(person, "id"))
            .OfType<string>();

    private static JsonElement? Object(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Object ? value : null;

    /// <summary>The value a work-item update's result says <paramref name="field"/> changes to.</summary>
    private static string? ChangeTo(JsonElement result, string field) =>
        result.TryGetProperty("changes", out JsonElement changes) && changes.ValueKind == JsonValueKind.Array
            ? changes.EnumerateArray().Where(change => Text(change, "field") == field).Select(change => Text(change, "after")).FirstOrDefault()
            : null;

    private static string? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The positional ID or URL, which comes before every option.</summary>
    [JsonIgnore]
    public string? Target => Arguments.Count > 0 && !Arguments[0].StartsWith("--", StringComparison.Ordinal) ? Arguments[0] : null;
}
