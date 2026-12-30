namespace RigControl.Desktop;

/// <summary>Which files may be chosen: a name for the list and the endings without a dot ("stl"). No endings = every file.</summary>
internal sealed record FileFilter(string Name, IReadOnlyList<string> Extensions)
{
    public static readonly FileFilter All = new("All files", Array.Empty<string>());

    /// <summary>
    /// Reads the form the page uses for Windows ("Models (*.stl;*.obj)|*.stl;*.obj"). Only the first entry counts,
    /// because the Mac's window has no list of kinds. Anything unreadable means "every file".
    /// </summary>
    public static FileFilter Parse(string? text)
    {
        var parts = (text ?? "").Split('|');
        if (parts.Length < 2) return All;
        var endings = new List<string>();
        foreach (var pattern in parts[1].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!pattern.StartsWith("*.", StringComparison.Ordinal)) return All;
            var ending = pattern[2..];
            if (ending.Length == 0 || !ending.All(char.IsAsciiLetterOrDigit)) return All;
            endings.Add(ending.ToLowerInvariant());
        }
        return endings.Count == 0 ? All : new FileFilter(parts[0].Trim(), endings.Distinct().ToArray());
    }
}
