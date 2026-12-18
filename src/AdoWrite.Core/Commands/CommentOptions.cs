using System.CommandLine;
using System.Globalization;
using System.Text;
using AdoRead.Commands.Shared;
using AdoWrite.Comments;

namespace AdoWrite.Commands;

/// <summary>The options every comment command shares: the content, who wrote it, mentions, the duplicate key and a dry run.</summary>
internal sealed class CommentOptions
{
    public Option<string?> Body { get; } = new("--body")
    {
        Description = "Comment text in Markdown. Use --body-file for longer text."
    };

    public Option<string?> BodyFile { get; } = new("--body-file")
    {
        Description = "Read the Markdown comment text from this UTF-8 file, or from standard input when the path is '-'."
    };

    public Option<string?> Agent { get; } = new("--agent")
    {
        Description = "The AI agent and model that wrote the comment, for example \"Claude Opus 5.5\". Adds a footer naming it and you. Without it, no footer is added."
    };

    public Option<string[]> Mention { get; } = new("--mention")
    {
        Description = "Mention and notify a person by mail address or identity ID. Repeat for several people."
    };

    public Option<string[]> Attach { get; } = new("--attach")
    {
        Description = "Upload this file and link it in the comment; images are shown inline. On a work item it is also added to its Attachments. Repeat for up to 10 files of up to 25 MB."
    };

    public Option<string?> Key { get; } = new("--key")
    {
        Description = "Duplicate key of letters, digits and . : - _, for example refine-it:123:r2. A comment of yours already carrying it is returned instead of posting again. Defaults to a hash of the target and content."
    };

    public Option<bool> DryRun { get; } = new("--dry-run")
    {
        Description = "Resolve the target, lines and mentions and show the comment text without posting it."
    };

    public Option<string?> Config { get; } = ReadCommandContext.CreateConfigOption();

    public void AddTo(Command command)
    {
        command.Options.Add(Body);
        command.Options.Add(BodyFile);
        command.Options.Add(Agent);
        command.Options.Add(Mention);
        command.Options.Add(Attach);
        command.Options.Add(Key);
        command.Options.Add(DryRun);
        command.Options.Add(Config);
    }

    /// <summary>
    /// For a command whose comment is optional: null without <c>--body</c> or <c>--body-file</c>, and
    /// refused when another comment option is given without the text it would apply to.
    /// </summary>
    public async Task<CommentDraft?> ReadOptionalDraftAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        if (parseResult.GetResult(Body) is not null || parseResult.GetResult(BodyFile) is not null)
        {
            return await ReadDraftAsync(parseResult, cancellationToken);
        }

        Option[] commentOnly = [Agent, Mention, Attach, Key];
        return commentOnly.Any(option => parseResult.GetResult(option) is not null)
            ? throw WriteException.Rejected("bodyRequired", "--agent, --mention, --attach and --key apply to a comment: add --body or --body-file.")
            : null;
    }

    /// <summary>Exactly one of <c>--body</c> and <c>--body-file</c> gives the text; the draft validates the rest.</summary>
    public async Task<CommentDraft> ReadDraftAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        string? body = parseResult.GetValue(Body);
        string? bodyFile = parseResult.GetValue(BodyFile);
        if ((body is null) == (bodyFile is null))
        {
            throw WriteException.Rejected("bodyRequired", "Give the comment text with exactly one of --body and --body-file.");
        }

        string[] paths = parseResult.GetValue(Attach) ?? [];
        if (paths.Length > CommentAttachment.MaxFiles)
        {
            throw WriteException.Rejected("invalidAttachments", $"Attach up to {CommentAttachment.MaxFiles} files.");
        }

        var attachments = new List<CommentAttachment>(paths.Length);
        foreach (string path in paths)
        {
            attachments.Add(await CommentAttachment.ReadAsync(path, cancellationToken));
        }

        return CommentDraft.Create(
            body ?? await ReadBodyFileAsync(bodyFile!, cancellationToken),
            parseResult.GetValue(Agent),
            parseResult.GetValue(Mention) ?? [],
            parseResult.GetValue(Key),
            parseResult.GetValue(DryRun),
            attachments);
    }

    /// <summary>The most characters <c>--body-file</c> reads; a longer file is refused before it fills memory.</summary>
    internal const int MaxBodyFileLength = 1 << 20;

    internal static async Task<string> ReadBodyFileAsync(string path, CancellationToken cancellationToken)
    {
        if (path == "-")
        {
            // Console.In decodes with the console's code page; text piped in is read as UTF-8, as a file is.
            if (!Console.IsInputRedirected)
            {
                return await ReadBoundedAsync(Console.In, cancellationToken);
            }

            using TextReader piped = PipedInput(Console.OpenStandardInput());
            return await ReadBoundedAsync(piped, cancellationToken);
        }

        try
        {
            using var reader = new StreamReader(path);
            return await ReadBoundedAsync(reader, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw WriteException.Rejected("bodyFileUnreadable", "The --body-file could not be read.");
        }
    }

    internal static TextReader PipedInput(Stream input) => new StreamReader(input, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    internal static async Task<string> ReadBoundedAsync(TextReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[MaxBodyFileLength + 1];
        int length = 0;
        int read;
        while (length < buffer.Length && (read = await reader.ReadAsync(buffer.AsMemory(length), cancellationToken)) > 0)
        {
            length += read;
        }

        return length > MaxBodyFileLength
            ? throw WriteException.Rejected("bodyFileTooLarge", $"The --body-file has more than {MaxBodyFileLength.ToString("N0", CultureInfo.InvariantCulture)} characters, more than this command takes.")
            : new string(buffer, 0, length);
    }
}
