using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Commands;
using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;

namespace AdoWrite.UnitTests.Approval;

public sealed class ApprovalPromptTests : IDisposable
{
    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly FakeWriteSessionFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ado-write-prompt-" + Guid.NewGuid().ToString("N"));
    private readonly PendingWrites _pending;

    public ApprovalPromptTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        _pending = new PendingWrites(_root, TimeProvider.System);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Enter_PostsTheWriteOnlyAfterItsDryRunWasShown()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Why twice?", "--agent", "Claude Opus 5.5");
        var console = new ScriptedConsole(Post);
        int postedBeforeEnter = -1;
        console.BeforeKey = index => postedBeforeEnter = index == 0 ? _session.FakePullRequests.CreatedThreads.Count : postedBeforeEnter;

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains("PR 42 · comment", read);
        Assert.Contains($"Organization: {Fabricated.Organization}", read);
        Assert.Contains($"Posted as: {Fabricated.Author.DisplayName}", read);
        Assert.Contains("Requested by: Claude Opus 5.5", read);
        Assert.Contains("  Why twice?", read);
        Assert.Contains(ApprovalScreen.PostKeys("47"), read);
        Assert.Equal(0, postedBeforeEnter);
        Assert.Single(_session.FakePullRequests.CreatedThreads);
        Assert.Contains("Done: created · ", console.LastScreen);
    }

    [Fact]
    public async Task EscThenEnter_CancelsAndNothingIsPosted()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Not this one");
        var console = new ScriptedConsole(Cancel);

        await Prompt(console, id);

        Assert.Empty(_session.FakeWorkItems.Added);
        Assert.Empty(Directory.GetDirectories(_root));
        Assert.Equal(2, console.Reads.Count);
    }

    [Theory]
    [InlineData(ConsoleKey.Enter)]
    [InlineData(ConsoleKey.Escape)]
    [InlineData(ConsoleKey.N)]
    [InlineData(ConsoleKey.Spacebar)]
    public async Task NoSingleKey_DecidesTheWrite(ConsoleKey key)
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Not this one");
        var console = new ScriptedConsole([key, key == ConsoleKey.Escape ? ConsoleKey.Spacebar : ConsoleKey.Escape, ConsoleKey.Spacebar, .. Post]);

        await Prompt(console, id);

        Assert.Single(_session.FakeWorkItems.Added);
    }

    [Fact]
    public async Task AWrongCode_ClearsTheEntryAndCancelsNothing()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Typed twice");
        var console = new ScriptedConsole([ConsoleKey.D4, ConsoleKey.D1, ConsoleKey.Enter, .. Post]);

        await Prompt(console, id);

        Assert.Contains("Code 41 is not 47. Type it again.", console.Screens.Single(screen => screen.Contains("Code 41", StringComparison.Ordinal)));
        Assert.Single(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public async Task Backspace_CorrectsATypedDigit()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Corrected");
        var console = new ScriptedConsole(ConsoleKey.D4, ConsoleKey.D1, ConsoleKey.Backspace, ConsoleKey.NumPad7, ConsoleKey.Enter);

        await Prompt(console, id);

        Assert.Single(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public async Task TheCode_IsShownInLargeDigitsAndNamedInTheKeys()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Read me");
        var console = new ScriptedConsole(Cancel);

        await Prompt(console, id);

        string[] screen = console.Screens[1].Split('\n');
        Assert.Equal(
            new[] { "  ██  ██  ▀▀▀▀██", "  ▀▀▀▀██      ██", "      ▀▀      ▀▀" },
            screen.SkipWhile(line => !line.Contains('█', StringComparison.Ordinal)).Take(3).Select(row => row.TrimEnd()));
        Assert.Equal(ApprovalScreen.PostKeys("47"), screen[^2]);
        Assert.Equal("Code: _", screen[^1]);
    }

    [Fact]
    public async Task Window_DeletesTheWriteWhenItCloses_SoNoOtherWindowCanPostIt()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Once");

        await Prompt(new ScriptedConsole([.. Post, .. Post]), id);
        await Prompt(new ScriptedConsole([.. Post, .. Post]), id);

        Assert.Single(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public async Task FailedDryRun_CannotBePosted()
    {
        string id = await Save("pr", "comment", "create", "42", "--thread", "999", "--body", "Nobody home");
        var console = new ScriptedConsole([.. Post, .. Post]);

        await Prompt(console, id);

        Assert.Empty(_session.FakePullRequests.CreatedComments);
        Assert.Contains("The dry run failed, so this write can't be posted", console.LastScreen);
        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task Changed_SinceTheDryRunWasRead_IsShownAgainAndNeedsAnotherEnter()
    {
        AddThread(7, CommentThreadStatus.Active);
        string id = await Save("pr", "thread", "resolve", "42", "--thread", "7");
        var console = new ScriptedConsole([.. Post, .. Cancel]);
        console.BeforeKey = index =>
        {
            if (index == 0)
            {
                _session.FakePullRequests.ChangeStatusElsewhere(7, CommentThreadStatus.WontFix);
            }
        };

        await Prompt(console, id);

        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.Contains("It changed since you read it", console.LastScreen);
        Assert.Contains("Thread status: wontFix → wontFix", console.LastScreen);
    }

    [Fact]
    public async Task TheCode_IsShownOnlyAfterTheWriteWasShownForTwoSeconds()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Read me first");
        var console = new ScriptedConsole(Post);

        await new ApprovalPrompt(_pending, Runner(), console, codes: () => 47).RunAsync(id, CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)], console.Waits.Select(wait => wait.Duration));
        Assert.All(console.Waits, wait => Assert.Contains("Read it first: the code to post it shows in", wait.Screen));
        Assert.All(console.Waits, wait => Assert.DoesNotContain("type 47", wait.Screen));
        Assert.All(console.Waits, wait => Assert.DoesNotContain("Code: ", wait.Screen));
        Assert.Equal(0, console.Waits[^1].ReadsBefore);
        Assert.True(console.Reads[0].DiscardedAfterLastDraw);
        Assert.Single(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public async Task KeysTypedDuringTheCountdown_DoNotCount_EvenTheRightCode()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Not this");
        var console = new ScriptedConsole(Cancel) { TypedDuringWaits = [.. Post] };

        await new ApprovalPrompt(_pending, Runner(), console, codes: () => 47).RunAsync(id, CancellationToken.None);

        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Equal([ConsoleKey.Escape, ConsoleKey.Enter], console.Reads.Select(read => read.Key).Take(2));
    }

    [Fact]
    public async Task Resolve_WhoseReplyIsAlreadyPosted_StillSetsTheApprovedStatus()
    {
        string chart = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "agent")).FullName, "chart.png");
        await File.WriteAllBytesAsync(chart, [1, 2, 3]);
        AddThread(7, CommentThreadStatus.Active);
        _session.FakePullRequests.KeepsCreated = true;
        string first = await Save("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Done", "--attach", chart);
        await Prompt(new ScriptedConsole(Post), first);
        _session.FakePullRequests.ChangeStatusElsewhere(7, CommentThreadStatus.Active);
        string again = await Save("pr", "thread", "resolve", "42", "--thread", "7", "--body", "Done", "--attach", chart);
        var console = new ScriptedConsole(Post);

        await Prompt(console, again);

        Assert.Contains("duplicate", console.Screens[1]);
        Assert.Contains("Done: changed", console.LastScreen);
        Assert.Equal(CommentThreadStatus.Fixed, _session.FakePullRequests.StatusUpdates[^1].Status);
        Assert.Single(_session.FakePullRequests.CreatedComments);
    }

    [Fact]
    public async Task PersonMentionedByMailAndById_IsShownAndPostedOnce()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Hi", "--mention", "reviewer@example.com", "--mention", Fabricated.Reviewer.Id.ToString());
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Contains("Mentions: Example Reviewer (reviewer@example.com)\n", console.Screens[1] + "\n");
        string posted = Assert.Single(_session.FakeWorkItems.Added).Markdown;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(posted, "@<"));
    }

    [Fact]
    public async Task KeysTypedBeforeAScreenWasShown_NeverDecideIt()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Read me first");
        var console = new ScriptedConsole([.. Post, .. Post]);

        await Prompt(console, id);

        Assert.True(console.Reads[0].DiscardedAfterLastDraw);
        Assert.True(console.Reads[^1].DiscardedAfterLastDraw);
    }

    [Fact]
    public async Task OrganizationChanged_AfterTheWriteWasRequested_CannotBePosted()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Internal note");
        var console = new ScriptedConsole(Post);
        var other = new FixedConfigurationStore { Organization = new Uri("https://dev.azure.com/second/") };

        await new ApprovalPrompt(_pending, new ApprovalRunner(other, _factory, _vault, new FakeTokenOwners(), TimeProvider.System), console, enterDelaySeconds: 0, codes: () => 47)
            .RunAsync(id, CancellationToken.None);

        Assert.Empty(_session.FakeWorkItems.Added);
        Assert.Contains("organizationChanged", console.LastScreen);
    }

    [Fact]
    public async Task Post_IsRefused_WhenTheTokenWasReplacedSinceTheDryRun()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "As me");
        _factory.BeforeSession = session =>
        {
            if (session == 2)
            {
                _vault.Write(CredentialAccount.For(Fabricated.Organization), "someone-elses-token");
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakeWorkItems.Added);
        Assert.Contains("tokenChanged", console.LastScreen);
        Assert.DoesNotContain("may have reached", console.LastScreen);
    }

    [Fact]
    public async Task Post_IsRefused_WhenTheTokenWasRemovedSinceTheDryRun()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Logged out");
        _factory.BeforeSession = session =>
        {
            if (session == 2)
            {
                _vault.Remove(CredentialAccount.For(Fabricated.Organization));
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakeWorkItems.Added);
        Assert.Contains("tokenChanged", console.LastScreen);
    }

    [Fact]
    public async Task ARefusalBeforeAnythingWasSent_DoesNotWarnThatPartMayHaveReachedAzureDevOps()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Denied while open");
        int reads = 0;
        var console = new ScriptedConsole(Post);
        var runner = new ApprovalRunner(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System, rules: () => ApprovalRules.Parse(++reads >= 3 ? "pr comment create=deny" : ""));

        await new ApprovalPrompt(_pending, runner, console, enterDelaySeconds: 0, codes: () => 47).RunAsync(id, CancellationToken.None);

        Assert.Contains("writeDenied", console.LastScreen);
        Assert.DoesNotContain("may have reached", console.LastScreen);
    }

    [Fact]
    public async Task SliceTool_RunsOnlyItsOwnWrites()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Not for the work-item tool");
        var console = new ScriptedConsole(Post);
        var workItemsOnly = new ApprovalRunner(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System, resources: new HashSet<string> { "work-item" });

        await new ApprovalPrompt(_pending, workItemsOnly, console, enterDelaySeconds: 0, codes: () => 47).RunAsync(id, CancellationToken.None);

        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Contains("writeNotInThisTool", console.LastScreen);
    }

    [Fact]
    public async Task FailedPost_IsReportedAsNotPosted()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Will fail");
        var console = new ScriptedConsole(Post);
        console.BeforeKey = index =>
        {
            if (index == 0)
            {
                _session.FakeWorkItems.AddCommentFailure = Fabricated.NotFound();
            }
        };

        await Prompt(console, id);

        Assert.Contains("Not posted, or only partly", console.LastScreen);
        Assert.DoesNotContain("Done: ", console.LastScreen);
    }

    [Fact]
    public async Task AttachmentChangedAfterTheLastDryRun_IsNotPosted()
    {
        string chart = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "agent")).FullName, "chart.png");
        await File.WriteAllBytesAsync(chart, [1, 2, 3]);
        string id = await Save("work-item", "comment", "create", "7", "--body", "See chart", "--attach", chart);
        string copy = Assert.Single(Directory.GetFiles(Path.Combine(_root, id, "attachments"), "*", SearchOption.AllDirectories));
        // The second dry run has read the copy when its session opens; the post reads it again.
        _factory.BeforeSession = session =>
        {
            if (session == 2)
            {
                File.WriteAllBytes(copy, [6, 6, 6]);
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakeWorkItems.Uploads);
        Assert.Empty(_session.FakeWorkItems.Added);
        Assert.Contains("attachmentChanged", console.LastScreen);
    }

    [Fact]
    public async Task NewWorkItem_ShowsEveryFieldAndTheBodyThenCreatesItOnce()
    {
        string id = await Save(
            "work-item", "create", "--project", Fabricated.Project, "--type", "Bug", "--title", "Login fails", "--body", "Open the app",
            "--tag", "payments", "--field", "Microsoft.VSTS.Common.Priority=2");
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains("New work item · Bug", read);
        Assert.Contains("Bug: Login fails", read);
        Assert.Contains("Tags: payments", read);
        Assert.Contains("Microsoft.VSTS.Common.Priority: 2", read);
        Assert.Contains("Body goes to: Microsoft.VSTS.TCM.ReproSteps", read);
        Assert.Contains("Open the app", read);
        Assert.DoesNotContain("ado-write:", read);
        Assert.DoesNotContain("Repository:", read);
        Assert.Single(_session.FakeWorkItemEdits.Creates, create => !create.ValidateOnly);
        Assert.Contains("Done: created · ", console.LastScreen);
    }

    [Fact]
    public async Task StateChange_ShowsTheMoveThenSendsItAtTheRevisionShown()
    {
        _session.FakeWorkItemEdits.Items[Fabricated.WorkItemId] = Commands.WorkItemUpdateToolTests.BugIn("New");
        string id = await Save("work-item", "update", "7", "--state", "Closed", "--reason", "Fixed");
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains("Work item 7 · update, state Closed", read);
        Assert.Contains("Bug 7: Login fails", read);
        Assert.Contains("State: New → Closed\n  Reason: (none) → Fixed", read);
        var sent = _session.FakeWorkItemEdits.Updates.Single(update => !update.ValidateOnly);
        Assert.Equal(3, sent.Patch.Single(operation => operation.Path == "/rev").Value);
        Assert.Contains("Done: updated · ", console.LastScreen);
    }

    [Fact]
    public async Task Merge_OfAPullRequestRetargetedAfterItWasShown_IsNotSent()
    {
        string id = await Save("pr", "merge", "42");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePullRequests.TargetRefName = "refs/heads/release";
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakeUpdates.Updates);
        Assert.Contains("pullRequestChanged", console.LastScreen);
    }

    [Fact]
    public async Task Merge_ApprovedWithoutACommit_IsNotSentOnceOneArrives()
    {
        _session.FakePullRequests.SourceCommitId = null!;
        string id = await Save("pr", "merge", "42");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePullRequests.SourceCommitId = "pushed-later";
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakeUpdates.Updates);
        Assert.Contains("pullRequestChanged", console.LastScreen);
    }

    [Fact]
    public async Task Merge_KeepsTheStrategyTheWindowShowed()
    {
        _session.FakePullRequests.CompletionOptions = new GitPullRequestCompletionOptions { MergeStrategy = GitPullRequestMergeStrategy.Squash };
        string id = await Save("pr", "merge", "42");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePullRequests.CompletionOptions = new GitPullRequestCompletionOptions { MergeStrategy = GitPullRequestMergeStrategy.Rebase };
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Equal(GitPullRequestMergeStrategy.Squash, Assert.Single(_session.FakeUpdates.Updates).CompletionOptions.MergeStrategy);
    }

    [Fact]
    public async Task StageApproval_OfAStageRunAgainAfterItWasShown_IsNotSent()
    {
        string id = await Save("pipeline", "stage", "approve", "9002", "--stage", "Deploy to test", "--project", Fabricated.Project);
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                Guid again = Guid.NewGuid();
                _session.FakePipelines.Timeline.Add(new AdoWrite.AzureDevOps.TimelineEntry(again, FakePipelineClient.CheckpointId, "Checkpoint.Approval", "Approval", null, "inProgress"));
                _session.FakePipelines.Approvals[again] = new AdoWrite.AzureDevOps.StageApprovalInfo(again, "pending", [Fabricated.Author.DisplayName], null);
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakePipelines.Decisions);
        Assert.Contains("stageChanged", console.LastScreen);
    }

    [Fact]
    public async Task RunCreate_StartsThePipelineTheWindowShowed_EvenIfItsNameMovedMeanwhile()
    {
        string id = await Save("pipeline", "run", "create", "Deploy Web", "--branch", "main", "--project", Fabricated.Project);
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePipelines.Definitions[0] = new AdoWrite.AzureDevOps.PipelineRef(31, "Deploy Web (old)", @"\Deploy");
                _session.FakePipelines.Definitions.Add(new AdoWrite.AzureDevOps.PipelineRef(88, "Deploy Web", @"\Deploy"));
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Equal(31, Assert.Single(_session.FakePipelines.Started).PipelineId);
    }

    [Fact]
    public async Task PullRequestUpdate_AddsTheReviewerTheWindowShowed()
    {
        _session.FakePeople.Matches["lead@example.com"] = [Fabricated.Author];
        string id = await Save("pr", "update", "42", "--reviewer", "lead@example.com");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePeople.Matches["lead@example.com"] = [new Person(Guid.NewGuid(), Fabricated.Author.DisplayName)];
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Equal([Fabricated.Author.Id], _session.FakeUpdates.AddedReviewers);
    }

    [Fact]
    public async Task CommentEdit_OfACommentChangedAfterItWasShown_IsNotSent()
    {
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = 7,
            Status = CommentThreadStatus.Active,
            Comments = [Fabricated.CommentBy(1, "Retry once.")]
        });
        string id = await Save("pr", "comment", "update", "42", "--thread", "7", "--comment", "1", "--body", "Retry three times.");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePullRequests.Threads[0].Comments[0].Content = "Retry twice, edited elsewhere.";
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakePullRequests.CommentUpdates);
        Assert.Contains("commentChanged", console.LastScreen);
    }

    [Fact]
    public async Task StateChange_ToAnItemEditedAfterItWasShown_IsNotSent()
    {
        _session.FakeWorkItemEdits.Items[Fabricated.WorkItemId] = Commands.WorkItemUpdateToolTests.BugIn("New");
        string id = await Save("work-item", "update", "7", "--state", "Closed");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakeWorkItemEdits.Items[Fabricated.WorkItemId].Rev = 4;
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.DoesNotContain(_session.FakeWorkItemEdits.Updates, update => !update.ValidateOnly);
        Assert.Contains("workItemChanged", console.LastScreen);
    }

    [Fact]
    public async Task ExistingPullRequest_ThatIsGoneBeforeThePost_IsNotCreated()
    {
        _session.FakeCreation.Active.Add(new GitPullRequest
        {
            PullRequestId = 77,
            Title = "Earlier",
            SourceRefName = "refs/heads/feature/retry",
            TargetRefName = "refs/heads/main"
        });
        string id = await Save("pr", "create", "--project", Fabricated.Project, "--repository", Fabricated.Repository, "--source", "feature/retry", "--title", "Retry", "--body", "Never shown");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakeCreation.Active.Clear();
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Contains("already", console.Screens[1]);
        Assert.Empty(_session.FakeCreation.Created);
        Assert.Contains("nothing was sent", console.LastScreen);
    }

    [Fact]
    public async Task NamedBuildShownInProgress_ThatFinishesBeforeThePost_IsNotRequeued()
    {
        Guid running = Guid.Parse("00000000-0000-0000-0000-00000000e001");
        Guid expired = Guid.Parse("00000000-0000-0000-0000-00000000e002");
        _session.FakeReviews.Evaluations.AddRange(
        [
            FakePullRequestReviewClient.Build(running, PolicyEvaluationStatus.Running, """{"buildId":504}""", "CI"),
            FakePullRequestReviewClient.Build(expired, PolicyEvaluationStatus.Approved, """{"isExpired":true,"buildId":501}""", "Lint")
        ]);
        string id = await Save("pr", "requeue", "42", "--evaluation", running.ToString(), "--evaluation", expired.ToString());
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakeReviews.Evaluations[0] = FakePullRequestReviewClient.Build(running, PolicyEvaluationStatus.Rejected, """{"isExpired":false,"buildId":504}""", "CI");
            }
        };

        await Prompt(new ScriptedConsole(Post), id);

        Assert.Equal([expired], _session.FakeReviews.Requeued.Select(requeue => requeue.EvaluationId));
    }

    [Fact]
    public async Task LineComment_OnAPullRequestThatGotNewChangesBeforeThePost_IsNotPosted()
    {
        string id = await Save("pr", "comment", "create", "42", "--file", "/src/App.cs", "--line", "2", "--body", "Why twice?");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePullRequests.Iterations.Add(new GitPullRequestIteration
                {
                    Id = 4,
                    SourceRefCommit = new GitCommitRef { CommitId = Fabricated.SourceCommit },
                    CommonRefCommit = new GitCommitRef { CommitId = Fabricated.BaseCommit }
                });
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.Contains("iterationChanged", console.LastScreen);
    }

    [Fact]
    public async Task MentionedPerson_IsPostedAsTheIdentityTheDryRunShowed()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Please look", "--mention", "reviewer@example.com");
        _factory.BeforeSession = session =>
        {
            if (session == 3)
            {
                _session.FakePeople.Matches["reviewer@example.com"] = [new Person(Guid.Parse("00000000-0000-0000-0000-00000000bad1"), "Someone Else")];
            }
        };

        await Prompt(new ScriptedConsole(Post), id);

        string posted = Assert.Single(_session.FakeWorkItems.Added).Markdown;
        Assert.Contains(Fabricated.Reviewer.Id.ToString("D").ToUpperInvariant(), posted);
        Assert.DoesNotContain("BAD1", posted);
    }

    [Theory]
    [InlineData("--body-file=BODY")]
    [InlineData("--body-file:BODY")]
    [InlineData("--attach=BODY")]
    [InlineData("--attach:BODY")]
    [InlineData("--attach")]
    [InlineData("--mention:someone@example.com")]
    [InlineData("--mention someone@example.com")]
    [InlineData("-m someone@example.com")]
    [InlineData(null)]
    public async Task HandWrittenRequest_ThatReadsAFileOutsideItsFolder_IsNeverShown(string? argument)
    {
        string body = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "agent")).FullName, "body.md");
        await File.WriteAllTextAsync(body, "Shown text");
        string id = "20260101-000000-0123abcd";
        Directory.CreateDirectory(Path.Combine(_root, id));
        string?[] arguments = argument is null ? ["7", "--body=Hi", null] : ["7", "--body=Hi", .. argument.Replace("BODY", body, StringComparison.Ordinal).Split(' ')];
        await File.WriteAllTextAsync(
            Path.Combine(_root, id, "request.json"),
            JsonSerializer.Serialize(new { id, kind = "workItemComment", arguments, organization = Fabricated.Organization, requestedAtUtc = DateTimeOffset.UtcNow }));

        Assert.Null(_pending.Claim(id));
        Assert.False(Directory.Exists(Path.Combine(_root, id)));
    }

    [Fact]
    public async Task UnknownWrite_SaysSoAndPostsNothing()
    {
        var console = new ScriptedConsole(Post);

        await Prompt(console, "20260101-000000-0123abcd");

        Assert.Contains("This write isn't waiting here", console.LastScreen);
        Assert.Empty(_session.FakePullRequests.CreatedThreads);
    }

    [Fact]
    public void Screen_ShowsControlAndDirectionCharactersAsCodes_SoTheTextCannotDisguiseItself()
    {
        JsonElement preview = Envelope(new { outcome = "preview", actingAs = "Example Author", text = "ok\u001b[2J\u001b[Hfake\b\r\u202Eevil\u2028next" });

        IReadOnlyList<ScreenLine> lines = ApprovalScreen.Render(Request("pullRequestComment", "42"), PromptStage.Ready, preview);

        string screen = string.Join('\n', lines.Select(line => line.Text));
        Assert.Contains("ok^[[2J^[[Hfake^H", screen);
        Assert.Contains("<U+202E>evil", screen);
        Assert.Equal("<U+2028>", ApprovalScreen.Printable("\u2028"));
        Assert.Equal("a<U+E0041>b", ApprovalScreen.Printable("a\U000E0041b"));
        Assert.DoesNotContain('\u2028', screen);
        Assert.DoesNotContain(screen.Replace("\n", string.Empty, StringComparison.Ordinal), character => char.IsControl(character));
    }

    [Theory]
    [InlineData("\uFE0F")]
    [InlineData("\U000E0100")]
    [InlineData("\u034F")]
    [InlineData("\u180B")]
    [InlineData("\u3164")]
    [InlineData("\uE000")]
    [InlineData("\u0378")]
    public void Screen_ShowsInvisibleCharactersAsCodes(string invisible)
    {
        string shown = ApprovalScreen.Printable("a" + invisible + "b");

        Assert.Equal($"a<U+{char.ConvertToUtf32(invisible, 0):X4}>b", shown);
    }

    [Fact]
    public void Screen_KeepsAccentsThatCombineWithALetter() =>
        Assert.Equal("e\u0301", ApprovalScreen.Printable("e\u0301"));

    [Fact]
    public async Task Screen_NamesThePeopleAMentionResolvedTo()
    {
        Guid byId = Guid.Parse("00000000-0000-0000-0000-00000000c003");
        _session.FakePeople.ById[byId] = new Person(byId, "Third Person");
        string id = await Save("work-item", "comment", "create", "7", "--body", "Hi", "--mention", "reviewer@example.com", "--mention", byId.ToString());
        var console = new ScriptedConsole(Cancel);

        await Prompt(console, id);

        Assert.Contains($"Mentions: {Fabricated.Reviewer.DisplayName} (reviewer@example.com), Third Person ({byId})", console.Screens[1]);
    }

    [Fact]
    public void Screen_TellsBuildsWithTheSameNameApart()
    {
        JsonElement preview = JsonSerializer.SerializeToElement(new
        {
            status = "success",
            results = new object[]
            {
                new { evaluationId = "00000000-0000-0000-0000-00000000e001", name = "CI", status = "rejected", buildId = 501, outcome = "preview" },
                new { evaluationId = "00000000-0000-0000-0000-00000000e002", name = "CI", status = "running", buildId = 502, outcome = "inProgress" }
            }
        });

        string screen = string.Join('\n', ApprovalScreen.Render(Request("pullRequestRequeue", "42"), PromptStage.Ready, preview).Select(line => line.Text));

        Assert.Contains("Build CI (evaluation 00000000-0000-0000-0000-00000000e001, build 501, rejected): preview", screen);
        Assert.Contains("Build CI (evaluation 00000000-0000-0000-0000-00000000e002, build 502, running): inProgress", screen);
    }

    [Fact]
    public void Screen_RepeatsWhereANewPullRequestGoesNextToTheKeys()
    {
        JsonElement preview = Envelope(new
        {
            outcome = "preview",
            title = "Add export",
            sourceRefName = "refs/heads/feature/export",
            targetRefName = "refs/heads/main",
            project = "Fabricated App",
            repository = "Fabricated.Repo",
            description = string.Join('\n', Enumerable.Repeat("long", 200))
        });

        IReadOnlyList<ScreenLine> lines = ApprovalScreen.Render(Request("pullRequestCreate", "--title=Add export"), PromptStage.Ready, preview, entry: CodeEntry.New(47));

        Assert.Contains("Fabricated App/Fabricated.Repo  feature/export → main", lines[^8].Text);
        Assert.Equal(ApprovalScreen.PostKeys("47"), lines[^2].Text);
    }

    [Fact]
    public void Done_SaysWhatHappenedToTheReplyAsWellAsTheStatus()
    {
        JsonElement posted = Envelope(new { outcome = "unchanged", url = "https://example.invalid/42", comment = new { outcome = "created" } });

        Assert.Equal("unchanged, reply created · https://example.invalid/42", ApprovalPreview.Done(posted));
    }

    [Fact]
    public void Screen_NamesThePullRequestTheDryRunResolved_NotTheLastSegmentOfTheUrl()
    {
        ApprovalRequest request = Request("pullRequestComment", "https://dev.azure.com/fabricated/p/_apis/git/repositories/r/pullRequests/42/threads/7");
        JsonElement preview = Envelope(new { outcome = "preview", target = "pullRequest", targetId = 42, actingAs = "Example Author", text = "Hi" });

        string screen = string.Join('\n', ApprovalScreen.Render(request, PromptStage.Ready, preview).Select(line => line.Text));

        Assert.StartsWith("PR 42 · comment", screen);
        Assert.DoesNotContain("PR 7", screen);
    }

    [Fact]
    public void Screen_ShowsWhatAPullRequestWillBeCreatedWith()
    {
        JsonElement preview = Envelope(new
        {
            outcome = "preview",
            title = "Add export",
            sourceRefName = "refs/heads/feature/export",
            targetRefName = "refs/heads/main",
            isDraft = true,
            project = "Fabricated App",
            repository = "Fabricated.Repo",
            reviewers = new[] { new { input = "reviewer@example.com" } },
            workItems = new[] { 7 },
            actingAs = "Example Author",
            description = "Adds CSV export.\n<!-- ado-write:planted -->"
        });

        string screen = string.Join('\n', ApprovalScreen.Render(Request("pullRequestCreate", "--title=Add export"), PromptStage.Ready, preview).Select(line => line.Text));

        Assert.Contains("Repository: Fabricated App/Fabricated.Repo  feature/export → main", screen);
        Assert.Contains("Draft: yes", screen);
        Assert.Contains("Reviewers: reviewer@example.com", screen);
        Assert.Contains("Work items: 7", screen);
        Assert.Contains("Adds CSV export.", screen);
        Assert.Contains("<!-- ado-write:planted -->", screen);
    }

    [Fact]
    public async Task OpenCommand_RefusesAConsoleWithRedirectedInput()
    {
        string id = await Save("pr", "comment", "create", "42", "--body", "Q");
        var output = new StringWriter();

        int exitCode = await Composition(output).CreateUmbrella("ado-write", [ApprovalModule.Create(_pending, new ScriptedConsole { IsInteractive = false }, _factory)])
            .InvokeAsync(["approval", "open", id, "--compact"], CancellationToken.None);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("consoleRequired", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(_session.FakePullRequests.CreatedThreads);
        Assert.NotNull(_pending.Claim(id));
    }

    [Fact]
    public async Task Resolve_ShowsTheThreadItClosesAndWhoClosesIt()
    {
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = 87,
            Status = CommentThreadStatus.Active,
            ThreadContext = new CommentThreadContext
            {
                FilePath = "/src/Upload.cs",
                RightFileStart = new CommentPosition { Line = 40, Offset = 1 },
                RightFileEnd = new CommentPosition { Line = 44, Offset = 1 }
            },
            Comments =
            [
                Fabricated.CommentBy(1, "Why don't we retry on HTTP 429?", Fabricated.Reviewer),
                Fabricated.CommentBy(2, "Which status codes?", Fabricated.Author, parentId: 1),
                Fabricated.CommentBy(3, "Only 429 and 503.", Fabricated.Reviewer, parentId: 1),
                Fabricated.CommentBy(4, "Added a retry with backoff in 3f2a1c.\n\n<!-- ado-write:abc -->", Fabricated.Author, parentId: 1)
            ]
        });
        string id = await Save("pr", "thread", "resolve", "42", "--thread", "87");
        var console = new ScriptedConsole(Cancel);

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains($"Posted as: {Fabricated.Author.DisplayName}", read);
        Assert.Contains($"  Pull request: {Fabricated.PullRequestTitle}\n  Thread status: active → fixed\n  Thread on: /src/Upload.cs lines 40–44\n"
            + $"  {Fabricated.Reviewer.DisplayName}: Why don't we retry on HTTP 429?\n  … 2 more comments …\n  {Fabricated.Author.DisplayName}: Added a retry with backoff in 3f2a1c.", read);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
    }

    [Fact]
    public async Task Reply_ShowsTheThreadItAnswers()
    {
        AddThread(7, CommentThreadStatus.Active);
        string id = await Save("pr", "comment", "create", "42", "--thread", "7", "--body", "Renamed.");
        var console = new ScriptedConsole(Cancel);

        await Prompt(console, id);

        Assert.Contains($"  Pull request: {Fabricated.PullRequestTitle}\n  {Fabricated.Reviewer.DisplayName}: Please rename this.\n  \n  Renamed.", console.Screens[1]);
    }

    [Fact]
    public async Task CommentEdit_ShowsWhatChangesLineByLineAndPostsIt()
    {
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = 7,
            Status = CommentThreadStatus.Active,
            Comments = [Fabricated.CommentBy(1, "## How to test\n1. Deploy to dev.\n2. Stop the network for 10 seconds.\n3. Check the log.\n\n<!-- ado-write:abc -->")]
        });
        string id = await Save("pr", "comment", "update", "42", "--thread", "7", "--comment", "1", "--body", "## How to test\n1. Deploy to dev.\n2. Stop the network for 30 seconds.\n3. Check the log.");
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains("PR 42 · edit comment 1 in thread 7", read);
        Assert.Contains("  Comment: 4 lines before, 4 after · 1 change\n  \n    ## How to test\n    1. Deploy to dev.\n  - 2. Stop the network for 10 seconds.\n  + 2. Stop the network for 30 seconds.\n    3. Check the log.\n", read);
        Assert.Contains("· 1 change: 1 line removed, 1 added ·", read);
        Assert.Equal(
            [(7, 1, "## How to test\n1. Deploy to dev.\n2. Stop the network for 30 seconds.\n3. Check the log.\n\n<!-- ado-write:abc -->")],
            _session.FakePullRequests.CommentUpdates);
    }

    [Fact]
    public async Task Merge_ShowsTheStatusBranchesStrategyAndReviewsThenMerges()
    {
        _session.FakePullRequests.Reviewers.Add(new IdentityRefWithVote { Id = Fabricated.Reviewer.Id.ToString(), DisplayName = Fabricated.Reviewer.DisplayName, Vote = 10, IsRequired = true });
        string id = await Save("pr", "merge", "42", "--merge-strategy", "squash", "--delete-source-branch");
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains("PR 42 · merge", read);
        Assert.Contains($"  Pull request: {Fabricated.PullRequestTitle}\n  Status: active → completed\n  Branches: feature/retry → main\n", read);
        Assert.Contains("  Merge strategy: squash\n  Delete source branch: yes\n", read);
        Assert.Contains($"  Reviews: {Fabricated.Reviewer.DisplayName} approve (required)", read);
        Assert.Equal(PullRequestStatus.Completed, Assert.Single(_session.FakeUpdates.Updates).Status);
        Assert.Contains("Done: merged · ", console.LastScreen);
    }

    [Fact]
    public async Task StageApproval_ShowsTheRunStageApproversAndInstructionsThenApproves()
    {
        string id = await Save("pipeline", "stage", "approve", "9002", "--stage", "Deploy to test", "--body", "Dev is green.", "--project", Fabricated.Project);
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains("Run 9002 · approve stage Deploy to test", read);
        Assert.Contains($"  Pipeline: Deploy Web · project {Fabricated.Project} · run 9002\n  Branch: main\n  Stage: Deploy to test\n"
            + $"  Approvers: {Fabricated.Author.DisplayName}\n  Instructions: Check the dev smoke tests first.\n  Approval: pending → approved\n  Comment: Dev is green.", read);
        Assert.Single(_session.FakePipelines.Decisions);
        Assert.Contains("Done: approved · ", console.LastScreen);
    }

    [Fact]
    public async Task CommentResolved_IsPostedAndResolvedWithOneEnter()
    {
        _session.FakePullRequests.KeepsCreated = true;
        string id = await Save("pr", "comment", "create", "42", "--body", "How to test: run the uploader against a throttled endpoint.", "--resolved");
        var console = new ScriptedConsole(Post);

        await Prompt(console, id);

        string read = console.Screens[1];
        Assert.Contains("PR 42 · comment, resolved", read);
        Assert.Contains("  Thread status: fixed (posted already resolved)", read);
        Assert.Contains("  How to test: run the uploader against a throttled endpoint.", read);
        Assert.Single(_session.FakePullRequests.CreatedThreads);
        Assert.Equal([(900, CommentThreadStatus.Fixed)], _session.FakePullRequests.StatusUpdates);
        Assert.Contains("Done: created · ", console.LastScreen);
    }

    [Fact]
    public async Task CommentResolved_PostedEarlierWithItsThreadStillOpen_OnlyResolvesTheThread()
    {
        _session.FakePullRequests.KeepsCreated = true;
        _session.FakePullRequests.UpdateThreadFailure = new OperationCanceledException();
        string first = await Save("pr", "comment", "create", "42", "--body", "How to test.", "--resolved", "--key", "how-to-test");
        await Prompt(new ScriptedConsole(Post), first);
        _session.FakePullRequests.UpdateThreadFailure = null;
        string again = await Save("pr", "comment", "create", "42", "--body", "How to test.", "--resolved", "--key", "how-to-test");
        var console = new ScriptedConsole(Post);

        await Prompt(console, again);

        Assert.Contains("  Thread status: active → fixed", console.Screens[1]);
        Assert.DoesNotContain("Nothing would change", console.Screens[1]);
        Assert.Single(_session.FakePullRequests.CreatedThreads);
        Assert.Equal([(900, CommentThreadStatus.Fixed)], _session.FakePullRequests.StatusUpdates);
        Assert.Contains("Done: changed · ", console.LastScreen);
    }

    [Fact]
    public async Task CommentResolved_PostedEarlier_PostsNoTextWhenTheEarlierThreadIsGoneBeforeThePost()
    {
        _session.FakePullRequests.KeepsCreated = true;
        _session.FakePullRequests.UpdateThreadFailure = new OperationCanceledException();
        string first = await Save("pr", "comment", "create", "42", "--body", "How to test.", "--resolved", "--key", "note");
        await Prompt(new ScriptedConsole(Post), first);
        _session.FakePullRequests.UpdateThreadFailure = null;
        string again = await Save("pr", "comment", "create", "42", "--body", "Different wording nobody was shown.", "--resolved", "--key", "note");
        int sessions = 0;
        _factory.BeforeSession = _ =>
        {
            // The preview and the check before posting both find the earlier comment; then it is deleted.
            if (++sessions == 3)
            {
                _session.FakePullRequests.Threads.Clear();
            }
        };
        var console = new ScriptedConsole(Post);

        await Prompt(console, again);

        Assert.Single(_session.FakePullRequests.CreatedThreads);
        Assert.Empty(_session.FakePullRequests.StatusUpdates);
        Assert.Contains("threadNotFound", console.LastScreen);
    }

    [Fact]
    public async Task CommentResolved_WithAnAttachmentPostedEarlier_OnlyResolvesTheThread()
    {
        _session.FakePullRequests.KeepsCreated = true;
        _session.FakePullRequests.UpdateThreadFailure = new OperationCanceledException();
        Directory.CreateDirectory(_root);
        string file = Path.Combine(_root, "steps.txt");
        File.WriteAllText(file, "1. Run it.");
        string first = await Save("pr", "comment", "create", "42", "--body", "How to test.", "--attach", file, "--resolved");
        await Prompt(new ScriptedConsole(Post), first);
        _session.FakePullRequests.UpdateThreadFailure = null;
        string again = await Save("pr", "comment", "create", "42", "--body", "How to test.", "--attach", file, "--resolved");
        var console = new ScriptedConsole(Post);

        await Prompt(console, again);

        Assert.Single(_session.FakePullRequests.CreatedThreads);
        Assert.Equal([(900, CommentThreadStatus.Fixed)], _session.FakePullRequests.StatusUpdates);
        Assert.Contains("Done: changed · ", console.LastScreen);
    }

    [Fact]
    public async Task VoteAndRequeue_NameThePullRequestByTitle()
    {
        string vote = await Save("pr", "vote", "42", "--vote", "approve");
        var voting = new ScriptedConsole(Cancel);
        await Prompt(voting, vote);
        _session.FakeReviews.Evaluations.AddRange(
        [
            FakePullRequestReviewClient.Build(Guid.Parse("00000000-0000-0000-0000-00000000e001"), PolicyEvaluationStatus.Approved, """{"isExpired":true,"buildId":501}""", "CI"),
            FakePullRequestReviewClient.Build(Guid.Parse("00000000-0000-0000-0000-00000000e002"), PolicyEvaluationStatus.Approved, """{"isExpired":true,"buildId":502}""", "Lint")
        ]);
        string requeue = await Save("pr", "requeue", "42");
        var requeueing = new ScriptedConsole(Cancel);
        await Prompt(requeueing, requeue);

        Assert.Contains($"  Pull request: {Fabricated.PullRequestTitle}\n  Vote: ", voting.Screens[1]);
        Assert.Single(requeueing.Screens[1].Split('\n'), line => line == $"  Pull request: {Fabricated.PullRequestTitle}");
        Assert.Contains($"Posted as: {Fabricated.Author.DisplayName}", requeueing.Screens[1]);
    }

    [Fact]
    public async Task WorkItemComment_NamesTheWorkItemByTitle()
    {
        string id = await Save("work-item", "comment", "create", "7", "--body", "Seen it.");
        var console = new ScriptedConsole(Cancel);

        await Prompt(console, id);

        Assert.Contains($"  Work item: {Fabricated.WorkItemTitle}\n  \n  Seen it.", console.Screens[1]);
    }

    private static ConsoleKey[] Post => ApprovalKeys.Post;

    private static ConsoleKey[] Cancel => ApprovalKeys.Cancel;

    private static ApprovalRequest Request(string kind, params string[] arguments) =>
        new("20260101-000000-0123abcd", kind, arguments, Fabricated.Organization, DateTimeOffset.UnixEpoch);

    private static JsonElement Envelope(object result) =>
        JsonSerializer.SerializeToElement(new { status = "success", results = new[] { result } });

    private void AddThread(int id, CommentThreadStatus status) =>
        _session.FakePullRequests.Threads.Add(new GitPullRequestCommentThread
        {
            Id = id,
            Status = status,
            Comments = [Fabricated.CommentBy(1, "Please rename this.", Fabricated.Reviewer)]
        });

    /// <summary>The window without its pause before Enter counts, which <see cref="Enter_CountsOnlyAfterTheWriteWasShownForTwoSeconds"/> covers.</summary>
    private Task Prompt(ScriptedConsole console, string id) =>
        new ApprovalPrompt(_pending, Runner(), console, enterDelaySeconds: 0, codes: () => 47).RunAsync(id, CancellationToken.None);

    private ApprovalRunner Runner() => new(new FixedConfigurationStore(), _factory, _vault, new FakeTokenOwners(), TimeProvider.System);

    /// <summary>Saves a write as an agent's command would, and returns its ID.</summary>
    private async Task<string> Save(params string[] args)
    {
        var window = new RecordingWindow();
        int exitCode = await Composition(new StringWriter())
            .CreateUmbrella("ado-write", [PullRequestWriteModule.Create(_factory, WriteApproval.Required(_pending, window)), WorkItemWriteModule.Create(_factory, WriteApproval.Required(_pending, window)), PipelineWriteModule.Create(_factory, WriteApproval.Required(_pending, window))])
            .InvokeAsync([.. args, "--compact"], CancellationToken.None);
        Assert.Equal(ExitCodes.Success, exitCode);
        return window.Id!;
    }

    private ToolComposition Composition(StringWriter output) => new(
        new FixedConfigurationStore(),
        new JsonOutput(output),
        TimeProvider.System,
        credentialVault: _vault,
        toolKind: ToolKind.Write,
        tokenOwners: new FakeTokenOwners());
}
