using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AdoWrite.Comments;

namespace AdoWrite.Approval;

/// <summary>
/// Writes waiting for their approval window, one folder each under <see cref="Directory"/>:
/// <c>request.json</c> plus copies of the files it attaches. Exactly one window may claim a write. The
/// command that saved it withdraws it when no window claims it in time, and the window deletes it when
/// it closes, so a write is shown in one window at most and never offered again.
/// </summary>
public sealed partial class PendingWrites(string directory, TimeProvider timeProvider) : IWaitingApproval
{
    private const string RequestFile = "request.json";
    private const string AttachmentsFolder = "attachments";

    /// <summary>Created once, by whichever comes first: the window (it shows the write) or the command (it withdraws it).</summary>
    private const string ClaimFile = "claim";

    /// <summary>A window's claim names its process, so cleanup can tell a window still open from one that was killed.</summary>
    private const string ClaimedByWindow = "window:";
    private const string Withdrawn = "withdrawn";

    /// <summary>A write left longer than this, by a killed window or a killed command, is deleted.</summary>
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(1);

    /// <summary>Longer than any window takes to open: a write saved earlier was left behind, and no window takes it.</summary>
    private static readonly TimeSpan ClaimableFor = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Directory { get; } = directory;

    public static PendingWrites ForCurrentUser() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ado-read", "approvals"),
        TimeProvider.System);

    /// <summary>An ID this class made: only these name a folder, so no ID reaches outside <see cref="Directory"/>.</summary>
    public static bool IsValidId(string id) => IdPattern().IsMatch(id);

    [GeneratedRegex(@"^[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z")]
    private static partial Regex IdPattern();

    /// <summary>Saves the parsed write command for <paramref name="organization"/>, with <paramref name="body"/> as its text when it has one.</summary>
    internal ApprovalRequest Save(string kind, ParseResult parseResult, string? body, Uri organization)
    {
        if (!Path.IsPathRooted(Directory))
        {
            throw new IOException("This account has no home folder to keep the write in.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        string id = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        string folder = Folder(id);
        CreatePrivateDirectory(Directory);
        DeleteAbandoned(now);
        CreatePrivateDirectory(folder);
        try
        {
            int attachments = 0;
            IReadOnlyList<string> arguments = Freeze(parseResult, body, path =>
            {
                // The draft checked the file's size; one that grew since is not copied.
                if (new FileInfo(path).Length > CommentAttachment.MaxBytes)
                {
                    throw new IOException($"The --attach file '{Path.GetFileName(path)}' grew past {CommentAttachment.MaxBytes / (1024 * 1024)} MB after it was checked.");
                }

                string copy = Path.Combine(folder, AttachmentsFolder, (attachments++).ToString(CultureInfo.InvariantCulture), Path.GetFileName(path));
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(path, copy);
                return copy;
            });
            var request = new ApprovalRequest(id, kind, arguments, organization, now);
            File.WriteAllText(Path.Combine(folder, RequestFile), JsonSerializer.Serialize(request, JsonOptions));
            return request;
        }
        catch
        {
            Delete(id);
            throw;
        }
    }

    /// <summary>
    /// The window takes the write. Null when the command already withdrew it, another window took it, or
    /// it is gone; a write taken but unreadable, or saved so long ago that its command no longer waits for
    /// a window, is deleted, since nothing may show it.
    /// </summary>
    public ApprovalRequest? Claim(string id)
    {
        if (!IsValidId(id) || !Path.IsPathRooted(Directory) || !TryCreateClaim(id, ClaimedByWindow + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)))
        {
            return null;
        }

        ApprovalRequest? request = Read(id) is { } read && timeProvider.GetUtcNow() - read.RequestedAtUtc <= ClaimableFor ? read : null;
        if (request is null)
        {
            try
            {
                Delete(id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The claim stays, so nothing can show it, and cleanup deletes it after a day.
            }
        }

        return request;
    }

    /// <summary>Whether a window has taken the write.</summary>
    public bool IsClaimed(string id) => File.Exists(Path.Combine(Folder(id), ClaimFile));

    /// <summary>
    /// Takes the write back because no window claimed it, and deletes it. False when a window claimed it
    /// first: then it stays, and the window decides. A claim that can't be written because the write is
    /// gone, or the disk refused it, is no window either.
    /// </summary>
    public bool Withdraw(string id)
    {
        if (!TryCreateClaim(id, Withdrawn) && IsClaimed(id))
        {
            return false;
        }

        try
        {
            Delete(id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The claim already says withdrawn, so no window can take what is left.
        }

        return true;
    }

    /// <summary>
    /// Deletes the write with its copies. The request goes first, and the claim with the folder last, so a
    /// delete that stops part-way leaves nothing a window could claim and show. Deleting one that is gone is fine.
    /// </summary>
    public void Delete(string id)
    {
        string folder = Folder(id);
        if (!IsValidId(id) || !System.IO.Directory.Exists(folder))
        {
            return;
        }

        // A linked folder is not one this class made: only the link goes, never what it points to.
        if (new DirectoryInfo(folder).LinkTarget is not null)
        {
            System.IO.Directory.Delete(folder);
            return;
        }

        File.Delete(Path.Combine(folder, RequestFile));
        System.IO.Directory.Delete(folder, recursive: true);
    }

    private string Folder(string id) => Path.Combine(Directory, id);

    /// <summary>
    /// Deletes writes left for more than a day: claimed by a window that was closed without cleaning up,
    /// for example with its close button, or saved by a command that was killed before a window took it.
    /// A window still open keeps its write, however long the person takes.
    /// </summary>
    private void DeleteAbandoned(DateTimeOffset now)
    {
        foreach (string folder in System.IO.Directory.EnumerateDirectories(Directory))
        {
            string id = Path.GetFileName(folder);
            try
            {
                if (IsValidId(id) && IsAbandoned(folder, id, now))
                {
                    Delete(id);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Tried again with the next write.
            }
        }
    }

    private static bool IsAbandoned(string folder, string id, DateTimeOffset now)
    {
        string claim = Path.Combine(folder, ClaimFile);
        if (!File.Exists(claim))
        {
            // A name that is no real date can't be a write this class saved; it is left alone.
            return SavedAt(id) is { } saved && now - saved > AbandonedAfter;
        }

        return now - File.GetLastWriteTimeUtc(claim) > AbandonedAfter && !IsOpenWindow(File.ReadAllText(claim));
    }

    /// <summary>When the write was saved, from its ID; null when the ID names no real date.</summary>
    private static DateTimeOffset? SavedAt(string id) =>
        DateTimeOffset.TryParseExact(id[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset saved)
            ? saved
            : null;

    /// <summary>Whether the claim names a window whose process still runs.</summary>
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
            // The claim exists (someone was first), or the folder is gone.
            return false;
        }
    }

    /// <summary>A saved write as it was frozen, however long ago; null when it is gone or unreadable. A batch reads its writes so.</summary>
    internal ApprovalRequest? Load(string id) => IsValidId(id) ? Read(id) : null;

    private ApprovalRequest? Read(string id)
    {
        try
        {
            return JsonSerializer.Deserialize<ApprovalRequest>(File.ReadAllText(Path.Combine(Folder(id), RequestFile)), JsonOptions) is
            { Kind: not null, Arguments: not null, Organization: not null } request
                && request.Id == id
                && ApprovalRequest.IsKnownKind(request.Kind)
                && IsFrozen(request.Arguments, Path.Combine(Folder(id), AttachmentsFolder))
                    ? request
                    : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="arguments"/> are tokens <see cref="Freeze"/> makes: the positional ID or URL
    /// first, then options as <c>--name=value</c>, a bare <c>--flag</c>, or <c>--name</c> followed by an
    /// empty value. Anything else can only come from a hand-written request: a dry-run flag, a response
    /// file (<c>@file</c>), <c>--body-file</c> or a file attached from outside the write's folder, which
    /// every run would read again, or another spelling of an option (<c>--name:value</c>, a value as its
    /// own token), which the pinning of the approved write would miss.
    /// </summary>
    private static bool IsFrozen(IReadOnlyList<string?> arguments, string attachments)
    {
        bool inOptions = false;
        for (int index = 0; index < arguments.Count; index++)
        {
            string? argument = arguments[index];
            if (argument is null || argument.StartsWith('@'))
            {
                return false;
            }

            if (!argument.StartsWith('-'))
            {
                if (inOptions && !(argument.Length == 0 && arguments[index - 1] is { } name && !name.Contains('=', StringComparison.Ordinal)))
                {
                    return false;
                }

                continue;
            }

            inOptions = true;
            if (!IsFrozenOption(argument, attachments))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsFrozenOption(string argument, string attachments) => argument switch
    {
        _ when !OptionPattern().IsMatch(argument) => false,
        _ when argument.StartsWith("--dry-run", StringComparison.Ordinal) || argument.StartsWith("--body-file", StringComparison.Ordinal) || argument.StartsWith("--batch", StringComparison.Ordinal) => false,
        _ when argument.StartsWith("--attach", StringComparison.Ordinal) =>
            argument.StartsWith("--attach=", StringComparison.Ordinal) && IsInside(argument["--attach=".Length..], attachments),
        _ => true
    };

    /// <summary>An option's name as the commands spell it, alone or followed by <c>=</c>.</summary>
    [GeneratedRegex("^--[a-z][a-z-]*(=|$)")]
    private static partial Regex OptionPattern();

    private static bool IsInside(string path, string folder)
    {
        try
        {
            return Path.GetFullPath(path).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Only the user may read a pending write: on macOS and Linux the folder is created with mode 700.</summary>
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

    /// <summary>
    /// The leaf command's arguments in the <c>--name=value</c> form, which a value starting with a dash
    /// cannot break. The text replaces <c>--body</c> and <c>--body-file</c>, attachments point to copies,
    /// and <c>--config</c> becomes a full path, so nothing outside the folder changes what is posted.
    /// </summary>
    internal static IReadOnlyList<string> Freeze(ParseResult parseResult, string? body, Func<string, string> storeAttachment)
    {
        var positional = new List<string>();
        var options = new List<string>();
        foreach (SymbolResult child in parseResult.CommandResult.Children)
        {
            switch (child)
            {
                case ArgumentResult argument:
                    positional.AddRange(argument.Tokens.Select(token => token.Value));
                    break;
                // Root options such as --compact only shape this command's output.
                case OptionResult option when !option.Implicit && !option.Option.Recursive:
                    options.AddRange(FreezeOption(option.Option, option.Tokens.Select(token => token.Value).ToArray(), storeAttachment));
                    break;
            }
        }

        if (body is not null)
        {
            options.AddRange(Pair("--body", body));
        }

        return [.. positional, .. options];
    }

    private static IEnumerable<string> FreezeOption(Option option, string[] values, Func<string, string> storeAttachment) => option.Name switch
    {
        "--body" or "--body-file" or "--dry-run" or "--batch" => [],
        "--attach" => values.SelectMany(path => Pair("--attach", storeAttachment(Path.GetFullPath(path)))),
        // A blank path means the default configuration, which the window loads by itself.
        "--config" => values.Where(path => !string.IsNullOrWhiteSpace(path)).SelectMany(path => Pair("--config", Path.GetFullPath(path))),
        _ when values.Length == 0 => [option.Name],
        _ => values.SelectMany(value => Pair(option.Name, value))
    };

    /// <summary>
    /// <c>--name=value</c>, or <c>--name</c> and an empty token for an empty value: the parser reads a
    /// bare <c>--name=</c> as an option still waiting for its value and takes the next token, which could
    /// be the window's <c>--dry-run</c>.
    /// </summary>
    private static string[] Pair(string name, string value) => value.Length == 0 ? [name, string.Empty] : [name + "=" + value];
}
