using AdoWrite.Comments;
using AdoWrite.Reviews;
using AdoWrite.WorkItems;

namespace AdoWrite.Approval;

/// <summary>What happens to a write that is not a dry run.</summary>
/// <remarks>Ordered from the most permissive, so the stricter of two rules is the larger.</remarks>
public enum WriteRule
{
    /// <summary>It posts at once.</summary>
    Allow,

    /// <summary>It waits in an approval window of its own until the person posts or cancels it.</summary>
    Ask,

    /// <summary>It is refused with <c>writeDenied</c>.</summary>
    Deny
}

/// <summary>
/// The administrator's rule for each write command, read from <see cref="MachineApprovalSetting"/>.
/// The value lists <c>&lt;command&gt;=&lt;allow|ask|deny&gt;</c> entries, separated by <c>;</c> or new
/// lines, such as <c>pr vote=allow;work-item comment=deny</c>; <c>default=…</c> covers every command no
/// entry names, and is <c>ask</c> unless set. <c>off</c> on its own means <c>default=allow</c>. A value
/// with any entry that can't be read is ignored as a whole, so every write asks, and
/// <see cref="Problem"/> says why.
/// </summary>
public sealed class ApprovalRules
{
    private const string DefaultName = "default";

    /// <summary>Every write command the tools ship, by the name a rule uses, with the JSON kind it returns.</summary>
    public static IReadOnlyDictionary<string, string> Commands { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["pr comment"] = CommentKinds.PullRequestComment,
        ["pr create"] = CreateKinds.PullRequestCreate,
        ["pr reply"] = CommentKinds.PullRequestReply,
        ["pr requeue"] = ReviewKinds.PullRequestRequeue,
        ["pr resolve"] = ThreadKinds.PullRequestResolve,
        ["pr unresolve"] = ThreadKinds.PullRequestUnresolve,
        ["pr vote"] = ReviewKinds.PullRequestVote,
        ["work-item comment"] = CommentKinds.WorkItemComment,
        ["work-item create"] = WorkItemKinds.WorkItemCreate,
        ["work-item update"] = WorkItemKinds.WorkItemUpdate
    };

    /// <summary>The name of the write command whose JSON kind is <paramref name="kind"/>, such as <c>pr comment</c>.</summary>
    public static string CommandOf(string kind) => Commands.Single(command => command.Value == kind).Key;

    private readonly IReadOnlyDictionary<string, WriteRule> _byKind;
    private readonly WriteRule _default;

    private ApprovalRules(IReadOnlyDictionary<string, WriteRule> byKind, WriteRule fallback, string? problem)
    {
        _byKind = byKind;
        _default = fallback;
        Problem = problem;
    }

    /// <summary>Every write asks.</summary>
    public static ApprovalRules AskForEveryWrite { get; } = new(new Dictionary<string, WriteRule>(), WriteRule.Ask, null);

    /// <summary>Every write posts at once.</summary>
    public static ApprovalRules AllowEveryWrite { get; } = new(new Dictionary<string, WriteRule>(), WriteRule.Allow, null);

    /// <summary>Why the administrator's value was ignored, or null when it was read.</summary>
    public string? Problem { get; }

    /// <summary>The rule for the write command whose JSON kind is <paramref name="kind"/>.</summary>
    public WriteRule For(string kind) => _byKind.TryGetValue(kind, out WriteRule rule) ? rule : _default;

    /// <summary>
    /// The write commands one write does, its own first: a thread status change that replies
    /// (<paramref name="postsReply"/>) also does <c>pr reply</c>, and a comment posted resolved
    /// (<paramref name="resolves"/>) also does <c>pr resolve</c>.
    /// </summary>
    public static IReadOnlyList<string> KindsOf(string kind, bool postsReply, bool resolves) => kind switch
    {
        ThreadKinds.PullRequestResolve or ThreadKinds.PullRequestUnresolve when postsReply => [kind, CommentKinds.PullRequestReply],
        CommentKinds.PullRequestComment when resolves => [kind, ThreadKinds.PullRequestResolve],
        _ => [kind]
    };

    /// <summary>
    /// The rule for one write: the strictest rule of the commands it does (<see cref="KindsOf"/>), so
    /// no command is let through by another command's rule.
    /// </summary>
    public WriteRule For(IReadOnlyList<string> kinds) => kinds.Max(For);

    /// <summary>Why a denied write was denied: the command whose rule denies it, which may be one the write does along with its own.</summary>
    public string DenialOf(IReadOnlyList<string> kinds)
    {
        string denied = kinds.FirstOrDefault(kind => For(kind) == WriteRule.Deny) ?? kinds[0];
        return denied == kinds[0]
            ? $"This machine's administrator doesn't allow '{CommandOf(denied)}' writes."
            : $"This machine's administrator doesn't allow '{CommandOf(denied)}' writes, and this '{CommandOf(kinds[0])}' {(denied == CommentKinds.PullRequestReply ? "posts a reply" : "resolves its thread")}.";
    }

    public static ApprovalRules Parse(string? value)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0 || text.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            return AskForEveryWrite;
        }

        if (text.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return AllowEveryWrite;
        }

        var byKind = new Dictionary<string, WriteRule>(StringComparer.Ordinal);
        WriteRule? fallback = null;
        foreach (string entry in text.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ReadEntry(entry) is not ({ } name, { } rule))
            {
                return Ignored($"'{entry}' is not '<command>=<allow|ask|deny>'.");
            }

            if (name == DefaultName)
            {
                if (fallback is not null)
                {
                    return Ignored("'default' is set twice.");
                }

                fallback = rule;
            }
            else if (!Commands.TryGetValue(name, out string? kind))
            {
                return Ignored($"'{name}' is not a write command. The commands are: {string.Join(", ", Commands.Keys)}.");
            }
            else if (!byKind.TryAdd(kind, rule))
            {
                return Ignored($"'{name}' is set twice.");
            }
        }

        return new(byKind, fallback ?? WriteRule.Ask, null);
    }

    private static ApprovalRules Ignored(string reason) =>
        new(new Dictionary<string, WriteRule>(), WriteRule.Ask, $"This machine's approval rules were ignored, so every write asks: {reason}");

    /// <summary>The command name, lower case with single spaces, and its rule; null parts when either can't be read.</summary>
    private static (string? Name, WriteRule? Rule) ReadEntry(string entry)
    {
        string[] parts = entry.Split('=');
        if (parts.Length != 2)
        {
            return (null, null);
        }

        string name = string.Join(' ', parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        WriteRule? rule = parts[1].Trim().ToLowerInvariant() switch
        {
            "allow" => WriteRule.Allow,
            "ask" => WriteRule.Ask,
            "deny" => WriteRule.Deny,
            _ => null
        };
        return (name.Length == 0 ? null : name, rule);
    }
}
