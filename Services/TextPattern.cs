namespace VpnCampusGuard.Services;

internal static class TextPattern
{
    public static bool IsMatch(string? value, string? pattern)
    {
        if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(pattern))
            return false;

        var i = 0;
        var j = 0;
        var star = -1;
        var consumed = 0;
        while (i < value.Length)
        {
            if (j < pattern.Length && pattern[j] == '*')
            {
                star = j++;
                consumed = i;
            }
            else if (j < pattern.Length && (pattern[j] == '?'
                || value.AsSpan(i, 1).Equals(pattern.AsSpan(j, 1), StringComparison.OrdinalIgnoreCase)))
            {
                i++;
                j++;
            }
            else if (star >= 0)
            {
                j = star + 1;
                i = ++consumed;
            }
            else return false;
        }

        while (j < pattern.Length && pattern[j] == '*')
            j++;
        return j == pattern.Length;
    }
}
