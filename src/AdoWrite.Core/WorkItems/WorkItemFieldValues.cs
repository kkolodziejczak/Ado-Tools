using System.Globalization;
using AdoWrite.Comments;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;

namespace AdoWrite.WorkItems;

/// <summary>A <c>--field</c> value as Azure DevOps stores it, how the result shows it, and whether it is saved as Markdown.</summary>
internal sealed record FieldValue(string ReferenceName, object Value, string Shown, bool IsMarkdown);

/// <summary>Reads <c>--field &lt;reference-name&gt;=&lt;value&gt;</c> options and turns each value into its field's type.</summary>
internal static class WorkItemFieldValues
{
    /// <summary>Fields a dedicated option sets, with that option: a <c>--field</c> for them is refused.</summary>
    private static readonly Dictionary<string, string> Dedicated = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System.Title"] = "--title",
        [WorkItemCreator.Description] = "--body",
        [WorkItemCreator.ReproSteps] = "--body",
        ["System.AssignedTo"] = "--assignee",
        ["System.AreaPath"] = "--area",
        ["System.IterationPath"] = "--sprint",
        ["System.Tags"] = "--tag",
        ["System.State"] = "--state",
        ["System.WorkItemType"] = "--type",
        ["System.TeamProject"] = "--project"
    };

    /// <summary>Each option split at its first <c>=</c>. A field named twice, or one a dedicated option sets, is refused.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Parse(IEnumerable<string> options)
    {
        var fields = new List<KeyValuePair<string, string>>();
        foreach (string option in options)
        {
            int separator = option.IndexOf('=', StringComparison.Ordinal);
            string name = separator < 0 ? string.Empty : option[..separator].Trim();
            if (name.Length == 0 || name.Any(char.IsWhiteSpace))
            {
                throw WriteException.Rejected("invalidField", "--field must be <reference-name>=<value>, for example --field Microsoft.VSTS.Common.Priority=2.");
            }

            if (Dedicated.TryGetValue(name, out string? dedicated))
            {
                throw WriteException.Rejected("useDedicatedOption", $"Set {name} with {dedicated}, not --field.");
            }

            if (fields.Any(field => string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw WriteException.Rejected("duplicateField", $"--field names {name} twice.");
            }

            fields.Add(new(name, option[(separator + 1)..]));
        }

        return fields;
    }

    /// <summary>
    /// The value in the field's type: numbers in invariant culture, dates as ISO 8601 (UTC unless an offset
    /// is given), booleans as true or false, rich text as Markdown. A history field takes no value here.
    /// </summary>
    public static FieldValue Convert(string field, FieldType? type, string value)
    {
        object converted = type switch
        {
            FieldType.Integer or FieldType.PicklistInteger => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)
                ? number
                : throw Invalid(field, "a whole number"),
            FieldType.Double or FieldType.PicklistDouble => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
                ? number
                : throw Invalid(field, "a number such as 2.5"),
            FieldType.Boolean => bool.TryParse(value, out bool flag) ? flag : throw Invalid(field, "true or false"),
            FieldType.DateTime => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset date)
                ? date.UtcDateTime.ToString("o", CultureInfo.InvariantCulture)
                : throw Invalid(field, "a date such as 2026-12-31 or 2026-12-31T17:00:00+01:00"),
            FieldType.Guid => Guid.TryParse(value, out Guid id) ? id.ToString() : throw Invalid(field, "a GUID"),
            FieldType.History => throw WriteException.Rejected("fieldNotSettable", $"{field} is the discussion; add to it with 'work-item comment create'."),
            _ => value
        };
        string shown = System.Convert.ToString(converted, CultureInfo.InvariantCulture) ?? value;
        return new FieldValue(field, converted, shown, IsMarkdown: type == FieldType.Html);
    }

    private static WriteException Invalid(string field, string expected) =>
        WriteException.Rejected("invalidFieldValue", $"{field} takes {expected}.");
}
