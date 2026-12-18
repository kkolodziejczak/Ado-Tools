using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.Commands;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoWrite.UnitTests.Approval;

/// <summary>
/// Batches, driven as an agent and the person use them: <c>batch create</c>, writes with
/// <c>--batch</c>, <c>batch submit</c>, the one window, and <c>batch show</c>.
/// </summary>
public sealed class BatchTests : IDisposable
{
    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly FakeWriteSessionFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ado-write-batch-" + Guid.NewGuid().ToString("N"));
    private readonly PendingWrites _pending;
    private readonly Clock _clock = new();
    private readonly BatchStore _batches;
    private readonly BatchWindow _window;
    private readonly FixedConfigurationStore _configuration = new();
    private string _rules = string.Empty;

    public BatchTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        _pending = new PendingWrites(Path.Combine(_root, "approvals"), TimeProvider.System);
        _batches = new BatchStore(Path.Combine(_root, "batches"), _clock);
        _window = new BatchWindow(_batches);
        _session.FakePullRequests.KeepsCreated = true;
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = 7,
            Status = CommentThreadStatus.Active,
            Comments = [Fabricated.CommentBy(1, "Please rename this.", Fabricated.Reviewer)]
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Create_ReturnsANewOpenBatchThatExpiresInADay()
    {
        (int exitCode, JsonElement envelope) = await Run("batch", "create");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("batchCreate", envelope.GetProperty("kind").GetString());
        JsonElement batch = envelope.GetProperty("results")[0];
        Assert.True(BatchStore.IsValidId(batch.GetProperty("batchId").GetString()));
        Assert.Equal("open", batch.GetProperty("state").GetString());
        Assert.Equal(TimeSpan.FromDays(1), batch.GetProperty("expiresAtUtc").GetDateTimeOffset() - batch.GetProperty("createdAtUtc").GetDateTimeOffset());
    }

    [Fact]
    public async Task AWriteWithBatch_IsAddedWithItsDryRun_AndNothingIsPostedOrOpened()
    {
        string batch = await CreateAsync();

        (int exitCode, JsonElement envelope) = await Run("pr", "comment", "create", "42", "--body", "First note.", "--batch", batch);
        (_, JsonElement second) = await Run("pr", "comment", "create", "42", "--thread", "7", "--body", "Renamed.", "--batch", batch);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pullRequestComment", envelope.GetProperty("kind").GetString());
        JsonElement added = envelope.GetProperty("results")[0];
        Assert.Equal("batched", added.GetProperty("outcome").GetString());
        Assert.Equal(batch, added.GetProperty("batchId").GetString());
        Assert.Equal(1, added.GetProperty("item").GetInt32());
        Assert.Equal("preview", added.GetProperty("preview")[0].GetProperty("outcome").GetString());
        Assert.StartsWith("First note.", added.GetProperty("preview")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, second.GetProperty("results")[0].GetProperty("item").GetInt32());
        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Empty(_session.FakePullRequests.CreatedComments);
        Assert.Null(_window.Id);
    }

    [Fact]
    public async Task AWriteWhoseDryRunFails_IsNotAdded_AndTheAgentGetsTheError()
    {
        string batch = await CreateAsync();

        (int exitCode, JsonElement envelope) = await Run("pr", "comment", "create", "42", "--thread", "999", "--body", "Nobody home.", "--batch", batch);

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("threadNotFound", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty((await Run("batch", "show", batch)).Envelope.GetProperty("results")[0].GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task AWriteWhoseDryRunIsStopped_IsNotLeftInTheBatch()
    {
        string batch = await CreateAsync();
        _session.FakePullRequests.LookupDelay = TimeSpan.FromSeconds(30);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        (int exitCode, _) = await Run(stop.Token, "pr", "comment", "create", "42", "--thread", "7", "--body", "Stopped.", "--batch", batch);

        _session.FakePullRequests.LookupDelay = TimeSpan.Zero;
        Assert.NotEqual(ExitCodes.Success, exitCode);
        Assert.Empty((await Run("batch", "show", batch)).Envelope.GetProperty("results")[0].GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task AWriteStillInItsDryRunWhenTheBatchIsSubmitted_NeverJoinsIt()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "In time.", "--batch", batch);
        _session.FakePullRequests.LookupDelay = TimeSpan.FromMilliseconds(600);
        Task<(int ExitCode, JsonElement Envelope)> late = Run("pr", "comment", "create", "42", "--body", "Too late.", "--batch", batch);
        await Task.Delay(200);
        _session.FakePullRequests.LookupDelay = TimeSpan.Zero;

        await Run("batch", "submit", batch);
        (int exitCode, JsonElement envelope) = await late;

        Assert.Equal("batchSubmitted", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        IReadOnlyList<ApprovalRequest?> shown = Assert.IsAssignableFrom<IReadOnlyList<ApprovalRequest?>>(_batches.Claim(batch));
        Assert.Contains("In time.", Assert.Single(shown)!.Option("--body"));
    }

    [Fact]
    public async Task ARefusalOfTheDryRunItself_ComesBackAsTheCommandsErrorEnvelope()
    {
        string batch = await CreateAsync();
        int loads = 0;
        _configuration.AfterLoad = () =>
        {
            if (++loads == 1)
            {
                _configuration.Organization = new Uri("https://dev.azure.com/second/");
            }
        };

        (int exitCode, JsonElement envelope) = await Run("pr", "comment", "create", "42", "--body", "Moved.", "--batch", batch);

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Equal("pullRequestComment", envelope.GetProperty("kind").GetString());
        Assert.Equal("error", envelope.GetProperty("status").GetString());
        Assert.Equal("organizationChanged", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.False(envelope.TryGetProperty("refusedBeforeSending", out _));
    }

    [Fact]
    public async Task TheWindow_KeepsWhatHappenedAfterEachWrite_AndMarksAWriteBeingSentUncertain()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "First.", "--batch", batch);
        await Run("pr", "comment", "create", "42", "--body", "Second.", "--batch", batch);
        await Run("batch", "submit", batch);
        BatchDocument? whilePosting = null;
        int sessions = 0;
        _factory.BeforeSession = _ =>
        {
            // Each write: its dry run, the check before posting, then the post. The sixth is the second post.
            if (++sessions == 6)
            {
                whilePosting = _batches.Show(batch);
            }
        };

        await Prompt(new ScriptedConsole([.. ApprovalKeys.Post, .. ApprovalKeys.Post]), batch);

        Assert.NotNull(whilePosting);
        Assert.Equal("inWindow", whilePosting.State);
        Assert.Equal(["posted", "uncertain"], whilePosting.Items.Select(item => item.State));
    }

    [Fact]
    public async Task ABatchWhoseWindowDied_SaysSo_AndItsUnshownWritesWereNotShown()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Never shown.", "--batch", batch);
        await Run("batch", "submit", batch);
        Assert.NotNull(_batches.Claim(batch));
        File.WriteAllText(Path.Combine(_batches.Directory, batch, "claim"), "window:2147483647");

        JsonElement shown = (await Run("batch", "show", batch)).Envelope.GetProperty("results")[0];

        Assert.Equal("closed", shown.GetProperty("state").GetString());
        Assert.Equal("notShown", shown.GetProperty("items")[0].GetProperty("state").GetString());
        Assert.Null(_batches.Claim(batch));
    }

    [Theory]
    [InlineData("--dry-run", "conflictingOptions")]
    [InlineData("--key", "bad key", "invalidKey")]
    public async Task AWriteThatCantBeChecked_IsRefusedBeforeItIsAdded(params string[] extraAndCode)
    {
        string batch = await CreateAsync();

        (int exitCode, JsonElement envelope) = await Run(["pr", "comment", "create", "42", "--body", "Note.", "--batch", batch, .. extraAndCode[..^1]]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(extraAndCode[^1], envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty((await Run("batch", "show", batch)).Envelope.GetProperty("results")[0].GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task ADeniedCommand_IsNotAdded()
    {
        string batch = await CreateAsync();
        _rules = "pr vote=deny";

        (int exitCode, JsonElement envelope) = await Run("pr", "vote", "42", "--vote", "approve", "--batch", batch);

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Equal("writeDenied", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("not-a-batch")]
    [InlineData("../approvals")]
    public async Task AnUnknownBatch_IsNotFound(string batch)
    {
        (int exitCode, JsonElement envelope) = await Run("pr", "comment", "create", "42", "--body", "Note.", "--batch", batch);
        (int showExit, _) = await Run("batch", "show", batch);

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("batchNotFound", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(ExitCodes.NotFound, showExit);
    }

    [Fact]
    public async Task ABatchOlderThanADay_IsGone()
    {
        string batch = await CreateAsync();
        _clock.Now += TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1);

        (int exitCode, JsonElement envelope) = await Run("pr", "comment", "create", "42", "--body", "Late.", "--batch", batch);
        await CreateAsync();

        Assert.Equal("batchNotFound", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.False(Directory.Exists(Path.Combine(_batches.Directory, batch)));
    }

    [Fact]
    public async Task Submit_OpensOneWindow_AndTheBatchCanNeitherGrowNorBeSubmittedAgain()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Note.", "--batch", batch);

        (int exitCode, JsonElement envelope) = await Run("batch", "submit", batch);
        (int again, JsonElement refused) = await Run("batch", "submit", batch);
        (int added, JsonElement late) = await Run("pr", "comment", "create", "42", "--body", "Late note.", "--batch", batch);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("pendingApproval", envelope.GetProperty("status").GetString());
        Assert.Equal(1, envelope.GetProperty("results")[0].GetProperty("writes").GetInt32());
        Assert.Equal(batch, _window.Id);
        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, again);
        Assert.Equal("batchSubmitted", refused.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, added);
        Assert.Equal("batchSubmitted", late.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task ABatchFileThatCantBeWritten_IsAnErrorEnvelope_ForAWriteAndForSubmit()
    {
        string batch = await CreateAsync();
        Directory.CreateDirectory(Path.Combine(_root, "batches", batch, "order.json"));

        (int added, JsonElement refused) = await Run("pr", "comment", "create", "42", "--body", "Note.", "--batch", batch);

        Assert.Equal(ExitCodes.Error, added);
        Assert.Equal("batchSaveFailed", refused.GetProperty("errors")[0].GetProperty("code").GetString());

        string other = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Note.", "--batch", other);
        Directory.CreateDirectory(Path.Combine(_root, "batches", other, "submitted"));

        (int submitted, JsonElement failed) = await Run("batch", "submit", other);

        Assert.Equal(ExitCodes.Error, submitted);
        Assert.Equal("batchSaveFailed", failed.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_window.Id);
    }

    [Fact]
    public async Task Submit_RefusesAnEmptyBatch()
    {
        string batch = await CreateAsync();

        (int exitCode, JsonElement envelope) = await Run("batch", "submit", batch);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("batchEmpty", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_window.Id);
    }

    [Fact]
    public async Task Submit_WhereNoWindowOpens_WithdrawsTheBatchForGood()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Note.", "--batch", batch);
        _window.Opens = false;

        (int exitCode, JsonElement envelope) = await Run("batch", "submit", batch);
        var console = new ScriptedConsole(ApprovalKeys.Post);
        await Prompt(console, batch);

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Equal("approvalWindowUnavailable", envelope.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Contains("This batch isn't waiting here", console.LastScreen);
        Assert.Equal("withdrawn", (await Run("batch", "show", batch)).Envelope.GetProperty("results")[0].GetProperty("state").GetString());
        Assert.Empty(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public async Task TheWindow_ShowsEachWriteInTurn_PostsOrSkipsIt_AndTheAgentReadsWhatHappened()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Posted note.", "--batch", batch);
        await Run("pr", "comment", "create", "42", "--body", "Skipped note.", "--batch", batch);
        await Run("pr", "comment", "create", "42", "--thread", "7", "--body", "Renamed.", "--batch", batch);
        await Run("batch", "submit", batch);
        _session.FakePullRequests.Threads.RemoveAll(thread => thread.Id == 7);
        var console = new ScriptedConsole([.. ApprovalKeys.Post, .. ApprovalKeys.Cancel]);

        await Prompt(console, batch);

        string first = console.Screens.First(screen => screen.Contains("To post this one, type 47", StringComparison.Ordinal));
        Assert.StartsWith($"Batch {batch[..8]} · write 1 of 3", first, StringComparison.Ordinal);
        Assert.Contains(">  1  PR 42 · comment", first);
        Assert.Contains("   2  PR 42 · comment", first);
        Assert.Contains("   3  PR 42 · reply in thread 7", first);
        Assert.Contains("  Posted note.", first);
        Assert.Contains(ApprovalScreen.BatchKeys("47"), first);
        PostedThread posted = Assert.Single(_session.FakePullRequests.CreatedThreads.Select(thread => new PostedThread(thread.Comments[0].Content)));
        Assert.StartsWith("Posted note.", posted.Text, StringComparison.Ordinal);
        Assert.Empty(_session.FakePullRequests.CreatedComments);
        Assert.Contains("1 of 3 posted", console.LastScreen);
        Assert.Contains("threadNotFound", console.LastScreen);

        JsonElement shown = (await Run("batch", "show", batch)).Envelope.GetProperty("results")[0];
        Assert.Equal("done", shown.GetProperty("state").GetString());
        Assert.Equal(["posted", "skipped", "failed"], shown.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("state").GetString()));
        Assert.False(Directory.Exists(Path.Combine(_batches.Directory, batch, "items")));
    }

    [Fact]
    public async Task ABatch_OpensInOneWindowOnly_AndNeverAgain()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Once.", "--batch", batch);
        await Run("batch", "submit", batch);
        await Prompt(new ScriptedConsole(ApprovalKeys.Post), batch);

        var again = new ScriptedConsole(ApprovalKeys.Post);
        await Prompt(again, batch);

        Assert.Single(_session.FakePullRequests.CreatedThreads);
        Assert.Contains("This batch isn't waiting here", again.LastScreen);
    }

    [Fact]
    public async Task ASubmittedBatch_NoWindowTookInFiveMinutes_CantBeOpenedLater()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Stale.", "--batch", batch);
        await Run("batch", "submit", batch);
        _clock.Now += TimeSpan.FromMinutes(6);

        var console = new ScriptedConsole(ApprovalKeys.Post);
        await Prompt(console, batch);

        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Contains("This batch isn't waiting here", console.LastScreen);
    }

    [Fact]
    public async Task ASubmittedBatch_NoWindowTookInFiveMinutes_ShowsWithdrawn()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Stale.", "--batch", batch);
        await Run("batch", "submit", batch);
        _clock.Now += TimeSpan.FromMinutes(6);

        (_, JsonElement shown) = await Run("batch", "show", batch);

        Assert.Equal("withdrawn", shown.GetProperty("results")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task ABatchNearItsEnd_CantBeOpened_SoCleanupNeverDeletesItUnderAWindow()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Late.", "--batch", batch);
        _clock.Now += TimeSpan.FromHours(23.5);
        await Run("batch", "submit", batch);

        var console = new ScriptedConsole(ApprovalKeys.Post);
        await Prompt(console, batch);

        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Contains("This batch isn't waiting here", console.LastScreen);
    }

    [Fact]
    public async Task AWriteOfABatch_FollowsTheRulesWhenItIsPosted()
    {
        string batch = await CreateAsync();
        await Run("pr", "comment", "create", "42", "--body", "Denied later.", "--batch", batch);
        await Run("batch", "submit", batch);

        var console = new ScriptedConsole(ApprovalKeys.Post);
        await new ApprovalPrompt(_pending, Runner(() => ApprovalRules.Parse("pr comment create=deny")), console, enterDelaySeconds: 0, codes: () => 47)
            .RunBatchAsync(_batches, batch, CancellationToken.None);

        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Contains("writeDenied", console.LastScreen);
    }

    [Fact]
    public void BatchIds_AreLowerCaseGuidsOnly()
    {
        Assert.True(BatchStore.IsValidId("3f2a1c9e-0000-4000-8000-000000000001"));
        Assert.False(BatchStore.IsValidId("3F2A1C9E-0000-4000-8000-000000000001"));
        Assert.False(BatchStore.IsValidId("20260101-000000-0123abcd"));
        Assert.False(BatchStore.IsValidId(null));
    }

    private async Task<string> CreateAsync() =>
        (await Run("batch", "create")).Envelope.GetProperty("results")[0].GetProperty("batchId").GetString()!;

    private Task Prompt(ScriptedConsole console, string batch) =>
        new ApprovalPrompt(_pending, Runner(), console, enterDelaySeconds: 0, codes: () => 47).RunBatchAsync(_batches, batch, CancellationToken.None);

    private ApprovalRunner Runner(Func<ApprovalRules>? rules = null) =>
        new(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System, rules: rules);

    private Task<(int ExitCode, JsonElement Envelope)> Run(params string[] args) => Run(CancellationToken.None, args);

    private async Task<(int ExitCode, JsonElement Envelope)> Run(CancellationToken cancellationToken, params string[] args)
    {
        var output = new StringWriter();
        int exitCode = await new ToolComposition(
                _configuration,
                new JsonOutput(output),
                TimeProvider.System,
                credentialVault: _vault,
                toolKind: ToolKind.Write,
                tokenOwners: new FakeTokenOwners())
            .CreateUmbrella(
                "ado-write",
                [
                    PullRequestWriteModule.Create(_factory, WriteApproval.Required(_pending, _window, ApprovalRules.Parse(_rules), _batches)),
                    WorkItemWriteModule.Create(_factory, WriteApproval.Required(_pending, _window, ApprovalRules.Parse(_rules), _batches)),
                    BatchModule.Create(_batches, _window)
                ])
            .InvokeAsync([.. args, "--compact"], cancellationToken);
        return (exitCode, JsonDocument.Parse(output.ToString()).RootElement.Clone());
    }

    private sealed record PostedThread(string Text);

    /// <summary>Opens nothing, so the test runs the window itself; when it "can't open", it withdraws the batch as the real window does.</summary>
    private sealed class BatchWindow(BatchStore batches) : IApprovalWindow
    {
        public string? Id { get; private set; }

        public bool Opens { get; set; } = true;

        public bool Open(string id, CancellationToken cancellationToken)
        {
            Id = id;
            return Opens || !batches.Withdraw(id);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
