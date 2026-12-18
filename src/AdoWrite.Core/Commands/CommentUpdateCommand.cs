using System.CommandLine;
using AdoRead.Commands;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;

namespace AdoWrite.Commands;

/// <summary>
/// <c>comment update</c> of a pull request or work item: the new text of a comment the token owner
/// wrote, with <c>--body</c> or <c>--body-file</c> and an optional <c>--agent</c> footer.
/// </summary>
internal static class CommentUpdateCommand
{
    /// <param name="targetOptions">Options that name where the comment is besides the target, such as <c>--thread</c>.</param>
    /// <param name="resolve">Reads the target from the parsed command, before any Azure DevOps call.</param>
    public static Command Create(
        WriteCommandContext context,
        string kind,
        string description,
        Argument<string> reference,
        IReadOnlyList<Option> targetOptions,
        Func<ParseResult, CommentEditTarget> resolve)
    {
        var comment = new Option<int?>("--comment") { Description = "ID of the comment to edit, as the read shows it. Only comments you wrote can be edited." };
        var options = new CommentOptions();
        var command = new Command("update", description);
        command.Arguments.Add(reference);
        foreach (Option option in targetOptions)
        {
            command.Options.Add(option);
        }

        command.Options.Add(comment);
        command.Options.Add(options.Body);
        command.Options.Add(options.BodyFile);
        command.Options.Add(options.Agent);
        command.Options.Add(options.DryRun);
        command.Options.Add(options.Config);
        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            kind,
            parseResult,
            options.Config,
            async token =>
            {
                CommentEditTarget target = resolve(parseResult);
                int commentId = parseResult.GetValue(comment) is > 0 and int id
                    ? id
                    : throw WriteException.Rejected("commentRequired", "--comment must name a positive comment ID.");
                CommentDraft draft = await options.ReadDraftAsync(parseResult, token);
                return new WriteTarget<EditedCommentDocument>(
                    target.Reference,
                    new CommentEditQuery(target.Reference.Id, target.ThreadId, commentId),
                    async (session, configuration, requestToken) => new WriteOutcome<EditedCommentDocument>(
                    [
                        await target.EditAsync(session, new CommentEditor(session.People, configuration.OrganizationUrl, draft.DryRun ? null : context.Plan?.PreviousText), commentId, draft, requestToken)
                    ]),
                    draft.DryRun,
                    draft.Body);
            },
            cancellationToken));
        return command;
    }
}

/// <summary>Where a comment edit goes: the parsed target, the thread a pull-request comment is in, and the edit itself.</summary>
internal sealed record CommentEditTarget(
    AdoReference Reference,
    int? ThreadId,
    Func<IAdoWriteSession, CommentEditor, int, CommentDraft, CancellationToken, Task<EditedCommentDocument>> EditAsync);

internal sealed record CommentEditQuery(int Id, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? ThreadId, int CommentId);
