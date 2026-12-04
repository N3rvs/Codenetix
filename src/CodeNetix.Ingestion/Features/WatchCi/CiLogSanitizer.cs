using System.Text;
using System.Text.RegularExpressions;
using CodeNetix.Contracts;

namespace CodeNetix.Ingestion.Features.WatchCi;

/// <summary>
/// Limpieza y recorte determinista de los registros de GitHub Actions antes de pasarlos al Analista (historia 9.4):
/// <list type="number">
/// <item>Si el flujo venía recortado por el principio, descarta una primera línea partida (evita marcas de tiempo, secuencias
/// ANSI o secretos cortados a mitad).</item>
/// <item>Elimina códigos de color y control ANSI (CSI, OSC, DCS/APC/PM/SOS y controles C0/C1).</item>
/// <item>Elimina las marcas de tiempo ISO-8601 (<c>2026-12-02T10:15:30.1234567Z </c>) de cada línea.</item>
/// <item>Aplica <see cref="ISecretRedactor.Redact"/> <b>antes</b> del recorte final en bytes para no filtrar secretos partidos.</item>
/// <item>Garantiza el tope en bytes UTF-8 por trabajo (32 KiB) y total (64 KiB), conservando siempre el final.</item>
/// </list>
/// </summary>
internal static partial class CiLogSanitizer
{
    private const int PartialFirstLineSearchLimit = 512;

    /// <summary>Tope en bytes UTF-8 (ya limpias y redactadas) de las líneas de fallo del extracto.</summary>
    public const int MaxHighlightBytes = 12 * 1024;

    internal const string HighlightsHeading = "== Líneas de fallo detectadas ==";
    internal const string TailHeading = "== Final del registro ==";

    /// <summary>
    /// Extracto de un trabajo: si el registro se recortó y hay líneas de fallo, <c>== Líneas de fallo detectadas ==</c> (hasta
    /// 12 KiB, las primeras) seguido de <c>== Final del registro ==</c> y la cola con el presupuesto restante; todo dentro de
    /// <paramref name="maxBytes"/>. Las líneas de fallo reciben el mismo tratamiento que la cola (ANSI, marcas de tiempo,
    /// control, redacción de secretos antes de cualquier corte en bytes, cortes UTF-8 seguros).
    /// </summary>
    public static (string Text, bool Truncated) BuildJobExcerpt(
        string tail,
        bool streamWasTruncated,
        string? highlights,
        int maxBytes,
        ISecretRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(tail);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        if (!streamWasTruncated || string.IsNullOrWhiteSpace(highlights))
        {
            return SanitizeJobLog(tail, streamWasTruncated, maxBytes, redactor);
        }

        var cleanHighlights = CleanAndRedact(highlights, dropPartialFirstLine: false, redactor);
        if (string.IsNullOrWhiteSpace(cleanHighlights))
        {
            return SanitizeJobLog(tail, streamWasTruncated, maxBytes, redactor);
        }

        var (kept, _) = KeepUtf8Head(cleanHighlights, Math.Min(MaxHighlightBytes, maxBytes / 2));
        var prefix = string.Concat(HighlightsHeading, "\n", kept, "\n", TailHeading, "\n");
        var tailBudget = maxBytes - Encoding.UTF8.GetByteCount(prefix);
        if (string.IsNullOrWhiteSpace(kept) || tailBudget < 512)
        {
            return SanitizeJobLog(tail, streamWasTruncated, maxBytes, redactor);
        }

        var (tailText, _) = SanitizeJobLog(tail, streamWasTruncated, tailBudget, redactor);
        return (prefix + tailText, true);
    }

    /// <summary>Conserva los primeros <paramref name="maxBytes"/> bytes UTF-8 sin partir caracteres ni líneas.</summary>
    public static (string Text, bool Truncated) KeepUtf8Head(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return (text, false);
        }

        var end = maxBytes;
        while (end > 0 && (bytes[end] & 0xC0) == 0x80)
        {
            end--;
        }

        var sliced = Encoding.UTF8.GetString(bytes, 0, end);
        var newline = sliced.LastIndexOf('\n');
        if (newline > 0)
        {
            sliced = sliced[..newline];
        }

        return (sliced, true);
    }

    public static (string Text, bool Truncated) SanitizeJobLog(
        string rawText,
        bool streamWasTruncated,
        int maxBytes,
        ISecretRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        var redacted = CleanAndRedact(rawText, streamWasTruncated, redactor);
        var (bounded, tailTruncated) = KeepUtf8Tail(redacted, maxBytes);
        return (bounded, streamWasTruncated || tailTruncated);
    }

    /// <summary>Limpia (ANSI, marcas de tiempo, control) y redacta secretos; sin ningún corte en bytes.</summary>
    private static string CleanAndRedact(string rawText, bool dropPartialFirstLine, ISecretRedactor redactor)
    {
        var text = rawText;

        if (dropPartialFirstLine && text.Length > 0)
        {
            var searchLen = Math.Min(text.Length, PartialFirstLineSearchLimit);
            var firstNewline = text.IndexOf('\n', 0, searchLen);
            if (firstNewline >= 0 && firstNewline + 1 < text.Length)
            {
                text = text[(firstNewline + 1)..];
            }
        }

        // Quitar BOM UTF-8 inicial si lo hubiera.
        if (text.StartsWith('\uFEFF'))
        {
            text = text[1..];
        }

        // Eliminar secuencias de escape ANSI / terminal (7 bits y 8 bits).
        text = OscOrStringEscapePattern().Replace(text, string.Empty);
        text = C1StringControlPattern().Replace(text, string.Empty);
        text = AnsiEscapePattern().Replace(text, string.Empty);

        // Normalizar saltos de línea.
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        // Limpiar línea a línea: BOM residual, marcas de tiempo de GitHub Actions y caracteres de control.
        var rawLines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i];
            if (line.StartsWith('\uFEFF'))
            {
                line = line[1..];
            }

            line = LineTimestampPattern().Replace(line, string.Empty);
            AppendCleanLine(sb, line);
            if (i < rawLines.Length - 1)
            {
                sb.Append('\n');
            }
        }

        // Redactar secretos ANTES de cualquier recorte adicional en bytes.
        return redactor.Redact(sb.ToString()).TrimEnd();
    }

    /// <summary>Conserva los últimos <paramref name="maxBytes"/> bytes UTF-8 de <paramref name="text"/> sin partir caracteres.</summary>
    public static (string Text, bool Truncated) KeepUtf8Tail(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return (text, false);
        }

        var start = bytes.Length - maxBytes;
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80)
        {
            start++;
        }

        var sliced = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);

        // Si hay un salto de línea cerca del corte, alinear al inicio de la siguiente línea completa.
        var searchLen = Math.Min(sliced.Length, PartialFirstLineSearchLimit);
        var newline = sliced.IndexOf('\n', 0, searchLen);
        if (newline >= 0 && newline + 1 < sliced.Length)
        {
            sliced = sliced[(newline + 1)..];
        }

        return (sliced, true);
    }

    private static void AppendCleanLine(StringBuilder sb, string line)
    {
        foreach (var c in line)
        {
            if (c == '\t')
            {
                sb.Append(c);
            }
            else if (char.IsControl(c) || c is '\u2028' or '\u2029')
            {
                continue;
            }
            else
            {
                sb.Append(c);
            }
        }
    }

    [GeneratedRegex(@"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\|$)|\x1b[PX^_][\s\S]*?(?:\x1b\\|$)", RegexOptions.CultureInvariant)]
    private static partial Regex OscOrStringEscapePattern();

    [GeneratedRegex(@"\u009d[^\x07\u009c]*(?:\x07|\u009c|$)|[\u0090\u0098\u009e\u009f][\s\S]*?(?:\u009c|$)", RegexOptions.CultureInvariant)]
    private static partial Regex C1StringControlPattern();

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapePattern();

    [GeneratedRegex(@"^\s*\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z[ \t]?", RegexOptions.CultureInvariant)]
    private static partial Regex LineTimestampPattern();
}
