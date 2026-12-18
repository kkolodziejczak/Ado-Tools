using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.Commands;

namespace AdoWrite.UnitTests.Approval;

[CollectionDefinition(nameof(ShippedApprovalTests), DisableParallelization = true)]
public sealed class ShippedApprovalCollection;

/// <summary>
/// The write modules the tools ship, not ones a test builds: unless this machine's rules allow or deny
/// the command, every write waits for a window. The test pretends an SSH session, where none can open, so the write
/// must be refused rather than posted.
/// </summary>
[Collection(nameof(ShippedApprovalTests))]
public sealed class ShippedApprovalTests
{
    [Theory]
    [InlineData("pullRequestComment", "pr", "comment", "create", "42", "--body", "Shipped")]
    [InlineData("pullRequestVote", "pr", "vote", "42", "--vote", "approve")]
    [InlineData("workItemComment", "work-item", "comment", "create", "7", "--body", "Shipped")]
    public async Task ShippedWriteCommands_WaitForTheirWindow_UnlessThisMachinesRuleSaysOtherwise(string kind, params string[] args)
    {
        if (ApprovalRules.Parse(MachineApprovalSetting.Read()).For(kind) != WriteRule.Ask)
        {
            return;
        }

        string?[] saved = [.. Variables.Select(Environment.GetEnvironmentVariable)];
        try
        {
            Environment.SetEnvironmentVariable("SSH_CONNECTION", "192.0.2.1 50000 192.0.2.2 22");
            Environment.SetEnvironmentVariable("DISPLAY", null);
            Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", null);
            var vault = new MemoryCredentialVault();
            vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
            var output = new StringWriter();

            int exitCode = await new ToolComposition(new FixedConfigurationStore(), new JsonOutput(output), TimeProvider.System, credentialVault: vault, toolKind: ToolKind.Write, tokenOwners: new FakeTokenOwners())
                .CreateUmbrella("ado-write", [PullRequestWriteModule.Definition, WorkItemWriteModule.Definition])
                .InvokeAsync([.. args, "--compact"], CancellationToken.None);

            Assert.Equal(ExitCodes.Error, exitCode);
            Assert.Equal("approvalWindowUnavailable", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("errors")[0].GetProperty("code").GetString());
        }
        finally
        {
            for (int index = 0; index < Variables.Length; index++)
            {
                Environment.SetEnvironmentVariable(Variables[index], saved[index]);
            }
        }
    }

    private static readonly string[] Variables = ["SSH_CONNECTION", "DISPLAY", "WAYLAND_DISPLAY"];
}
