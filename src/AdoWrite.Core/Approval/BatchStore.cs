using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using AdoWrite.Comments;

namespace AdoWrite.Approval;

/// <summary>
/// Batches of writes an agent collects to approve in one window, one folder each under
/// <see cref="Directory"/>, named by a random GUID. A batch is open until it is submitted; then nothing
/// can be added and it can't be submitted again. One window takes it, shows its writes one by one, and
/// when it closes deletes the writes and keeps only what happened to each, so <c>batch show</c> can say
/// so for a day. A batch not submitted within a day is deleted, and a submitted one that no window took
/// in time can't be taken later, so a batch is used at most once.
/// </summary>
public sealed class BatchStore(string directory, TimeProvider timeProvider) : IWaitingApproval
{
    private const string BatchFile = "batch.json";
    private const string ItemsFolder = "items";
    private const string OrderFile = "order.json";
    private const string SubmittedFile = "submitted";
    private const string ClaimFile = "claim";
    private const string OutcomesFile = "outcomes.json";
    private const string FinishedFile = "finished";
    private const string ClaimedByWindow = "window:";
    private const string Withdrawn = "withdrawn";

    /// <summary>How long a batch lives: open, or done with its outcomes kept.</summary>
    public static readonly TimeSpan ExpiresAfter = TimeSpan.FromDays(1);

    /// <summary>Longer than any window takes to open after a submit.</summary>
    private static readonly TimeSpan ClaimableFor = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Directory { get; } = directory;

    public static BatchStore ForCurrentUser() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ado-read", "batches"),
        TimeProvider.System);

    /// <summary>A batch ID as <see cref="Create"/> makes it: a GUID in lower-case "D" form, so no ID reaches outside <see cref="Directory"/>.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: 36 } && Guid.TryParseExact(id, "D", out _) && id == id.ToLowerInvariant();

    /// <summary>A new, empty batch; batches past their day are deleted first.</summary>
    public BatchDocument Create()
    {
        RequireHome();
        DateTimeOffset now = timeProvider.GetUtcNow();
        CreatePrivateDirectory(Directory);
        DeleteExpired(now);
        string id = Guid.NewGuid().ToString("D");
        CreatePrivateDirectory(Folder(id));
        File.WriteAllText(Path.Combine(Folder(id), BatchFile), JsonSerializer.Serialize(new BatchFileContent(id, now), JsonOptions));
        return new BatchDocument(BatchStates.Open, id, now, now + ExpiresAfter, []);
    }

    /// <summary>
    /// Freezes the parsed write into the open batch <paramref name="id"/>, as a pending write is frozen,
    /// without making it part of the batch yet: only <see cref="PublishAsync"/> lists it, so a window
    /// never sees a write whose dry run hasn't succeeded.
    /// </summary>
    internal ApprovalRequest Stage(string id, string kind, ParseResult parseResult, string? body, Uri organization)
    {
        RequireOpen(id);
        return Items(id).Save(kind, parseResult, body, organization);
    }

    /// <summary>Makes a staged write part of the batch, if it is still open, and returns its number in it, from 1, which never changes.</summary>
    internal async Task<int> PublishAsync(string id, string requestId, CancellationToken cancellationToken)
    {
        using IDisposable batchLock = await LockAsync(id, cancellationToken);
        RequireOpen(id);
        List<string> order = [.. ReadOrder(id), requestId];
        File.WriteAllText(Path.Combine(Folder(id), OrderFile), JsonSerializer.Serialize(order, JsonOptions));
        return order.Count;
    }

    /// <summary>Deletes a staged write that never became part of the batch, for example because its dry run failed.</summary>
    internal void Discard(string id, string requestId)
    {
        if (IsValidId(id) && !ReadOrder(id).Contains(requestId, StringComparer.Ordinal))
        {
            Items(id).Delete(requestId);
        }
    }

    /// <summary>Closes the batch to additions and marks it for one window; returns how many writes it has.</summary>
    internal async Task<int> SubmitAsync(string id, CancellationToken cancellationToken)
    {
        using IDisposable batchLock = await LockAsync(id, cancellationToken);
        RequireOpen(id);
        int count = ReadOrder(id).Count;
        if (count == 0)
        {
            throw WriteException.Rejected("batchEmpty", $"Batch {id} has no writes. Add them with --batch {id} on each write command, then submit it.");
        }

        File.WriteAllText(Path.Combine(Folder(id), SubmittedFile), timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        return count;
    }

    public bool IsClaimed(string id) => IsValidId(id) && File.Exists(Path.Combine(Folder(id), ClaimFile));

    /// <summary>No window took the submitted batch, so none ever may: it stays withdrawn until it expires.</summary>
    public bool Withdraw(string id) => !IsValidId(id) || TryCreateClaim(id, Withdrawn) || !IsClaimed(id);

    /// <summary>
    /// The window takes the submitted batch and gets its writes in order; a write that can't be read is
    /// null. Null when the batch isn't submitted, was taken or withdrawn already, or was submitted so long
    /// ago that the command no longer waits for a window.
    /// </summary>
    public IReadOnlyList<ApprovalRequest?>? Claim(string id)
    {
        if (!IsValidId(id) || !Path.IsPathRooted(Directory) || SubmittedAt(id) is not { } submitted
            || timeProvider.GetUtcNow() - submitted > ClaimableFor
            || !TryCreateClaim(id, ClaimedByWindow + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)))
        {
            return null;
        }

        PendingWrites items = Items(id);
        return [.. ReadOrder(id).Select(items.Load)];
    }

    /// <summary>
    /// Keeps what happened to each write so far, while the window still shows the batch, so a window that
    /// is killed leaves them behind. A write about to be sent is recorded as uncertain first.
    /// </summary>
    public void Record(string id, IReadOnlyList<BatchItemOutcome> outcomes)
    {
        if (IsValidId(id) && System.IO.Directory.Exists(Folder(id)))
        {
            File.WriteAllText(Path.Combine(Folder(id), OutcomesFile), JsonSerializer.Serialize(outcomes, JsonOptions));
        }
    }

    /// <summary>Keeps what happened to each write and deletes the writes, so none can be posted again.</summary>
    public void Finish(string id, IReadOnlyList<BatchItemOutcome> outcomes)
    {
        if (!IsValidId(id) || !System.IO.Directory.Exists(Folder(id)))
        {
            return;
        }

        Record(id, outcomes);
        File.WriteAllText(Path.Combine(Folder(id), FinishedFile), timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        string items = Path.Combine(Folder(id), ItemsFolder);
        if (System.IO.Directory.Exists(items))
        {
            System.IO.Directory.Delete(items, recursive: true);
        }
    }

    /// <summary>The batch with its writes and, once a window showed them, what happened to each.</summary>
    public BatchDocument Show(string id)
    {
        BatchFileContent batch = ReadBatch(id);
        string claim = Path.Combine(Folder(id), ClaimFile);
        string state = File.Exists(Path.Combine(Folder(id), FinishedFile)) ? BatchStates.Done
            : File.Exists(claim) ? File.ReadAllText(claim) switch
            {
                Withdrawn => BatchStates.Withdrawn,
                { } window when IsOpenWindow(window) => BatchStates.InWindow,
                _ => BatchStates.Closed
            }
            : SubmittedAt(id) is not null ? BatchStates.Submitted
            : BatchStates.Open;
        PendingWrites items = Items(id);
        IReadOnlyList<BatchItemOutcome> shown = ReadOutcomes(id)
            ?? [.. ReadOrder(id).Select((itemId, index) => new BatchItemOutcome(
                index + 1,
                items.Load(itemId) is { } request ? ApprovalScreen.Describe(request) : "(unreadable)",
                BatchItemStates.Waiting,
                null))];

        // A window that ended without finishing showed none of the writes still waiting.
        return new BatchDocument(
            state,
            batch.Id,
            batch.CreatedAtUtc,
            batch.CreatedAtUtc + ExpiresAfter,
            state == BatchStates.Closed ? [.. shown.Select(item => item.State == BatchItemStates.Waiting ? item with { State = BatchItemStates.NotShown } : item)] : shown);
    }

    private void RequireOpen(string id)
    {
        ReadBatch(id);
        if (SubmittedAt(id) is not null || File.Exists(Path.Combine(Folder(id), ClaimFile)))
        {
            throw WriteException.Rejected("batchSubmitted", $"Batch {id} was submitted already, so it takes no more writes and can't be submitted again. Create a new batch.");
        }
    }

    /// <summary>The batch's own file; a batch that is unknown, deleted or past its day is not found.</summary>
    private BatchFileContent ReadBatch(string id)
    {
        WriteException notFound = WriteException.NotFound("batchNotFound", $"There is no batch {id}: it was never created here, or it expired. Create one with 'batch create'.");
        if (!IsValidId(id) || !Path.IsPathRooted(Directory))
        {
            throw notFound;
        }

        try
        {
            BatchFileContent? batch = JsonSerializer.Deserialize<BatchFileContent>(File.ReadAllText(Path.Combine(Folder(id), BatchFile)), JsonOptions);
            return batch is not null && batch.Id == id && timeProvider.GetUtcNow() - batch.CreatedAtUtc <= ExpiresAfter ? batch : throw notFound;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw notFound;
        }
    }

    private List<string> ReadOrder(string id)
    {
        string path = Path.Combine(Folder(id), OrderFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path), JsonOptions) ?? [] : [];
    }

    private IReadOnlyList<BatchItemOutcome>? ReadOutcomes(string id)
    {
        string path = Path.Combine(Folder(id), OutcomesFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<List<BatchItemOutcome>>(File.ReadAllText(path), JsonOptions) : null;
    }

    private DateTimeOffset? SubmittedAt(string id)
    {
        string path = Path.Combine(Folder(id), SubmittedFile);
        return File.Exists(path) && DateTimeOffset.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at) ? at : null;
    }

    private PendingWrites Items(string id) => new(Path.Combine(Folder(id), ItemsFolder), timeProvider);

    private string Folder(string id) => Path.Combine(Directory, id);

    /// <summary>Adds, removes and submits of one batch take turns, also across processes.</summary>
    private Task<IDisposable> LockAsync(string id, CancellationToken cancellationToken) =>
        PostLock.AcquireAsync(new Uri("file:///ado-write-batch/"), id, cancellationToken);

    private bool TryCreateClaim(string id, string claimant)
    {
        try
        {
            using var claim = new FileStream(Path.Combine(Folder(id), ClaimFile), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            claim.Write(System.Text.Encoding.UTF8.GetBytes(claimant));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Deletes batches past their day. One a window still shows stays until that window closes.</summary>
    private void DeleteExpired(DateTimeOffset now)
    {
        foreach (string folder in System.IO.Directory.EnumerateDirectories(Directory))
        {
            string id = Path.GetFileName(folder);
            try
            {
                if (!IsValidId(id))
                {
                    continue;
                }

                // A linked folder is not one this store made: only the link goes, never what it points to.
                if (new DirectoryInfo(folder).LinkTarget is not null)
                {
                    System.IO.Directory.Delete(folder);
                }
                else if (IsExpired(id, now))
                {
                    System.IO.Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // Tried again with the next batch.
            }
        }
    }

    private bool IsExpired(string id, DateTimeOffset now)
    {
        string batch = Path.Combine(Folder(id), BatchFile);
        DateTimeOffset created = File.Exists(batch) && JsonSerializer.Deserialize<BatchFileContent>(File.ReadAllText(batch), JsonOptions) is { } content
            ? content.CreatedAtUtc
            : new DateTimeOffset(System.IO.Directory.GetCreationTimeUtc(Folder(id)), TimeSpan.Zero);
        string claim = Path.Combine(Folder(id), ClaimFile);
        bool shownNow = File.Exists(claim) && !File.Exists(Path.Combine(Folder(id), FinishedFile)) && IsOpenWindow(File.ReadAllText(claim));
        return now - created > ExpiresAfter && !shownNow;
    }

    private static bool IsOpenWindow(string claim)
    {
        if (!claim.StartsWith(ClaimedByWindow, StringComparison.Ordinal)
            || !int.TryParse(claim.AsSpan(ClaimedByWindow.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int processId))
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void RequireHome()
    {
        if (!Path.IsPathRooted(Directory))
        {
            throw new IOException("This account has no home folder to keep the batch in.");
        }
    }

    /// <summary>Only the user may read a batch: on macOS and Linux the folder is created with mode 700.</summary>
    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(path);
        }
        else
        {
            System.IO.Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private sealed record BatchFileContent(string Id, DateTimeOffset CreatedAtUtc);
}

/// <summary>
/// A batch as <c>batch create</c> and <c>batch show</c> return it. <see cref="State"/> is one of
/// <see cref="BatchStates"/>; <see cref="Items"/> lists its writes in order with what happened to each.
/// </summary>
public sealed record BatchDocument(string State, string BatchId, DateTimeOffset CreatedAtUtc, DateTimeOffset ExpiresAtUtc, IReadOnlyList<BatchItemOutcome> Items);

/// <summary>One write of a batch: its number from 1, what it does, its state (one of <see cref="BatchItemStates"/>) and, once shown, what happened.</summary>
public sealed record BatchItemOutcome(int Item, string Write, string State, string? Detail);

public static class BatchStates
{
    /// <summary>Takes writes; not submitted yet.</summary>
    public const string Open = "open";

    /// <summary>Submitted; its window is opening.</summary>
    public const string Submitted = "submitted";

    /// <summary>A window shows it now.</summary>
    public const string InWindow = "inWindow";

    /// <summary>Its window ended before it finished, for example because it was killed; each write says what happened so far.</summary>
    public const string Closed = "closed";

    /// <summary>No window took it in time; nothing was posted, and it can't be used again.</summary>
    public const string Withdrawn = "withdrawn";

    /// <summary>Its window closed; each write says what happened.</summary>
    public const string Done = "done";
}

public static class BatchItemStates
{
    public const string Waiting = "waiting";
    public const string Posted = "posted";

    /// <summary>The dry run planned no change, so nothing was sent.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>The person skipped it; nothing was posted.</summary>
    public const string Skipped = "skipped";

    /// <summary>Its dry run failed or it was refused; nothing was posted.</summary>
    public const string Failed = "failed";

    /// <summary>The post failed part-way; part of it may have reached Azure DevOps.</summary>
    public const string NotPosted = "notPosted";

    /// <summary>It was being sent when the window ended, so it may or may not have reached Azure DevOps.</summary>
    public const string Uncertain = "uncertain";

    /// <summary>The window closed before it was shown; nothing was posted.</summary>
    public const string NotShown = "notShown";
}
