using System.Text;

namespace Meminerva.Memory;

/// <summary>
/// Lowercase term splitting that also breaks camelCase/PascalCase, so a query like
/// "query engine" can match the symbol MemoryQueryEngine.
/// </summary>
public static class TextTokenizer
{
    public static IEnumerable<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;

        var current = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsLetterOrDigit(ch))
            {
                var startsNewWord = current.Length > 0 && char.IsUpper(ch) && char.IsLower(text[i - 1]);
                if (startsNewWord)
                {
                    yield return current.ToString().ToLowerInvariant();
                    current.Clear();
                }
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                yield return current.ToString().ToLowerInvariant();
                current.Clear();
            }
        }

        if (current.Length > 0) yield return current.ToString().ToLowerInvariant();
    }
}
