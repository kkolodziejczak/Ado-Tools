using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AdoWrite.WorkItems;

/// <summary>
/// Remembers on this machine that a create with a given key was sent and got no answer, such as after a
/// timeout. Azure DevOps may still be saving that item, and the duplicate search would not find it yet,
/// so a run with the same key waits <see cref="SettleTime"/> after it before creating again. The record
/// is a file in the temp directory holding when the create was sent; an answer, either way, removes it.
/// </summary>
internal static class UnansweredCreate
{
    public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(2);

    /// <summary>When a create with <paramref name="key"/> was sent without an answer, or null when none was.</summary>
    public static DateTimeOffset? SentAt(Uri organizationUrl, string key)
    {
        try
        {
            string path = PathOf(organizationUrl, key);
            return File.Exists(path) && DateTimeOffset.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at)
                ? at
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Best effort: without the record, a retry relies on the duplicate search alone, as before it existed.</summary>
    public static void Mark(Uri organizationUrl, string key, DateTimeOffset sentAt)
    {
        try
        {
            string path = PathOf(organizationUrl, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, sentAt.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nothing to do: see the summary.
        }
    }

    public static void Clear(Uri organizationUrl, string key)
    {
        try
        {
            File.Delete(PathOf(organizationUrl, key));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A record left behind only delays a retry until it is older than the settle time.
        }
    }

    private static string PathOf(Uri organizationUrl, string key)
    {
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{organizationUrl.AbsoluteUri.ToLowerInvariant()}\n{key}")));
        return Path.Combine(Path.GetTempPath(), "ado-write-unanswered", $"{name}.txt");
    }
}
