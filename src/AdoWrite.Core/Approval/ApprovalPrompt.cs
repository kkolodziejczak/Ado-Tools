using System.Security.Cryptography;
using System.Text.Json;

namespace AdoWrite.Approval;

/// <summary>The console the approval window runs in: keys typed by a person, and the screen.</summary>
public interface IApprovalConsole
{
    /// <summary>Whether a person types the keys and sees the screen: neither is redirected.</summary>
    bool IsInteractive { get; }

    /// <summary>Waits for the next key.</summary>
    ConsoleKeyInfo ReadKey();

    /// <summary>
    /// Drops keys typed before the screen now shown, so a key meant for the last screen cannot decide this
    /// one, and returns them.
    /// </summary>
    IReadOnlyList<ConsoleKey> DiscardTypedKeys();

    /// <summary>Waits while the screen stays as drawn.</summary>
    void Wait(TimeSpan duration);

    void Draw(IReadOnlyList<ScreenLine> lines);
}

/// <summary>
/// The approval window for one write: it shows the dry run, and posts only when the person types the
/// code it shows and presses Enter, and a second dry run still matches the one they read. Esc and then
/// Enter cancels; no single key decides anything. The write is deleted when the window closes, whatever
/// happened, so it is never offered again.
/// </summary>
/// <param name="enterDelaySeconds">
/// How long the write is shown before its code is, so the person reads it first.
/// </param>
/// <param name="codes">Makes each code, from 10 to 99; random unless a test fixes it.</param>
public sealed class ApprovalPrompt(PendingWrites pending, ApprovalRunner runner, IApprovalConsole console, int enterDelaySeconds = 2, Func<int>? codes = null)
{
    private readonly Func<int> _codes = codes ?? (() => RandomNumberGenerator.GetInt32(10, 100));

    public async Task RunAsync(string id, CancellationToken cancellationToken)
    {
        if (pending.Claim(id) is not { } request)
        {
            Show(ApprovalScreen.Message(
                "This write isn't waiting here: it was withdrawn, opened in another window, or can't be read. Nothing was posted from this window."));
            console.ReadKey();
            return;
        }

        try
        {
            await ApproveAsync(request, batch: null, cancellationToken);
        }
        finally
        {
            try
            {
                pending.Delete(id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The claim stays, so no other window can take it, and the next save deletes it after a day.
            }
        }
    }

    /// <summary>
    /// The window of a submitted batch: each write in turn, approved or skipped on its own like a write of
    /// its own, then what happened to each. However the window ends, the batch keeps only those outcomes,
    /// so none of its writes can be posted again.
    /// </summary>
    public async Task RunBatchAsync(BatchStore batches, string id, CancellationToken cancellationToken)
    {
        if (batches.Claim(id) is not { } requests)
        {
            Show(ApprovalScreen.Message(
                "This batch isn't waiting here: it was not submitted, was opened in another window, or was submitted too long ago. Nothing was posted from this window."));
            console.ReadKey();
            return;
        }

        List<BatchItemOutcome> items =
        [
            .. requests.Select((request, index) =>
                new BatchItemOutcome(index + 1, request is null ? "(unreadable)" : ApprovalScreen.Describe(request), BatchItemStates.Waiting, null))
        ];
        int? sending = null;
        try
        {
            for (int index = 0; index < items.Count; index++)
            {
                int current = index;
                (string state, string? detail) = requests[index] is { } request
                    ? await ApproveAsync(
                        request,
                        new BatchView(id, index, items),
                        cancellationToken,
                        // Kept before sending, so a window killed while posting leaves the write uncertain, never waiting.
                        beforePost: () =>
                        {
                            sending = current;
                            batches.Record(id, [.. items.Select((item, at) => at == current ? Uncertain(item) : item)]);
                        })
                    : (BatchItemStates.Failed, "This write can't be read, so it was not shown or posted.");
                items[index] = items[index] with { State = state, Detail = detail };
                sending = null;
                batches.Record(id, items);
            }
        }
        finally
        {
            // A write the window was sending when it stopped may have reached Azure DevOps; the rest were not shown.
            batches.Finish(id, [.. items.Select((item, at) => item.State != BatchItemStates.Waiting ? item
                : at == sending ? Uncertain(item)
                : item with { State = BatchItemStates.NotShown })]);
        }

        Show(ApprovalScreen.BatchSummary(new BatchView(id, -1, items)));
        ReadFreshKey();
    }

    private static BatchItemOutcome Uncertain(BatchItemOutcome item) =>
        item with { State = BatchItemStates.Uncertain, Detail = "The window ended while it was being sent; check Azure DevOps before asking for it again." };

    /// <summary>
    /// Shows one write until the person posts or cancels it, and returns what happened, as a state of
    /// <see cref="BatchItemStates"/> and why. A write of its own ends on a screen that says so; a write of
    /// a batch goes on to the next.
    /// </summary>
    private async Task<(string State, string? Detail)> ApproveAsync(ApprovalRequest request, BatchView? batch, CancellationToken cancellationToken, Action? beforePost = null)
    {
        Show(ApprovalScreen.Render(request, PromptStage.Loading, null, batch: batch));
        JsonElement read = await RunAsync(request, preview: true, cancellationToken);
        PromptStage stage = PromptStage.Ready;
        while (ApprovalPreview.Error(read) is null)
        {
            if (!ReadApproval(request, stage, read, batch))
            {
                return (BatchItemStates.Skipped, null);
            }

            Show(ApprovalScreen.Render(request, PromptStage.Posting, read, batch: batch));
            JsonElement now = await RunAsync(request, preview: true, cancellationToken);
            if (!ApprovalPreview.SameWrite(read, now))
            {
                (read, stage) = (now, PromptStage.Changed);
                continue;
            }

            if (request.Pinned(read) is not { } approved)
            {
                return Close(request, PromptStage.Posted, read, "nothing to send, so nothing was sent", batch, BatchItemStates.Unchanged);
            }

            beforePost?.Invoke();
            JsonElement result = await RunAsync(approved, preview: false, cancellationToken);
            return ApprovalPreview.Error(result) is not { } error
                ? Close(request, PromptStage.Posted, read, ApprovalPreview.Done(result), batch, BatchItemStates.Posted)
                : ApprovalPreview.RefusedBeforeSending(result)
                    ? Close(request, PromptStage.Refused, read, error, batch, BatchItemStates.Failed)
                    : Close(request, PromptStage.NotPosted, read, error, batch, BatchItemStates.NotPosted);
        }

        return Close(request, PromptStage.PreviewFailed, read, ApprovalPreview.Error(read), batch, BatchItemStates.Failed);
    }

    /// <summary>A write of its own ends on a screen with <paramref name="note"/> until a key closes it; a write of a batch only returns.</summary>
    private (string State, string? Detail) Close(ApprovalRequest request, PromptStage stage, JsonElement read, string? note, BatchView? batch, string state)
    {
        if (batch is null)
        {
            Show(ApprovalScreen.Render(request, stage, read, note));
            ReadFreshKey();
        }

        return (state, note);
    }

    /// <summary>
    /// Shows the write, counts down, then shows a new code and reads keys until the person types it and
    /// presses Enter (true) or presses Esc and then Enter (false). Keys typed before the code was shown
    /// are dropped, so none meant for another window counts.
    /// </summary>
    private bool ReadApproval(ApprovalRequest request, PromptStage stage, JsonElement read, BatchView? batch)
    {
        for (int left = enterDelaySeconds; left > 0; left--)
        {
            Show(ApprovalScreen.Render(request, stage, read, enterIn: left, batch: batch));
            console.Wait(TimeSpan.FromSeconds(1));
        }

        CodeEntry entry = CodeEntry.New(_codes());
        Show(ApprovalScreen.Render(request, stage, read, entry: entry, batch: batch));
        console.DiscardTypedKeys();
        while (true)
        {
            (entry, bool? decision) = entry.Press(console.ReadKey());
            if (decision is { } posts)
            {
                return posts;
            }

            Show(ApprovalScreen.Render(request, stage, read, entry: entry, batch: batch));
        }
    }

    private ConsoleKeyInfo ReadFreshKey()
    {
        console.DiscardTypedKeys();
        return console.ReadKey();
    }

    /// <summary>
    /// A run that throws becomes an error envelope, so the window says what went wrong instead of closing.
    /// A post may have reached Azure DevOps before it threw, so only a dry run counts as refused before sending.
    /// </summary>
    private async Task<JsonElement> RunAsync(ApprovalRequest request, bool preview, CancellationToken cancellationToken)
    {
        try
        {
            return await runner.RunAsync(request, preview, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return preview
                ? ApprovalRunner.Error("approvalRunFailed", exception.Message)
                : ApprovalRunner.Failure("approvalRunFailed", exception.Message);
        }
    }

    private void Show(IReadOnlyList<ScreenLine> lines) => console.Draw(lines);
}
