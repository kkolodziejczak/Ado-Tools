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
/// The approval window for one write: it shows the dry run, and posts only when the person presses
/// Enter and a second dry run still matches the one they read. Any other key cancels. The write is
/// deleted when the window closes, whatever happened, so it is never offered again.
/// </summary>
/// <param name="enterDelaySeconds">
/// How long the write is shown before Enter counts, so an Enter meant for another window, typed as this
/// one opened, can't post a write nobody read.
/// </param>
public sealed class ApprovalPrompt(PendingWrites pending, ApprovalRunner runner, IApprovalConsole console, int enterDelaySeconds = 2)
{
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
            await ApproveAsync(request, cancellationToken);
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

    private async Task ApproveAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        Show(ApprovalScreen.Render(request, PromptStage.Loading, null));
        JsonElement read = await RunAsync(request, preview: true, cancellationToken);
        PromptStage stage = PromptStage.Ready;
        while (ApprovalPreview.Error(read) is null)
        {
            if (ReadApproval(request, stage, read).Key != ConsoleKey.Enter)
            {
                return;
            }

            Show(ApprovalScreen.Render(request, PromptStage.Posting, read));
            JsonElement now = await RunAsync(request, preview: true, cancellationToken);
            if (!ApprovalPreview.SameWrite(read, now))
            {
                (read, stage) = (now, PromptStage.Changed);
                continue;
            }

            if (request.Pinned(read) is not { } approved)
            {
                Show(ApprovalScreen.Render(request, PromptStage.Posted, read, "nothing to send, so nothing was sent"));
                ReadFreshKey();
                return;
            }

            JsonElement result = await RunAsync(approved, preview: false, cancellationToken);
            Show(ApprovalPreview.Error(result) is not { } error
                ? ApprovalScreen.Render(request, PromptStage.Posted, read, ApprovalPreview.Done(result))
                : ApprovalScreen.Render(request, ApprovalPreview.RefusedBeforeSending(result) ? PromptStage.Refused : PromptStage.NotPosted, read, error));
            ReadFreshKey();
            return;
        }

        Show(ApprovalScreen.Render(request, PromptStage.PreviewFailed, read, ApprovalPreview.Error(read)));
        ReadFreshKey();
    }

    /// <summary>
    /// Shows the write, counts down before Enter counts, then reads the person's key. Any other key typed
    /// while it loaded or counted down cancels, as it would have once Enter counted; an Enter typed then
    /// is dropped.
    /// </summary>
    private ConsoleKeyInfo ReadApproval(ApprovalRequest request, PromptStage stage, JsonElement read)
    {
        for (int left = enterDelaySeconds; left > 0; left--)
        {
            Show(ApprovalScreen.Render(request, stage, read, enterIn: left));
            console.Wait(TimeSpan.FromSeconds(1));
        }

        Show(ApprovalScreen.Render(request, stage, read));
        return console.DiscardTypedKeys().Any(key => key != ConsoleKey.Enter)
            ? new ConsoleKeyInfo('\0', ConsoleKey.Escape, shift: false, alt: false, control: false)
            : console.ReadKey();
    }

    private ConsoleKeyInfo ReadFreshKey()
    {
        console.DiscardTypedKeys();
        return console.ReadKey();
    }

    /// <summary>A run that throws becomes an error envelope, so the window says what went wrong instead of closing.</summary>
    private async Task<JsonElement> RunAsync(ApprovalRequest request, bool preview, CancellationToken cancellationToken)
    {
        try
        {
            return await runner.RunAsync(request, preview, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ApprovalRunner.Error("approvalRunFailed", exception.Message);
        }
    }

    private void Show(IReadOnlyList<ScreenLine> lines) => console.Draw(lines);
}
