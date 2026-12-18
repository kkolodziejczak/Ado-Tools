using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AdoWrite.WorkItems;

/// <summary>
/// Remembers on this machine that a create of one item (its type, title and key, the identity the
/// duplicate search matches) was sent and got no answer, such as after a timeout. Azure DevOps may still
/// be saving that item, and the duplicate search would not find it yet, so a run creating the same item
/// waits <see cref="SettleTime"/> after it before creating again. The record is a file in the temp
/// directory holding when the create was sent; an answer, either way, removes it.
/// </summary>
internal static class UnansweredCreate
{
    public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(2);

    /// <summary>
    /// When the create of <paramref name="identity"/> was sent without an answer, or null when none was.
    /// A record that can't be read, such as one cut short by a crash, counts as written when its file was.
    /// </summary>
    public static DateTimeOffset? SentAt(Uri organizationUrl, string identity)
    {
        try
        {
            string path = PathOf(organizationUrl, identity);
            if (!File.Exists(path))
            {
                return null;
            }

            return DateTimeOffset.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at)
                ? at
                : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a create sent at <paramref name="sentAt"/> may still be saving at <paramref name="now"/>.
    /// A record more than the settle time in the future means the clock was set back since: waiting for
    /// it could take hours, so it no longer counts.
    /// </summary>
    public static bool MayStillBeSaving(DateTimeOffset sentAt, DateTimeOffset now) =>
        now < sentAt + SettleTime && sentAt < now + SettleTime;

    /// <summary>Best effort: without the record, a retry relies on the duplicate search alone, as before it existed.</summary>
    public static void Mark(Uri organizationUrl, string identity, DateTimeOffset sentAt)
    {
        try
        {
            string path = PathOf(organizationUrl, identity);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string written = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(written, sentAt.ToString("O", CultureInfo.InvariantCulture));
            File.Move(written, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nothing to do: see the summary.
        }
    }

    public static void Clear(Uri organizationUrl, string identity)
    {
        try
        {
            File.Delete(PathOf(organizationUrl, identity));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A record left behind only delays a retry until it is older than the settle time.
        }
    }

    private static string PathOf(Uri organizationUrl, string identity)
    {
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{organizationUrl.AbsoluteUri.ToLowerInvariant()}\n{identity}")));
        return Path.Combine(Path.GetTempPath(), "ado-write-unanswered", $"{name}.txt");
    }
}
