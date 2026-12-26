namespace Chummer.Run.AI.Services.Assets;

/// <summary>
/// Whole identifiers in unstructured legacy payloads. A renderer must resolve
/// JSON and keyed text first. An explicit scope mismatch is final.
/// </summary>
internal static class LegacyMediaScope
{
    internal static bool ContainsDelimitedValue(string payload, string expected)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Length == 0)
        {
            return false;
        }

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
