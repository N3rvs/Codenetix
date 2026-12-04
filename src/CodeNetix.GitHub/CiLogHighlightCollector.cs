using System.Text;
using System.Text.RegularExpressions;

namespace CodeNetix.GitHub;

/// <summary>
/// Historia 9.4: mientras se recorre el registro completo de un trabajo, recoge las «líneas de fallo» (nombre de la prueba
/// fallida, aserciones, errores de compilación...) con una línea de contexto antes y unas pocas después, fusionando las
/// ventanas que se solapan. Se queda con las <b>primeras</b> coincidencias hasta llenar el tope. El registro no es de
/// confianza: solo se trata como datos, con un patrón sin retroceso (<see cref="RegexOptions.NonBacktracking"/>) y sin
/// examinar líneas de más de <see cref="MaxLineBytes"/> bytes. El texto devuelto está <b>sin limpiar</b> (ANSI, marcas de
/// tiempo y secretos se tratan después, igual que la cola).
/// </summary>
internal sealed class CiLogHighlightCollector(int maxBytes)
{
    /// <summary>Las líneas más largas no se comparan con los patrones (y se recortan si hacen de contexto).</summary>
    public const int MaxLineBytes = 4096;

    /// <summary>Líneas de contexto que se conservan después de cada coincidencia.</summary>
    public const int FollowingContextLines = 6;

    internal const string Separator = "[...]";

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static readonly Regex AnsiPattern = new(@"\x1b\[[0-?]*[ -/]*[@-~]", Options);

    private static readonly Regex TimestampPattern = new(@"^\s*\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z[ \t]?", Options);

    private static readonly Regex FailurePattern = new(
        @"^\s*(?:failed \S|Failed \S|Failed!|FAIL |FAILED(?: |$)|> Task \S+ FAILED)"
        + @"|^E\s{3}"
        + @"|^\s*(?:Expected|Actual):"
        + @"|\[FAIL\]|(?:^|\W)Assert\."
        + @"|error (?:CS|MSB)\d+"
        + @"|##\[error\]"
        + @"|●|✕|×|AssertionError"
        + @"|= FAILURES ="
        + @"|Tests run: .*(?:Failures|Errors): [1-9]"
        + @"|<<< (?:FAILURE|ERROR)!"
        + @"|BUILD FAILURE"
        + @"|(?:^|\s)[\w.]*(?:Error|Exception):",
        Options);

    private readonly byte[] _line = new byte[MaxLineBytes];
    private readonly List<string> _lines = [];
    private int _length;
    private bool _overlong;
    private string? _previous;
    private bool _lastWasEmitted;
    private int _trailing;
    private int _emittedBytes;
    private bool _full;

    /// <summary>Texto recogido (líneas separadas por <c>\n</c>), o cadena vacía si no hubo coincidencias.</summary>
    public string Text => string.Join('\n', _lines);

    /// <summary>Procesa otro trozo del flujo (puede acabar a mitad de línea).</summary>
    public void Add(ReadOnlySpan<byte> chunk)
    {
        while (!chunk.IsEmpty && !_full)
        {
            var newline = chunk.IndexOf((byte)'\n');
            var piece = newline < 0 ? chunk : chunk[..newline];
            var room = MaxLineBytes - _length;
            if (piece.Length > room)
            {
                piece = piece[..room];
                _overlong = true;
            }

            piece.CopyTo(_line.AsSpan(_length));
            _length += piece.Length;
            if (newline < 0)
            {
                if (chunk.Length > piece.Length)
                {
                    _overlong = true;
                }

                return;
            }

            if (newline > piece.Length)
            {
                _overlong = true;
            }

            FinishLine();
            chunk = chunk[(newline + 1)..];
        }
    }

    /// <summary>Cierra la última línea si el flujo no acababa en salto de línea.</summary>
    public void Complete()
    {
        if (_length > 0 && !_full)
        {
            FinishLine();
        }
    }

    internal static bool IsFailureLine(string line)
    {
        var candidate = line;
        if (candidate.Contains('\u001b', StringComparison.Ordinal))
        {
            candidate = AnsiPattern.Replace(candidate, string.Empty);
        }

        if (candidate.Length > 20 && (char.IsDigit(candidate[0]) || char.IsWhiteSpace(candidate[0])))
        {
            candidate = TimestampPattern.Replace(candidate, string.Empty);
        }

        return FailurePattern.IsMatch(candidate);
    }

    private void FinishLine()
    {
        var text = Encoding.UTF8.GetString(_line, 0, _length).TrimEnd('\r');
        var matchable = !_overlong;
        if (_overlong)
        {
            text = text.TrimEnd('�');
        }

        _length = 0;
        _overlong = false;

        if (matchable && IsFailureLine(text))
        {
            if (!_lastWasEmitted && _previous is not null)
            {
                Emit(_previous);
            }

            Emit(text);
            _trailing = FollowingContextLines;
        }
        else if (_trailing > 0)
        {
            Emit(text);
            _trailing--;
        }
        else
        {
            _previous = text;
            _lastWasEmitted = false;
        }
    }

    private void Emit(string line)
    {
        _previous = null;
        if (_full)
        {
            return;
        }

        var separator = !_lastWasEmitted && _lines.Count > 0;
        var cost = Encoding.UTF8.GetByteCount(line) + 1 + (separator ? Separator.Length + 1 : 0);
        if (_emittedBytes + cost > maxBytes)
        {
            _full = true;
            return;
        }

        if (separator)
        {
            _lines.Add(Separator);
        }

        _lines.Add(line);
        _emittedBytes += cost;
        _lastWasEmitted = true;
    }
}
