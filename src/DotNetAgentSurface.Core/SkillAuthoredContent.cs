using System.Text.RegularExpressions;

namespace DotNetAgentSurface.Core;

/// <summary>
/// Hand-written parts of a generated <c>SKILL.md</c> that <c>generate</c> keeps and <c>check</c> ignores: the text between
/// <see cref="RegionStart"/> and <see cref="RegionEnd"/>, and a frontmatter <c>description:</c> line that ends with
/// <see cref="DescriptionMarker"/>.
/// </summary>
internal static class SkillAuthoredContent
{
    public const string RegionStart = "<!-- agent-surface:authored -->";
    public const string RegionEnd = "<!-- /agent-surface:authored -->";
    public const string DescriptionMarker = "# agent-surface:authored";
    public const string Hint = "<!-- Hand-written guidance goes here: `generate` keeps this region and `check` ignores it. -->";

    private static readonly Regex AuthoredDescription = new(@"(?m)^description:[^\r\n]*#[ \t]*agent-surface:authored[ \t]*(?=\r?$)");
    private static readonly Regex GeneratedDescription = new(@"(?m)^description:[^\r\n]*");

    /// <summary>Returns <paramref name="generated"/> with the authored parts of <paramref name="existing"/> carried over.</summary>
    /// <exception cref="InvalidDataException"><paramref name="existing"/> has an unterminated or repeated authored region.</exception>
    public static string Merge(string generated, string existing)
    {
        var result = generated;
        var existingRegion = FindRegion(existing);
        if (existingRegion is { } source && FindRegion(result) is { } target)
        {
            result = result.Substring(0, target.Start) + existing.Substring(source.Start, source.Length) + result.Substring(target.Start + target.Length);
        }

        var frontmatterEnd = FrontmatterEnd(existing);
        var description = AuthoredDescription.Match(existing, 0, frontmatterEnd);
        if (description.Success)
        {
            result = GeneratedDescription.Replace(result, _ => description.Value, 1);
        }

        return result;
    }

    /// <summary>Returns whether <paramref name="actual"/> differs from <paramref name="generated"/> only in its authored parts.</summary>
    public static bool GeneratedPartsEqual(string actual, string generated)
    {
        try
        {
            return string.Equals(Merge(generated, actual), actual, StringComparison.Ordinal);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static (int Start, int Length)? FindRegion(string text)
    {
        var start = text.IndexOf(RegionStart, StringComparison.Ordinal);
        if (start < 0)
        {
            return text.IndexOf(RegionEnd, StringComparison.Ordinal) < 0
                ? null
                : throw new InvalidDataException($"SKILL.md has '{RegionEnd}' without a preceding '{RegionStart}'.");
        }

        var contentStart = start + RegionStart.Length;
        var end = text.IndexOf(RegionEnd, contentStart, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidDataException($"SKILL.md has '{RegionStart}' without a matching '{RegionEnd}'. Fix the region before running generate.");
        }

        if (text.IndexOf(RegionStart, contentStart, StringComparison.Ordinal) >= 0
            || text.IndexOf(RegionEnd, end + RegionEnd.Length, StringComparison.Ordinal) >= 0
            || text.LastIndexOf(RegionEnd, start, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidDataException($"SKILL.md has more than one '{RegionStart}' region or a stray '{RegionEnd}'; keep all hand-written guidance in one region.");
        }

        return (contentStart, end - contentStart);
    }

    private static int FrontmatterEnd(string text)
    {
        if (!text.StartsWith("---", StringComparison.Ordinal))
        {
            return 0;
        }

        var close = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        return close < 0 ? 0 : close;
    }
}
