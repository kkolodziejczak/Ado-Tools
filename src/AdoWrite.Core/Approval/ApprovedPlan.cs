using System.Text.Json;
using AdoWrite.Comments;

namespace AdoWrite.Approval;

/// <summary>
/// What the person approved that the post reads again from outside the request: the attached files'
/// bytes, by their sha256 in order, the pull-request iteration a line comment was shown on, the
/// revision of a work item whose state changes, and the commit a merge completes. The post checks each and sends nothing when one differs.
/// </summary>
public sealed record ApprovedPlan(IReadOnlyList<string> AttachmentSha256, int? IterationId, int? Revision = null, string? SourceCommitId = null)
{
    /// <summary>The plan the approved dry run shows.</summary>
    public static ApprovedPlan From(JsonElement preview)
    {
        JsonElement[] comments =
        [
            .. (preview.TryGetProperty("results", out JsonElement results) && results.ValueKind == JsonValueKind.Array ? results.EnumerateArray() : [])
                .Select(result => result.TryGetProperty("comment", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object ? nested : result)
        ];
        string[] attachments =
        [
            .. comments
                .SelectMany(comment => comment.TryGetProperty("attachments", out JsonElement files) && files.ValueKind == JsonValueKind.Array ? files.EnumerateArray() : [])
                .Select(file => file.TryGetProperty("sha256", out JsonElement sha) && sha.ValueKind == JsonValueKind.String ? sha.GetString()! : string.Empty)
        ];
        int? iteration = comments
            .Select(comment => comment.TryGetProperty("anchor", out JsonElement anchor) && anchor.ValueKind == JsonValueKind.Object
                && anchor.TryGetProperty("iterationId", out JsonElement id) && id.ValueKind == JsonValueKind.Number
                    ? id.GetInt32()
                    : (int?)null)
            .FirstOrDefault(id => id is not null);
        int? revision = comments
            .Select(result => result.TryGetProperty("revision", out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : (int?)null)
            .FirstOrDefault(value => value is not null);
        string? sourceCommit = comments
            .Select(result => result.TryGetProperty("sourceCommitId", out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
            .FirstOrDefault(value => value is not null);
        return new ApprovedPlan(attachments, iteration, revision, sourceCommit);
    }

    /// <summary>Refuses files whose bytes are not the ones approved, before anything is sent.</summary>
    internal void CheckAttachments(IReadOnlyList<CommentAttachment> attachments)
    {
        if (!attachments.Select(file => file.Sha256).SequenceEqual(AttachmentSha256, StringComparer.Ordinal))
        {
            throw WriteException.Rejected(
                "attachmentChanged",
                "An attached file changed after you approved it, so nothing was posted. Ask for the write again.");
        }
    }
}
