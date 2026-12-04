using System.Text;
using System.Text.RegularExpressions;

namespace CodeNetix.Sandbox.Testing;

/// <summary>
/// Glob de <c>project.test_results</c> (historia 9.2), relativo a <c>workdir</c> o con <c>$CODENETIX_RESULTS</c>:
/// <c>**</c> cruza carpetas, <c>*</c> y <c>?</c> no. Se convierte en una ruta absoluta del Sandbox con una carpeta base
/// (la parte sin comodines, que se recorre con <c>find</c>) y una expresión regular para filtrar.
/// </summary>
internal sealed class ResultGlob
{
    private ResultGlob(string baseDirectory, Regex matcher, string absolutePattern, string fileNamePattern)
    {
        BaseDirectory = baseDirectory;
        FileNamePattern = fileNamePattern;
        Matcher = matcher;
        AbsolutePattern = absolutePattern;
    }

    /// <summary>Carpeta desde la que buscar (sin comodines).</summary>
    public string BaseDirectory { get; }

    public string AbsolutePattern { get; }

    /// <summary>Patrón de <c>find -name</c> para el último segmento (<c>*</c> si contiene <c>**</c>).</summary>
    public string FileNamePattern { get; }

    private Regex Matcher { get; }

    public bool IsMatch(string absolutePath) => Matcher.IsMatch(absolutePath);

    /// <summary>
    /// Interpreta <paramref name="pattern"/>: <c>$CODENETIX_RESULTS</c> (o <c>${CODENETIX_RESULTS}</c>) se sustituye por
    /// <paramref name="resultsDirectory"/>; lo demás es relativo a <paramref name="workdirPath"/>.
    /// </summary>
    public static ResultGlob Create(string pattern, string workdirPath, string resultsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        var trimmed = pattern.Trim();
        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') || (trimmed.Length >= 2 && trimmed[1] == ':'))
        {
            throw new FormatException($"project.test_results debe ser relativo a workdir o empezar por $CODENETIX_RESULTS: {pattern}");
        }

        var expanded = trimmed
            .Replace("${" + ProjectProfileResolver.ResultsVariable + "}", resultsDirectory, StringComparison.Ordinal)
            .Replace("$" + ProjectProfileResolver.ResultsVariable, resultsDirectory, StringComparison.Ordinal)
            .Replace('\\', '/');
        if (!expanded.StartsWith('/'))
        {
            expanded = workdirPath.TrimEnd('/') + "/" + expanded;
        }

        var segments = expanded.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s != ".")
            .ToList();
        if (segments.Contains(".."))
        {
            throw new FormatException($"project.test_results no puede contener '..': {pattern}");
        }

        var literal = new List<string>();
        foreach (var segment in segments.Take(segments.Count - 1))
        {
            if (segment.IndexOfAny(['*', '?']) >= 0)
            {
                break;
            }

            literal.Add(segment);
        }

        var absolute = "/" + string.Join('/', segments);
        var last = segments.Count == 0 ? "*" : segments[^1];
        var namePattern = last.Contains("**", StringComparison.Ordinal)
            ? "*"
            : last.Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);
        return new ResultGlob("/" + string.Join('/', literal), ToRegex(absolute), absolute, namePattern);
    }

    private static Regex ToRegex(string glob)
    {
        var builder = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        builder.Append("(?:.*/)?");
                    }
                    else
                    {
                        builder.Append(".*");
                    }
                }
                else
                {
                    builder.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                builder.Append("[^/]");
            }
            else
            {
                builder.Append(Regex.Escape(c.ToString()));
            }
        }

        builder.Append('$');
        // Sin retroceso: el tiempo de coincidencia es lineal, sea cual sea el glob del repositorio.
        return new Regex(builder.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }
}
