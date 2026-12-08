namespace AdoWrite.UnitTests.Approval;

public sealed class ApprovalWindowPlanTests
{
    private static readonly string[] Tool = ["/home/me/.dotnet/tools/ado-write", "approval", "open"];

    [Fact]
    public void Windows_StartsTheToolInAConsoleOfItsOwn()
    {
        WindowLaunch launch = Assert.Single(ApprovalWindowPlan.For(ApprovalPlatform.Windows, [@"C:\tools\ado-write.exe", "approval", "open"], InSystemFolder, _ => null));

        Assert.Equal(@"C:\tools\ado-write.exe", launch.File);
        Assert.Equal(["approval", "open"], launch.Arguments);
        Assert.True(launch.ShellExecute);
    }

    [Fact]
    public void Windows_WithoutADesktopSessionOpensNothing_BecauseNobodyWouldSeeTheWindow() =>
        Assert.Empty(ApprovalWindowPlan.For(ApprovalPlatform.Windows, [@"C:\tools\ado-write.exe", "approval", "open"], InSystemFolder, _ => null, desktopSession: false));

    [Fact]
    public void MacOS_RunsTheToolInTerminalWithEveryArgumentQuoted()
    {
        string[] tool = ["/Users/me/my tools/ado-write", "approval", "open"];

        WindowLaunch launch = Assert.Single(ApprovalWindowPlan.For(ApprovalPlatform.MacOS, tool, InSystemFolder, _ => null));

        Assert.Equal("/usr/bin/osascript", launch.File);
        Assert.True(launch.WaitsForLauncher);
        Assert.Equal(
            ["-e", "tell application \"Terminal\" to do script \"'/Users/me/my tools/ado-write' 'approval' 'open'\"", "-e", "tell application \"Terminal\" to activate"],
            launch.Arguments);
    }

    [Fact]
    public void Linux_TriesTheInstalledTerminalsInOrderInANewSession()
    {
        string[] installed = ["setsid", "gnome-terminal", "xterm"];

        IReadOnlyList<WindowLaunch> launches = ApprovalWindowPlan.For(
            ApprovalPlatform.Linux,
            Tool,
            name => installed.Contains(name) ? "/usr/bin/" + name : null,
            name => name == "DISPLAY" ? ":0" : null);

        Assert.Equal(["/usr/bin/setsid", "/usr/bin/setsid"], launches.Select(launch => launch.File));
        Assert.Equal(["/usr/bin/gnome-terminal", "--", .. Tool], launches[0].Arguments);
        Assert.Equal(["/usr/bin/xterm", "-e", .. Tool], launches[1].Arguments);
    }

    [Fact]
    public void Linux_StartsOnlyProgramsFromTheSystemFolders_NeverOnesFromPath()
    {
        string bin = Path.Combine(Path.GetTempPath(), "ado-write-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bin);
        try
        {
            File.WriteAllText(Path.Combine(bin, "xterm"), "#!/bin/sh\n");

            Assert.Null(ApprovalWindowPlan.SystemProgram("xterm", [bin + "-not-there"]));
            Assert.Equal(Path.Combine(bin, "xterm"), ApprovalWindowPlan.SystemProgram("xterm", [bin]));
            Assert.DoesNotContain(ApprovalWindowPlan.SystemFolders, folder => folder.Contains(".local", StringComparison.Ordinal) || folder == ".");
        }
        finally
        {
            Directory.Delete(bin, recursive: true);
        }
    }

    [Theory]
    [InlineData(ApprovalPlatform.Windows, "SSH_CONNECTION")]
    [InlineData(ApprovalPlatform.MacOS, "SSH_TTY")]
    public void OverSsh_WindowsAndMacOSOpenNothing_BecauseNobodyWouldSeeTheWindow(ApprovalPlatform platform, string variable) =>
        Assert.Empty(ApprovalWindowPlan.For(platform, Tool, InSystemFolder, name => name == variable ? "10.0.0.2 50000 10.0.0.1 22" : null));

    [Fact]
    public void Linux_WithoutADesktopSessionOpensNothing() =>
        Assert.Empty(ApprovalWindowPlan.For(ApprovalPlatform.Linux, Tool, InSystemFolder, _ => null));

    [Fact]
    public void Linux_WithoutSetsidStartsTheTerminalDirectly()
    {
        WindowLaunch launch = Assert.Single(ApprovalWindowPlan.For(
            ApprovalPlatform.Linux,
            Tool,
            name => name == "konsole" ? "/usr/bin/konsole" : null,
            name => name == "WAYLAND_DISPLAY" ? "wayland-0" : null));

        Assert.Equal("/usr/bin/konsole", launch.File);
        Assert.Equal(["-e", .. Tool], launch.Arguments);
    }

    private static string? InSystemFolder(string program) => "/usr/bin/" + program;
}
