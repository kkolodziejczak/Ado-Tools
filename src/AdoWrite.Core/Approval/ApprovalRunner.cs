using System.Text.Json;
using AdoRead.AzureDevOps;
using AdoRead.Commands;
using AdoRead.Configuration;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Commands;

namespace AdoWrite.Approval;

/// <summary>
/// Runs a pending write in this process, through the same commands an agent calls, with approval
/// granted: the approval window's only way to post. Returns the command's JSON envelope. A write runs
/// only against the organization it was saved for, and only when it is one of this tool's own.
/// </summary>
/// <param name="resources">The resources whose writes this tool has, such as <c>pr</c>; null for every one.</param>
/// <param name="rules">Reads this machine's rules, again before every run: a command denied since the write was saved, or while its window is open, is refused.</param>
public sealed class ApprovalRunner(
    IConfigurationStore configurationStore,
    IAdoWriteSessionFactory sessionFactory,
    ICredentialVault? credentialVault = null,
    ITokenOwnerLookup? tokenOwners = null,
    TimeProvider? timeProvider = null,
    IReadOnlySet<string>? resources = null,
    Func<ApprovalRules>? rules = null)
{
    /// <summary>Every run of this window uses the token its first run read, so the post goes out as the account the dry run showed.</summary>
    private readonly FirstReadVault _vault = new(credentialVault ?? CredentialVault.ForCurrentPlatform());

    public async Task<JsonElement> RunAsync(ApprovalRequest request, bool preview, CancellationToken cancellationToken) =>
        (await RunWithExitCodeAsync(request, preview, cancellationToken)).Envelope;

    /// <summary>Like <see cref="RunAsync"/>, with the exit code the command ended with.</summary>
    internal async Task<(JsonElement Envelope, int ExitCode)> RunWithExitCodeAsync(ApprovalRequest request, bool preview, CancellationToken cancellationToken)
    {
        if (resources is not null && !resources.Contains(request.Command[0]))
        {
            return (Error(
                "writeNotInThisTool",
                $"This tool posts only {string.Join(" and ", resources.Order(StringComparer.Ordinal))} writes, and this is a {request.Command[0]} write. Nothing was posted."), ExitCodes.Error);
        }

        ApprovalRules current = rules?.Invoke() ?? ApprovalRules.AskForEveryWrite;
        IReadOnlyList<string> kinds = ApprovalRules.KindsOf(request.Kind, postsReply: request.Option("--body") is not null, resolves: request.Flag("--resolved"), editsWorkItems: request.Option("--work-item") is not null);
        if (current.For(kinds) == WriteRule.Deny)
        {
            return (Error("writeDenied", $"{current.DenialOf(kinds)} Nothing was posted."), ExitCodes.Error);
        }

        AdoReadConfiguration configuration;
        try
        {
            configuration = await configurationStore.LoadAsync(request.Option("--config"), cancellationToken);
        }
        catch (ConfigurationException exception)
        {
            return (Error(exception.Code, exception.Message), ExitCodes.Error);
        }

        if (configuration.OrganizationUrl != request.Organization)
        {
            return (Error(
                "organizationChanged",
                $"The configuration now points to {configuration.OrganizationUrl}, but this write was requested for {request.Organization}. Nothing was posted."), ExitCodes.Error);
        }

        if (_vault.ChangedSinceFirstRead(CredentialAccount.For(request.Organization)))
        {
            return (Error(
                "tokenChanged",
                $"The token for {request.Organization} was replaced or removed since this window read it. Nothing was posted; ask for the write again."), ExitCodes.Error);
        }

        // The post sends only what the person approved; a dry run sends nothing either way.
        WriteApproval approval = !preview && request.Approved is { } plan ? WriteApproval.Approved(plan) : WriteApproval.Granted;
        using var output = new StringWriter();
        CommandApplication application = new ToolComposition(
                // The command uses the configuration checked here, so a change on disk can't redirect it.
                new CheckedConfiguration(configuration, configurationStore.DefaultPath),
                new JsonOutput(output),
                timeProvider ?? TimeProvider.System,
                credentialVault: _vault,
                toolKind: ToolKind.Write,
                tokenOwners: tokenOwners)
            .CreateUmbrella(
                "ado-write",
                [
                    PullRequestWriteModule.Create(sessionFactory, approval),
                    WorkItemWriteModule.Create(sessionFactory, approval),
                    PipelineWriteModule.Create(sessionFactory, approval)
                ]);
        // The window's own options come first, so no saved argument, even one left waiting for a value, can take them.
        string[] arguments = [.. request.Command, .. preview ? ["--dry-run"] : Array.Empty<string>(), "--compact", .. request.Arguments];
        int exitCode = await application.InvokeAsync(arguments, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        return (document.RootElement.Clone(), exitCode);
    }

    /// <summary>A failure while posting: part of the write may have reached Azure DevOps.</summary>
    internal static JsonElement Failure(string code, string message) =>
        JsonSerializer.SerializeToElement(new { status = "error", errors = new[] { new { code, message } } });

    /// <summary>A refusal of this window's own, before any request: nothing reached Azure DevOps.</summary>
    internal static JsonElement Error(string code, string message) =>
        JsonSerializer.SerializeToElement(new { status = "error", refusedBeforeSending = true, errors = new[] { new { code, message } } });

    /// <summary>
    /// A vault that keeps the first secret it read for each account, so every run of the window uses the
    /// token the dry run showed. A token replaced or removed in the real vault since then stops the window
    /// instead (<see cref="ChangedSinceFirstRead"/>): it is neither the old token nor the new one.
    /// </summary>
    private sealed class FirstReadVault(ICredentialVault inner) : ICredentialVault
    {
        private readonly Dictionary<string, string?> _read = new(StringComparer.Ordinal);

        public string Kind => inner.Kind;

        public string? Read(string account)
        {
            if (!_read.TryGetValue(account, out string? secret))
            {
                secret = inner.Read(account);
                _read[account] = secret;
            }

            return secret;
        }

        public bool ChangedSinceFirstRead(string account) =>
            _read.TryGetValue(account, out string? first) && inner.Read(account) != first;

        public void Write(string account, string secret) => throw new NotSupportedException("The approval window never changes the credential vault.");

        public bool Remove(string account) => throw new NotSupportedException("The approval window never changes the credential vault.");
    }

    /// <summary>One configuration, already loaded and checked against the write's organization.</summary>
    private sealed class CheckedConfiguration(AdoReadConfiguration configuration, string defaultPath) : IConfigurationStore
    {
        public string DefaultPath => defaultPath;

        public Task<AdoReadConfiguration> LoadAsync(string? overridePath, CancellationToken cancellationToken) => Task.FromResult(configuration);

        public Task SaveAsync(string? overridePath, AdoReadConfiguration configuration, bool overwrite, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The approval window never changes the configuration.");
    }
}
