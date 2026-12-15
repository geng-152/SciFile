using System.Globalization;

namespace SciFile.App.Presentation;

// SciFile publishes three-part releases and numbered betas. A tag may have a leading v.
internal sealed record ReleaseVersion(Version Number, int? Beta) : IComparable<ReleaseVersion>
{
    public static ReleaseVersion? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 64) return null;
        var parts = text.Split("-beta.", StringSplitOptions.None);
        if (parts.Length > 2 || !Version.TryParse(parts[0], out var number) ||
            number.Build < 0 || number.Revision >= 0 || number.ToString() != parts[0])
            return null;

        if (parts.Length == 1) return new(number, null);
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int beta) ||
            beta.ToString(CultureInfo.InvariantCulture) != parts[1])
            return null;
        return new(number, beta);
    }

    public static ReleaseVersion? ParseTag(string? tag) => Parse(tag is ['v', ..] ? tag[1..] : tag);

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        int result = Number.CompareTo(other.Number);
        if (result != 0) return result;
        if (Beta is null) return other.Beta is null ? 0 : 1;
        return other.Beta is null ? -1 : Beta.Value.CompareTo(other.Beta.Value);
    }
}
