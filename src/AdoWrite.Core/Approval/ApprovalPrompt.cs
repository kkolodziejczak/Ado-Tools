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
            if (!ReadApproval(request, stage, read))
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
    /// Shows the write, counts down, then shows a new code and reads keys until the person types it and
    /// presses Enter (true) or presses Esc and then Enter (false). Keys typed before the code was shown
    /// are dropped, so none meant for another window counts.
    /// </summary>
    private bool ReadApproval(ApprovalRequest request, PromptStage stage, JsonElement read)
    {
        for (int left = enterDelaySeconds; left > 0; left--)
        {
            Show(ApprovalScreen.Render(request, stage, read, enterIn: left));
            console.Wait(TimeSpan.FromSeconds(1));
        }

        CodeEntry entry = CodeEntry.New(_codes());
        Show(ApprovalScreen.Render(request, stage, read, entry: entry));
        console.DiscardTypedKeys();
        while (true)
        {
            (entry, bool? decision) = entry.Press(console.ReadKey());
            if (decision is { } posts)
            {
                return posts;
            }

            Show(ApprovalScreen.Render(request, stage, read, entry: entry));
        }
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
