using System.Text.RegularExpressions;

namespace Meminerva.Core.Utilities;

/// <summary>Normalizes source text so cosmetic edits do not invalidate summaries.</summary>
public static class SourceNormalizer
{
    private static readonly Regex BlockComment = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex LineComment = new(@"//[^\r\n]*", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public static string Normalize(string? source)
    {
        if (string.IsNullOrEmpty(source)) return string.Empty;
        var noComments = BlockComment.Replace(source, " ");
        noComments = LineComment.Replace(noComments, " ");
        return Whitespace.Replace(noComments, " ").Trim();
    }

    public static string Truncate(string? source, int max)
    {
        if (string.IsNullOrEmpty(source)) return string.Empty;
        if (source.Length <= max) return source;
        return source[..max] + "\n// ... truncated ...";
    }
}
