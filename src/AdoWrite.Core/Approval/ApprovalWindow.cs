using System.Diagnostics;

namespace AdoWrite.Approval;

/// <summary>What an approval window takes by its ID: one pending write, or a submitted batch of them.</summary>
public interface IWaitingApproval
{
    /// <summary>Whether a window has taken it.</summary>
    bool IsClaimed(string id);

    /// <summary>Takes it back because no window claimed it; false when a window claimed it first.</summary>
    bool Withdraw(string id);
}

/// <summary>The window where the person approves one pending write.</summary>
public interface IApprovalWindow
{
    /// <summary>
    /// Opens a window for the write <paramref name="id"/> and waits until it has taken the write. False
    /// when no window took it in time, or the command was cancelled first: then the write is withdrawn
    /// and nothing can post it.
    /// </summary>
    bool Open(string id, CancellationToken cancellationToken);
}

/// <summary>
/// Runs <c>approval open &lt;id&gt;</c> of the running tool in a terminal window of its own and waits
/// for that window to claim the write, so the agent is told the truth: a window is open, or the write
/// was not saved. Where no window can open, for example over SSH or on Linux without a desktop, the
/// write is withdrawn.
/// </summary>
/// <param name="launchers">
/// The ways to start a window for the write with this ID, tried in order; each says whether its
/// program started, and gives up when the command is cancelled. By default this system's terminals.
/// </param>
public sealed class ConsoleApprovalWindow(
    IWaitingApproval pending,
    TimeSpan? claimTimeout = null,
    Func<string, CancellationToken, IReadOnlyList<Func<bool>>>? launchers = null) : IApprovalWindow
{
    /// <summary>A cold start of Terminal on macOS can take several seconds.</summary>
    private static readonly TimeSpan DefaultClaimTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long a terminal that is not the last one to try gets before the next is tried.</summary>
    private static readonly TimeSpan FallbackClaimTimeout = TimeSpan.FromSeconds(6);

    private static readonly TimeSpan ClaimPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How long a launcher such as osascript gets to hand the window over.</summary>
    private static readonly TimeSpan LauncherTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string, CancellationToken, IReadOnlyList<Func<bool>>> _launchers = launchers ?? Terminals;

    public bool Open(string id, CancellationToken cancellationToken)
    {
        TimeSpan timeout = claimTimeout ?? DefaultClaimTimeout;
        IReadOnlyList<Func<bool>> ways = _launchers(id, cancellationToken);
        for (int index = 0; index < ways.Count && !cancellationToken.IsCancellationRequested; index++)
        {
            // A terminal that starts but never shows the window, for example one that exits at once, gives way to the next.
            TimeSpan wait = index == ways.Count - 1 || timeout < FallbackClaimTimeout ? timeout : FallbackClaimTimeout;
            if (ways[index]() && WaitForClaim(id, wait, cancellationToken))
            {
                return true;
            }
        }

        // A window can claim it even when its launcher reported a failure, for example an osascript
        // that timed out after Terminal had started; then the write stays with that window.
        return !pending.Withdraw(id);
    }

    /// <summary>Stops at once when the command is cancelled, so the write is withdrawn before the process ends.</summary>
    private bool WaitForClaim(string id, TimeSpan wait, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < wait)
        {
            if (pending.IsClaimed(id))
            {
                return true;
            }

            if (cancellationToken.WaitHandle.WaitOne(ClaimPollInterval))
            {
                break;
            }
        }

        return pending.IsClaimed(id);
    }

    /// <summary>This system's ways of opening a terminal that runs the window.</summary>
    private static IReadOnlyList<Func<bool>> Terminals(string id, CancellationToken cancellationToken) =>
        Tool(id) is { } tool
            ? [
                .. ApprovalWindowPlan.For(
                        ApprovalWindowPlan.Current,
                        tool,
                        program => ApprovalWindowPlan.SystemProgram(program, ApprovalWindowPlan.SystemFolders),
                        Environment.GetEnvironmentVariable,
                        HasDesktopSession())
                    .Select(launch => (Func<bool>)(() => TryStart(launch, cancellationToken)))
            ]
            : [];

    /// <summary>
    /// Whether a window opened here is one a person sees. A Windows service, a scheduled task without a
    /// signed-in user, or a remote shell runs without one.
    /// </summary>
    private static bool HasDesktopSession()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        using Process current = Process.GetCurrentProcess();
        return Environment.UserInteractive && current.SessionId != 0;
    }

    /// <summary>This tool's own program, with <c>approval open &lt;id&gt;</c>; null when its path is unknown.</summary>
    private static string[]? Tool(string id)
    {
        if (Environment.ProcessPath is not { } executable)
        {
            return null;
        }

        // A tool run through the dotnet host (dotnet ado-write.dll) names its assembly first.
        return Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [executable, Path.GetFullPath(Environment.GetCommandLineArgs()[0]), "approval", "open", id]
            : [executable, "approval", "open", id];
    }

    private static bool TryStart(WindowLaunch launch, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(launch.File) { UseShellExecute = launch.ShellExecute };
        if (launch.ShellExecute)
        {
            // Shell execution takes one command line; no argument here contains a quote.
            start.Arguments = string.Join(' ', launch.Arguments.Select(argument => argument.Contains(' ', StringComparison.Ordinal) ? $"\"{argument}\"" : argument));
        }
        else
        {
            foreach (string argument in launch.Arguments)
            {
                start.ArgumentList.Add(argument);
            }
        }

        try
        {
            using Process? process = Process.Start(start);
            if (process is null)
            {
                return false;
            }

            if (!launch.WaitsForLauncher)
            {
                return true;
            }

            // A launcher that hands the window to another program says by its exit code whether it could.
            // The wait ends early when the command is cancelled, so the write is withdrawn in time.
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < LauncherTimeout && !cancellationToken.IsCancellationRequested)
            {
                if (process.WaitForExit(ClaimPollInterval))
                {
                    return process.ExitCode == 0;
                }
            }

            // Stopped, so it cannot open a window after the agent was told none opened.
            process.Kill(entireProcessTree: true);
            return false;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // It could not start, or it ended while being stopped.
            return false;
        }
    }
}

public enum ApprovalPlatform
{
    Windows,
    MacOS,
    Linux,
    Other
}

/// <summary>
/// One way to start the window: a program and its arguments. <see cref="WaitsForLauncher"/> marks a
/// program that asks another one to open the window and exits, such as <c>osascript</c>.
/// </summary>
public sealed record WindowLaunch(string File, IReadOnlyList<string> Arguments, bool ShellExecute = false, bool WaitsForLauncher = false);

/// <summary>
/// How each system opens a terminal window that runs the tool, tried in order until one starts. Pure,
/// so every system's plan is tested on any system.
/// </summary>
public static class ApprovalWindowPlan
{
    /// <summary>Linux terminals with the option that runs a command, most generic first.</summary>
    private static readonly (string Program, string RunOption)[] LinuxTerminals =
    [
        ("x-terminal-emulator", "-e"),
        ("gnome-terminal", "--"),
        ("konsole", "-e"),
        ("xfce4-terminal", "-x"),
        ("xterm", "-e"),
    ];

    /// <summary>
    /// Folders only an administrator can change, where the programs that open the window are looked up.
    /// The agent's PATH and working folder are never searched, so a program it planted there can't run
    /// the window in a terminal it controls.
    /// </summary>
    public static readonly IReadOnlyList<string> SystemFolders = ["/usr/bin", "/bin", "/usr/sbin", "/sbin", "/run/current-system/sw/bin"];

    /// <summary>The full path of <paramref name="program"/> in the first of <paramref name="folders"/> that has it, or null.</summary>
    public static string? SystemProgram(string program, IEnumerable<string> folders) =>
        folders.Select(folder => Path.Combine(folder, program)).FirstOrDefault(File.Exists);

    /// <param name="tool">The tool's program and its arguments, ending with <c>approval open &lt;id&gt;</c>.</param>
    /// <param name="locate">The full path of a program from <see cref="SystemFolders"/>, or null when it isn't installed there.</param>
    /// <param name="desktopSession">False on Windows without a desktop a person sees, such as a service.</param>
    public static IReadOnlyList<WindowLaunch> For(
        ApprovalPlatform platform,
        IReadOnlyList<string> tool,
        Func<string, string?> locate,
        Func<string, string?> environment,
        bool desktopSession = true) => platform switch
        {
            // Over SSH a Windows console or a macOS Terminal would open where nobody sees it.
            ApprovalPlatform.Windows or ApprovalPlatform.MacOS when environment("SSH_CONNECTION") is { Length: > 0 } || environment("SSH_TTY") is { Length: > 0 } => [],
            ApprovalPlatform.Windows when !desktopSession => [],
            // Shell execution gives a console program a new console window of its own.
            ApprovalPlatform.Windows => [new WindowLaunch(tool[0], [.. tool.Skip(1)], ShellExecute: true)],
            ApprovalPlatform.MacOS =>
            [
                new WindowLaunch(
                "/usr/bin/osascript",
                ["-e", $"tell application \"Terminal\" to do script \"{AppleScriptText(ShellCommand(tool))}\"", "-e", "tell application \"Terminal\" to activate"],
                WaitsForLauncher: true)
            ],
            // Without a desktop session no window can open. setsid keeps the window alive when the agent's
            // command, and the process group it ran in, ends.
            ApprovalPlatform.Linux when environment("DISPLAY") is { Length: > 0 } || environment("WAYLAND_DISPLAY") is { Length: > 0 } =>
            [
                .. LinuxTerminals
                .Select(terminal => (Path: locate(terminal.Program), terminal.RunOption))
                .Where(terminal => terminal.Path is not null)
                .Select(terminal => locate("setsid") is { } setsid
                    ? new WindowLaunch(setsid, [terminal.Path!, terminal.RunOption, .. tool])
                    : new WindowLaunch(terminal.Path!, [terminal.RunOption, .. tool]))
            ],
            _ => []
        };

    public static ApprovalPlatform Current =>
        OperatingSystem.IsWindows() ? ApprovalPlatform.Windows
        : OperatingSystem.IsMacOS() ? ApprovalPlatform.MacOS
        : OperatingSystem.IsLinux() ? ApprovalPlatform.Linux
        : ApprovalPlatform.Other;

    /// <summary>Each argument in single quotes, so a path with spaces or quotes stays one argument.</summary>
    private static string ShellCommand(IReadOnlyList<string> tool) =>
        string.Join(' ', tool.Select(argument => "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'"));

    private static string AppleScriptText(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
