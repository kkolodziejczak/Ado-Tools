using System.CommandLine;
using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.Commands;

namespace AdoWrite.UnitTests.Approval;

/// <summary>
/// The administrator's per-command rules: <c>allow</c> posts at once, <c>ask</c> opens the approval
/// window, <c>deny</c> refuses. A value that can't be read is ignored as a whole, so every write asks.
/// </summary>
public sealed class ApprovalRulesTests : IDisposable
{
    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly StringWriter _output = new();
    private readonly FakeWriteSessionFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ado-write-rules-" + Guid.NewGuid().ToString("N"));
    private readonly PendingWrites _pending;
    private readonly FakeApprovalWindow _window;

    public ApprovalRulesTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        _pending = new PendingWrites(Path.Combine(_root, "approvals"), TimeProvider.System);
        _window = new FakeApprovalWindow(_pending);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("on")]
    [InlineData("   ")]
    public void NoRules_EveryWriteAsks(string? value)
    {
        ApprovalRules rules = ApprovalRules.Parse(value);

        Assert.All(ApprovalRules.Commands.Values, kind => Assert.Equal(WriteRule.Ask, rules.For(kind)));
        Assert.Null(rules.Problem);
    }

    [Theory]
    [InlineData("off")]
    [InlineData(" OFF ")]
    [InlineData("default=allow")]
    public void Off_EveryWritePostsAtOnce(string value)
    {
        ApprovalRules rules = ApprovalRules.Parse(value);

        Assert.All(ApprovalRules.Commands.Values, kind => Assert.Equal(WriteRule.Allow, rules.For(kind)));
    }

    [Fact]
    public void Rules_NameCommandsAndTheRestFollowTheDefault()
    {
        ApprovalRules rules = ApprovalRules.Parse(" PR  Vote = Allow ;pr requeue=allow\nwork-item comment create=deny\r\n");

        Assert.Equal(WriteRule.Allow, rules.For("pullRequestVote"));
        Assert.Equal(WriteRule.Allow, rules.For("pullRequestRequeue"));
        Assert.Equal(WriteRule.Deny, rules.For("workItemComment"));
        Assert.Equal(WriteRule.Ask, rules.For("pullRequestComment"));
        Assert.Equal(WriteRule.Ask, rules.For("pullRequestCreate"));
        Assert.Null(rules.Problem);
    }

    [Fact]
    public void Default_AppliesToEveryCommandNoRuleNames()
    {
        ApprovalRules rules = ApprovalRules.Parse("default=deny;pr comment create=ask");

        Assert.Equal(WriteRule.Ask, rules.For("pullRequestComment"));
        Assert.Equal(WriteRule.Ask, rules.For("pullRequestReply"));
        Assert.Equal(WriteRule.Deny, rules.For("pullRequestVote"));
    }

    [Theory]
    [InlineData("pr vot=allow", "pr vot")]
    [InlineData("pr vote=maybe", "maybe")]
    [InlineData("pr vote", "pr vote")]
    [InlineData("pr vote=allow;pr vote=deny", "pr vote")]
    [InlineData("off;pr comment create=ask", "off")]
    [InlineData("default=allow;default=ask", "default")]
    [InlineData("pr vote=allow=deny", "pr vote=allow=deny")]
    [InlineData("=allow", "=allow")]
    public void UnreadableRules_AreIgnoredAsAWhole_SoEveryWriteAsks(string value, string named)
    {
        ApprovalRules rules = ApprovalRules.Parse(value);

        Assert.All(ApprovalRules.Commands.Values, kind => Assert.Equal(WriteRule.Ask, rules.For(kind)));
        Assert.Contains(named, rules.Problem);
    }

    [Fact]
    public void EveryShippedWriteCommand_HasARuleName()
    {
        RootCommand root = new ToolComposition(new FixedConfigurationStore(), new JsonOutput(_output), TimeProvider.System, credentialVault: _vault, toolKind: ToolKind.Write)
            .CreateUmbrella("ado-write", [PullRequestWriteModule.Create(_factory, WriteApproval.Granted), WorkItemWriteModule.Create(_factory, WriteApproval.Granted), PipelineWriteModule.Create(_factory, WriteApproval.Granted)])
            .RootCommand;
        string[] setup = ["auth", "config", "privacy", "approval"];

        string[] shipped =
        [
            .. root.Subcommands
                .Where(resource => !setup.Contains(resource.Name))
                .SelectMany(resource => Leaves(resource, resource.Name))
                .Order(StringComparer.Ordinal)
        ];

        Assert.Equal(shipped, ApprovalRules.Commands.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>The commands that run, named by their path below the tool: <c>pr comment create</c>, not the group <c>pr comment</c>.</summary>
    private static IEnumerable<string> Leaves(Command command, string path) =>
        command.Subcommands.Count == 0
            ? [path]
            : command.Subcommands.SelectMany(child => Leaves(child, $"{path} {child.Name}"));

    [Theory]
    [InlineData("pr comment=allow", "pr comment create")]
    [InlineData("pr reply=deny", "pr comment create")]
    [InlineData("pr resolve=allow", "pr thread resolve")]
    [InlineData("pr unresolve=allow", "pr thread unresolve")]
    [InlineData("work-item comment=allow", "work-item comment create")]
    public void AnOldCommandName_IsIgnoredAndNamesTheNewOne(string value, string renamed)
    {
        ApprovalRules rules = ApprovalRules.Parse(value);

        Assert.Contains($"is now called '{renamed}'", rules.Problem);
        Assert.All(ApprovalRules.Commands.Values, kinds => Assert.Equal(WriteRule.Ask, rules.For(kinds)));
    }

    [Fact]
    public async Task APullRequestUpdateThatLinksWorkItems_FollowsTheWorkItemUpdateRuleToo()
    {
        int exitCode = await Run("pr update=allow;work-item update=deny", "pr", "update", "42", "--work-item", "7");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Contains("'work-item update' writes, and this 'pr update' links work items", Envelope().GetProperty("errors")[0].GetProperty("message").GetString());
        Assert.Null(_factory.Pat);
    }

    [Fact]
    public async Task APullRequestCreateThatLinksWorkItems_FollowsTheWorkItemUpdateRuleToo()
    {
        int exitCode = await Run("pr create=allow;work-item update=deny", "pr", "create", "--project", Fabricated.Project, "--repository", "app", "--source", "feature/x", "--title", "T", "--work-item", "7");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Contains("'work-item update' writes, and this 'pr create' links work items", Envelope().GetProperty("errors")[0].GetProperty("message").GetString());
        Assert.Null(_factory.Pat);
    }

    [Fact]
    public async Task Allow_PostsAtOnceWithoutAWindow()
    {
        int exitCode = await Run("pr vote=allow", "pr", "vote", "42", "--vote", "approve");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("success", Envelope().GetProperty("status").GetString());
        Assert.Single(_session.FakeReviews.Votes);
        Assert.Empty(_window.Opened);
    }

    [Theory]
    [InlineData("pr thread resolve=allow;pr comment create=deny", "resolve")]
    [InlineData("pr thread unresolve=allow;pr comment create=deny", "unresolve")]
    [InlineData("pr thread resolve=deny;pr comment create=allow", "resolve")]
    public async Task AThreadStatusChangeWithAReply_FollowsTheStricterOfItsRuleAndTheReplyRule(string rules, string verb)
    {
        int exitCode = await Run(rules, "pr", "thread", verb, "42", "--thread", "7", "--body", "Done");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Equal("writeDenied", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_factory.Pat);
    }

    [Theory]
    [InlineData("pr comment create=allow;pr thread resolve=deny", "'pr thread resolve' writes, and this 'pr comment create' resolves its thread")]
    [InlineData("pr comment create=deny;pr thread resolve=allow", "'pr comment create' writes.")]
    public async Task ACommentPostedResolved_FollowsTheStricterOfTheCommentAndResolveRules(string rules, string named)
    {
        int exitCode = await Run(rules, "pr", "comment", "create", "42", "--body", "How to test.", "--resolved");
        await Run("", "pr", "comment", "create", "42", "--body", "Saved.", "--resolved");
        ApprovalRequest request = Assert.IsType<ApprovalRequest>(_window.Claimed.Single());

        JsonElement windowResult = await new ApprovalRunner(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System, rules: () => ApprovalRules.Parse(rules))
            .RunAsync(request, preview: false, CancellationToken.None);

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Contains(named, JsonDocument.Parse(_output.ToString().Split('\n')[0]).RootElement.GetProperty("errors")[0].GetProperty("message").GetString());
        Assert.Contains(named, windowResult.GetProperty("errors")[0].GetProperty("message").GetString());
        Assert.Empty(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public async Task ACommentNotPostedResolved_FollowsOnlyTheCommentRule()
    {
        int exitCode = await Run("pr comment create=allow;pr thread resolve=deny", "pr", "comment", "create", "42", "--body", "Open question.");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Single(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public async Task AThreadStatusChangeWithAReply_AsksWhenTheReplyRuleAsks()
    {
        int exitCode = await Run("pr thread resolve=allow", "pr", "thread", "resolve", "42", "--thread", "7", "--body", "Done");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Single(_window.Opened);
        Assert.Null(_factory.Pat);
    }

    [Fact]
    public async Task IgnoredRules_AreReportedAlsoWhenNoWindowCanOpen()
    {
        _window.Opens = false;

        await Run("pr vote=alow", "pr", "vote", "42", "--vote", "approve");

        JsonElement error = Assert.Single(Envelope().GetProperty("errors").EnumerateArray());
        Assert.Equal("approvalWindowUnavailable", error.GetProperty("code").GetString());
        Assert.Contains("alow", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Deny_RefusesWithoutSavingOrPosting()
    {
        int exitCode = await Run("pr comment create=deny", "pr", "comment", "create", "42", "--body", "Denied");

        Assert.Equal(ExitCodes.Error, exitCode);
        JsonElement error = Envelope().GetProperty("errors")[0];
        Assert.Equal("writeDenied", error.GetProperty("code").GetString());
        Assert.Contains("pr comment", error.GetProperty("message").GetString());
        Assert.Null(_factory.Pat);
        Assert.Empty(_window.Opened);
        Assert.False(Directory.Exists(_pending.Directory) && Directory.EnumerateFileSystemEntries(_pending.Directory).Any());
    }

    [Fact]
    public async Task Deny_StillAllowsADryRun()
    {
        int exitCode = await Run("pr comment create=deny", "pr", "comment", "create", "42", "--body", "Preview", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("preview", Envelope().GetProperty("results")[0].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Ask_OpensTheWindow_WhileOtherCommandsAreAllowed()
    {
        int exitCode = await Run("default=allow;pr comment create=ask", "pr", "comment", "create", "42", "--body", "Asks");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pendingApproval", Envelope().GetProperty("status").GetString());
        Assert.Single(_window.Opened);
        Assert.Null(_factory.Pat);
    }

    [Fact]
    public async Task UnreadableRules_AskAndSaySoInTheResult()
    {
        int exitCode = await Run("pr vote=alow", "pr", "vote", "42", "--vote", "approve");

        Assert.Equal(ExitCodes.Success, exitCode);
        JsonElement envelope = Envelope();
        Assert.Equal("pendingApproval", envelope.GetProperty("status").GetString());
        JsonElement warning = envelope.GetProperty("errors")[0];
        Assert.Equal("approvalRulesIgnored", warning.GetProperty("code").GetString());
        Assert.Contains("alow", warning.GetProperty("message").GetString());
        Assert.Single(_window.Opened);
    }

    [Fact]
    public async Task AWindowRefusesAWriteItsCommandWasDeniedForSinceItWasSaved()
    {
        await Run("", "pr", "comment", "create", "42", "--body", "Saved before the rule");
        ApprovalRequest request = Assert.IsType<ApprovalRequest>(_window.Claimed.Single());

        JsonElement result = await new ApprovalRunner(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System, rules: () => ApprovalRules.Parse("pr comment create=deny"))
            .RunAsync(request, preview: false, CancellationToken.None);

        Assert.Equal("writeDenied", result.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_factory.Pat);
    }

    [Theory]
    [InlineData("pr thread resolve=allow;pr comment create=deny", "'pr comment create' writes, and this 'pr thread resolve' posts a reply")]
    [InlineData("pr thread resolve=deny", "'pr thread resolve' writes")]
    public async Task ADenialNamesTheRuleThatDeniedIt(string rules, string named)
    {
        int exitCode = await Run(rules, "pr", "thread", "resolve", "42", "--thread", "7", "--body", "Done");
        await Run("", "pr", "thread", "resolve", "42", "--thread", "7", "--body", "Saved");
        ApprovalRequest request = Assert.IsType<ApprovalRequest>(_window.Claimed.Single());

        JsonElement windowResult = await new ApprovalRunner(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System, rules: () => ApprovalRules.Parse(rules))
            .RunAsync(request, preview: false, CancellationToken.None);

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Contains(named, JsonDocument.Parse(_output.ToString().Split('\n')[0]).RootElement.GetProperty("errors")[0].GetProperty("message").GetString());
        Assert.Contains(named, windowResult.GetProperty("errors")[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task AWindowReadsTheRulesAgainBeforeEachRun_SoADenyWhileItIsOpenStopsThePost()
    {
        await Run("", "pr", "comment", "create", "42", "--body", "Denied while open");
        ApprovalRequest request = Assert.IsType<ApprovalRequest>(_window.Claimed.Single());
        string current = "";
        var runner = new ApprovalRunner(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System, rules: () => ApprovalRules.Parse(current));

        JsonElement preview = await runner.RunAsync(request, preview: true, CancellationToken.None);
        current = "pr comment create=deny";
        JsonElement post = await runner.RunAsync(request, preview: false, CancellationToken.None);

        Assert.Equal("success", preview.GetProperty("status").GetString());
        Assert.Equal("writeDenied", post.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(_session.FakePullRequests.Threads);
    }

    private JsonElement Envelope() => JsonDocument.Parse(_output.ToString()).RootElement;

    private Task<int> Run(string rules, params string[] args) =>
        new ToolComposition(
                new FixedConfigurationStore(),
                new JsonOutput(_output),
                TimeProvider.System,
                credentialVault: _vault,
                toolKind: ToolKind.Write,
                tokenOwners: new FakeTokenOwners())
            .CreateUmbrella(
                "ado-write",
                [
                    PullRequestWriteModule.Create(_factory, WriteApproval.Required(_pending, _window, ApprovalRules.Parse(rules))),
                    WorkItemWriteModule.Create(_factory, WriteApproval.Required(_pending, _window, ApprovalRules.Parse(rules)))
                ])
            .InvokeAsync([.. args, "--compact"], CancellationToken.None);
}
