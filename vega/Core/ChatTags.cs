namespace PvPArenas;

internal static class ChatTags
{
    public const int MaxLength = 64;

    /// <summary>Vega limits a prefix to 64 characters, so colors are dropped before any of the chosen tags.</summary>
    public static string Format(IEnumerable<(string Text, string Color)> tags)
    {
        var shown = tags.Where(tag => tag.Text.Length > 0).ToList();
        for (int colored = shown.Count; colored >= 0; colored--)
        {
            string text = string.Concat(shown.Select((tag, i) => i < colored ? $"[c/{tag.Color}:{tag.Text}] " : $"({tag.Text}) "));
            if (text.Length <= MaxLength) return text;
        }
        return Format(shown.Take(shown.Count - 1));
    }
}
