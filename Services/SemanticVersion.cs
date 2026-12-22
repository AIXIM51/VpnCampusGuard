namespace VpnCampusGuard.Services;

internal sealed class SemanticVersion : IComparable<SemanticVersion>
{
    private readonly string[] _core;
    private readonly string[] _prerelease;

    private SemanticVersion(string[] core, string[] prerelease)
    {
        _core = core;
        _prerelease = prerelease;
    }

    public bool IsPrerelease => _prerelease.Length != 0;

    public static bool TryParse(string? raw, out SemanticVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var tag = raw.Trim();
        if (tag[0] is 'v' or 'V')
            tag = tag[1..];

        var plus = tag.IndexOf('+');
        if (plus >= 0)
        {
            if (!tag[(plus + 1)..].Split('.').All(IsIdentifier))
                return false;
            tag = tag[..plus];
        }

        var dash = tag.IndexOf('-');
        var core = (dash < 0 ? tag : tag[..dash]).Split('.');
        if (core.Length != 3 || !core.All(s => IsNumeric(s) && HasNoLeadingZero(s)))
            return false;
        var prerelease = dash < 0 ? [] : tag[(dash + 1)..].Split('.');
        if (!prerelease.All(s => IsIdentifier(s) && (!IsNumeric(s) || HasNoLeadingZero(s))))
            return false;
        version = new SemanticVersion(core, prerelease);
        return true;
    }

    public static bool IsNewer(string? candidateTag, string? currentVersion) =>
        TryParse(candidateTag, out var candidate) && TryParse(currentVersion, out var current)
        && candidate.CompareTo(current) > 0;

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
            return 1;
        for (var i = 0; i < _core.Length; i++)
        {
            var order = CompareNumbers(_core[i], other._core[i]);
            if (order != 0)
                return order;
        }
        if (!IsPrerelease || !other.IsPrerelease)
            return other.IsPrerelease.CompareTo(IsPrerelease);
        for (var i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            var a = _prerelease[i];
            var b = other._prerelease[i];
            var numericA = IsNumeric(a);
            var numericB = IsNumeric(b);
            var order = numericA != numericB ? numericB.CompareTo(numericA)
                : numericA ? CompareNumbers(a, b) : string.CompareOrdinal(a, b);
            if (order != 0)
                return order;
        }
        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    private static bool IsIdentifier(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static bool IsNumeric(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);
    private static bool HasNoLeadingZero(string text) => text.Length == 1 || text[0] != '0';
    private static int CompareNumbers(string a, string b) =>
        a.Length == b.Length ? string.CompareOrdinal(a, b) : a.Length.CompareTo(b.Length);
}
