using System.CommandLine;
using AdoRead.Commands;
using AdoRead.Output;
using AdoWrite.Approval;
using AdoWrite.Comments;

namespace AdoWrite.Commands;

/// <summary>
/// Batches of writes approved in one window. <c>batch create</c> returns a new batch's ID; each write
/// command with <c>--batch &lt;id&gt;</c> adds itself and runs its dry run; <c>batch show</c> lists the
/// writes and, once the window closed, what happened to each; <c>batch submit</c> opens one window
/// where the person posts or skips each write. A batch is submitted once and never reused.
/// </summary>
public static class BatchModule
{
    public const string CreateKind = "batchCreate";
    public const string ShowKind = "batchShow";
    public const string SubmitKind = "batchSubmit";

    public static CommandModule Definition { get; } = Create(BatchStore.ForCurrentUser(), new ConsoleApprovalWindow(BatchStore.ForCurrentUser()));

    public static CommandModule Create(BatchStore batches, IApprovalWindow window) => new(
        "batch",
        "Collect writes into one batch, then approve them in one window.",
        (target, _, services) =>
        {
            Command create = CreateCreateCommand(batches, services);
            Command show = CreateShowCommand(batches, services);
            Command submit = CreateSubmitCommand(batches, window, services);
            target.Subcommands.Add(create);
            target.Subcommands.Add(show);
            target.Subcommands.Add(submit);
            return new Dictionary<Command, string> { [create] = CreateKind, [show] = ShowKind, [submit] = SubmitKind };
        });

    private static Command CreateCreateCommand(BatchStore batches, CommandServices services)
    {
        var command = new Command(
            "create",
            "Start a batch and return its ID. Add writes to it with --batch <id> on each write command, then run 'batch submit <id>'. It expires after a day.");
        command.SetAction((parseResult, cancellationToken) =>
            RunAsync(services, parseResult, CreateKind, new { }, () => Task.FromResult<object>(batches.Create()), cancellationToken));
        return command;
    }

    private static Command CreateShowCommand(BatchStore batches, CommandServices services)
    {
        Argument<string> id = CreateIdArgument();
        var command = new Command("show", "Show a batch: its writes in order and, once its window closed, what happened to each.") { id };
        command.SetAction((parseResult, cancellationToken) =>
        {
            string batchId = parseResult.GetRequiredValue(id);
            return RunAsync(services, parseResult, ShowKind, new { id = batchId }, () => Task.FromResult<object>(batches.Show(batchId)), cancellationToken);
        });
        return command;
    }

    private static Command CreateSubmitCommand(BatchStore batches, IApprovalWindow window, CommandServices services)
    {
        Argument<string> id = CreateIdArgument();
        var command = new Command(
            "submit",
            "Open one approval window for every write in the batch, where the person posts or skips each one. A batch is submitted once; it takes no writes afterwards.") { id };
        command.SetAction((parseResult, cancellationToken) =>
        {
            string batchId = parseResult.GetRequiredValue(id);
            return RunAsync(services, parseResult, SubmitKind, new { id = batchId }, async () =>
            {
                int count = await batches.SubmitAsync(batchId, cancellationToken);
                if (!window.Open(batchId, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new WriteException(
                        "approval",
                        "approvalWindowUnavailable",
                        $"Not posted. No approval window could open here, for example over SSH or without a desktop, so batch {batchId} was withdrawn and can't be used again. Create a new batch on the person's desktop.",
                        ExitCodes.Error);
                }

                return new SubmittedBatchDocument(
                    PendingWriteDocument.PendingApproval,
                    batchId,
                    count,
                    $"Not posted yet. A window is open where the person the token belongs to posts or skips each of the {count} writes. Don't assume any was posted: run 'batch show {batchId}' after the window closed, or check with ado-read.");
            }, cancellationToken, PendingWriteDocument.PendingApproval);
        });
        return command;
    }

    private static Argument<string> CreateIdArgument() => new("id") { Description = "The batchId 'batch create' returned." };

    /// <summary>
    /// Writes the one result, or the error, as the JSON envelope every command returns. A batch file that
    /// can't be read or written, such as one another process holds open, is an error like any other.
    /// </summary>
    private static async Task<int> RunAsync(
        CommandServices services,
        ParseResult parseResult,
        string kind,
        object query,
        Func<Task<object>> run,
        CancellationToken cancellationToken,
        string status = "success")
    {
        bool compact = parseResult.GetValue(services.CompactOption);
        try
        {
            object result;
            try
            {
                result = await run();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new WriteException("approval", "batchSaveFailed", $"The batch's files could not be read or written: {exception.Message}", ExitCodes.Error);
            }

            // Once a window holds the batch the agent must be told, even when it stopped the command meanwhile.
            await services.JsonOutput.WriteAsync(new SearchEnvelope<object>("1.0", kind, status, query, services.TimeProvider.GetUtcNow(), [result], []), compact, CancellationToken.None);
            return ExitCodes.Success;
        }
        catch (WriteException exception)
        {
            SearchEnvelope<object> envelope = SearchEnvelopeFactory.Error(kind, [exception.ToError()], services.TimeProvider.GetUtcNow());
            await services.JsonOutput.WriteAsync(exception.ExitCode == ExitCodes.NotFound ? envelope with { Status = "notFound" } : envelope, compact, CancellationToken.None);
            return exception.ExitCode;
        }
    }
}

/// <summary>A submitted batch waiting in its window: nothing was posted yet.</summary>
public sealed record SubmittedBatchDocument(string Outcome, string BatchId, int Writes, string Message);
