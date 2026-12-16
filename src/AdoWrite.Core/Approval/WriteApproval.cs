namespace AdoWrite.Approval;

/// <summary>
/// How a write that is not a dry run reaches Azure DevOps. The administrator's <see cref="Rules"/> decide
/// per command: <c>ask</c>, the default, saves the write and opens it in an approval window of its own,
/// where only the person at the keyboard posts it; <c>allow</c> posts directly; <c>deny</c> refuses it.
/// A write with <c>--batch</c> is added to its batch in <see cref="Batches"/>, to be approved with the
/// batch's other writes in one window. The approval window itself posts directly.
/// </summary>
public sealed class WriteApproval
{
    private WriteApproval(ApprovalRules rules, PendingWrites? pending, IApprovalWindow? window, ApprovedPlan? plan = null, BatchStore? batches = null)
    {
        Rules = rules;
        Pending = pending;
        Window = window;
        Plan = plan;
        Batches = batches;
    }

    /// <summary>Posts directly. Only code can choose it: no command-line option or user setting reaches it.</summary>
    public static WriteApproval Granted { get; } = new(ApprovalRules.AllowEveryWrite, null, null);

    /// <summary>The approval window's post: it sends only what <paramref name="plan"/> says the person approved.</summary>
    internal static WriteApproval Approved(ApprovedPlan plan) => new(ApprovalRules.AllowEveryWrite, null, null, plan);

    /// <summary>
    /// Follows <paramref name="rules"/>, every write asking when none are given: a write that asks is saved in
    /// <paramref name="pending"/> and opened in <paramref name="window"/>, and a write with <c>--batch</c> is
    /// added to its batch in <paramref name="batches"/>.
    /// </summary>
    public static WriteApproval Required(PendingWrites pending, IApprovalWindow window, ApprovalRules? rules = null, BatchStore? batches = null) =>
        new(rules ?? ApprovalRules.AskForEveryWrite, pending, window, batches: batches);

    /// <summary>Follows the rules this machine's administrator set.</summary>
    public static WriteApproval ForThisMachine()
    {
        PendingWrites pending = PendingWrites.ForCurrentUser();
        return Required(pending, new ConsoleApprovalWindow(pending), ApprovalRules.Parse(MachineApprovalSetting.Read()), BatchStore.ForCurrentUser());
    }

    internal ApprovalRules Rules { get; }

    internal PendingWrites? Pending { get; }

    internal IApprovalWindow? Window { get; }

    internal ApprovedPlan? Plan { get; }

    internal BatchStore? Batches { get; }
}
