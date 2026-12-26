using System.Text.Json;
using System.Text.RegularExpressions;

namespace Chummer.Run.AI.Services.Assets;

/// <summary>
/// A scope has one binding, including all of its aliases. Only unkeyed
/// legacy text may use whole-identifier matching.
/// </summary>
internal static class LegacyMediaScope
{
    internal static bool Matches(string payload, string expected, params string[] names)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(expected);
        var text = payload.AsSpan().TrimStart();
        if (expected.Length == 0 || text.IsEmpty || names.Length == 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return MatchesJson(document.RootElement, names, expected);
        }
        catch (JsonException)
        {
            // A broken structured payload must not be interpreted as free text.
            return text[0] is not ('{' or '[' or '"' or '\uFEFF')
                && MatchesTextScope(payload, expected, names);
        }
    }

    private static bool MatchesJson(JsonElement element, IReadOnlyList<string> names, string expected)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (found || property.Value.ValueKind != JsonValueKind.String ||
                !string.Equals(property.Value.GetString()?.Trim(), expected, StringComparison.Ordinal))
            {
                return false;
            }

            found = true;
        }

        return found;
    }

    private static bool MatchesTextScope(string payload, string expected, string[] names)
    {
        // Recognize the key independently of its value. A second key or a
        // malformed value must never fall back to a match elsewhere in the text.
        var keys = string.Join("|", names.Select(Regex.Escape));
        var key = Regex.Match(payload, $@"(?<![A-Za-z0-9_\-])(?<left>[""']?)(?:{keys})(?<right>[""']?)\s*[:=]\s*",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        if (!key.Success)
        {
            return ContainsDelimitedValue(payload, expected);
        }

        var tail = payload.AsSpan(key.Index + key.Length);
        if (tail.IsEmpty || key.Groups["left"].Value != key.Groups["right"].Value || key.NextMatch().Success)
        {
            return false;
        }

        if (tail[0] is '"' or '\'')
        {
            var quote = tail[0];
            tail = tail[1..];
            var close = tail.IndexOf(quote);
            return close > 0 && (close + 1 == tail.Length || IsSeparator(tail[close + 1]))
                && tail[..close].Trim().Equals(expected, StringComparison.Ordinal);
        }

        var length = 0;
        while (length < tail.Length && !IsSeparator(tail[length]))
        {
            length++;
        }

        return tail[..length].Equals(expected, StringComparison.Ordinal);
    }

    private static bool IsSeparator(char value) =>
        char.IsWhiteSpace(value) || value is ',' or ';' or '|' or '&';

    private static bool ContainsDelimitedValue(string payload, string expected)
    {
        for (var index = payload.IndexOf(expected, StringComparison.Ordinal);
             index >= 0;
             index = payload.IndexOf(expected, index + expected.Length, StringComparison.Ordinal))
        {
            var end = index + expected.Length;
            if ((index == 0 || !IsTokenCharacter(payload[index - 1]))
                && (end == payload.Length || !IsTokenCharacter(payload[end])))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTokenCharacter(char value) =>
        char.IsLetterOrDigit(value) || value is '-' or '_' or '/' or '.' or ':';
}
