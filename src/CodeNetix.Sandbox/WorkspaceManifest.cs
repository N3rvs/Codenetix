using System.Security.Cryptography;
using System.Text;

namespace CodeNetix.Sandbox;

/// <summary>
/// Huella del árbol de <c>/workspace</c> sin <c>.git</c> (AD-6): un registro por archivo regular
/// (<c>"&lt;sha256&gt;  ./&lt;ruta&gt;\0"</c>, el formato de <c>sha256sum -z</c>) y por enlace simbólico
/// (<c>"L &lt;destino&gt; ./&lt;ruta&gt;\0"</c>), ordenados por bytes (como <c>LC_ALL=C sort -z</c>) y resumidos con
/// SHA-256. Se calcula al subir el tar del <c>BaseSha</c> y se compara con la que <see cref="Script"/> calcula dentro
/// del contenedor, así que ambos lados deben producir exactamente los mismos bytes. Las carpetas <c>node_modules</c>
/// (las instala el perfil node, historia 9.2) no cuentan en esa huella: ver <see cref="IsExcluded"/>.
/// Excepción (historia 9.3): los archivos que el repositorio versiona bajo <c>node_modules</c>, y solo esos, tienen su
/// propia huella (<see cref="ComputeNodeModulesDigest"/>), que el Sandbox recalcula ruta a ruta con
/// <see cref="NodeModulesRecordsScript"/>: un cambio o un borrado real se detecta y lo que instala npm no cuenta.
/// </summary>
internal sealed class WorkspaceManifest
{
    /// <summary>
    /// Script de <c>sh -c</c> (en <c>/workspace</c>) que imprime <c>"&lt;sha256&gt;  -"</c> con la huella del árbol actual,
    /// sin <c>node_modules</c>.
    /// </summary>
    public const string Script =
        "export LC_ALL=C; set -e; { find . -mindepth 1 -name node_modules -prune -o -type f -exec sha256sum -z -- {} + ; "
        + "find . -mindepth 1 -name node_modules -prune -o -type l -printf 'L %l %p\\0'; } | sort -z | sha256sum";

    /// <summary>
    /// Script de <c>sh -c</c> (en <c>/workspace</c>) que imprime los registros de las rutas que recibe como argumentos
    /// (<c>./node_modules/…</c>) en el formato de <see cref="AddFile"/> y <see cref="AddSymlink"/>. Una ruta que ya no
    /// existe no imprime nada, así que un borrado cambia la huella.
    /// </summary>
    public const string NodeModulesRecordsScript =
        "export LC_ALL=C; for p; do if [ -L \"$p\" ]; then printf 'L %s %s\\0' \"$(readlink -- \"$p\")\" \"$p\"; "
        + "elif [ -f \"$p\" ]; then sha256sum -z -- \"$p\"; fi; done";

    /// <summary>Carpeta que nunca forma parte de la huella principal ni del tar exportado (historia 9.2).</summary>
    public const string ExcludedDirectory = "node_modules";

    /// <summary><c>true</c> si algún segmento de <paramref name="path"/> es <see cref="ExcludedDirectory"/> (como <c>find -name … -prune</c>).</summary>
    public static bool IsExcluded(string path) =>
        path.Split('/').Any(segment => string.Equals(segment, ExcludedDirectory, StringComparison.Ordinal));

    private readonly List<byte[]> _records = [];

    /// <summary>Registros de lo versionado bajo <c>node_modules</c> (huella aparte).</summary>
    private readonly List<byte[]> _nodeModulesRecords = [];

    private readonly List<string> _nodeModulesPaths = [];

    /// <summary>Rutas relativas de los archivos y enlaces versionados bajo <c>node_modules</c>.</summary>
    public IReadOnlyList<string> NodeModulesPaths => _nodeModulesPaths;

    /// <summary>Añade un archivo regular con ruta relativa <paramref name="path"/> (segmentos unidos por <c>/</c>).</summary>
    public void AddFile(string path, byte[] sha256) =>
        Add(path, Encoding.UTF8.GetBytes($"{Convert.ToHexStringLower(sha256)}  ./{path}\0"));

    /// <summary>Añade un enlace simbólico con ruta relativa <paramref name="path"/> y destino <paramref name="target"/>.</summary>
    public void AddSymlink(string path, string target) =>
        Add(path, Encoding.UTF8.GetBytes($"L {target} ./{path}\0"));

    private void Add(string path, byte[] record)
    {
        if (IsExcluded(path))
        {
            _nodeModulesRecords.Add(record);
            _nodeModulesPaths.Add(path);
        }
        else
        {
            _records.Add(record);
        }
    }

    /// <summary>SHA-256 de la huella sin <c>node_modules</c>.</summary>
    public string ComputeDigest() => DigestOf(_records);

    /// <summary>SHA-256 de la huella de lo versionado bajo <c>node_modules</c>.</summary>
    public string ComputeNodeModulesDigest() => DigestOf(_nodeModulesRecords);

    /// <summary>
    /// Huella de la salida de <see cref="NodeModulesRecordsScript"/> (registros terminados en <c>\0</c>, quizá de varias
    /// ejecuciones): coincide con <see cref="ComputeNodeModulesDigest"/> si nada ha cambiado.
    /// </summary>
    public static string DigestOfRecordsOutput(IEnumerable<byte[]> outputs)
    {
        var records = new List<byte[]>();
        foreach (var output in outputs)
        {
            var start = 0;
            for (var i = 0; i < output.Length; i++)
            {
                if (output[i] == 0)
                {
                    records.Add(output[start..(i + 1)]);
                    start = i + 1;
                }
            }
        }

        return DigestOf(records);
    }

    /// <summary>SHA-256 en hexadecimal (minúsculas) de los registros ordenados por bytes.</summary>
    private static string DigestOf(IEnumerable<byte[]> records)
    {
        List<byte[]> sorted = [.. records];
        sorted.Sort((a, b) => a.AsSpan().SequenceCompareTo(b));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var record in sorted)
        {
            hash.AppendData(record);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Extrae la huella de la salida de <c>sha256sum</c> (<c>"&lt;hex&gt;  -"</c>); <c>null</c> si no la reconoce.</summary>
    public static string? ParseDigest(string output)
    {
        var trimmed = output.Trim();
        var space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        var hex = space < 0 ? trimmed : trimmed[..space];
        return hex.Length == 64 && hex.All(char.IsAsciiHexDigitLower) ? hex : null;
    }

    /// <summary>
    /// Parte <paramref name="items"/> en grupos que caben como argumentos de un exec (como mucho
    /// <paramref name="maxCount"/> elementos y <paramref name="maxBytes"/> bytes por grupo).
    /// </summary>
    public static IEnumerable<string[]> Chunk(IReadOnlyList<string> items, int maxCount = 500, int maxBytes = 64 * 1024)
    {
        var current = new List<string>();
        var bytes = 0;
        foreach (var item in items)
        {
            var size = Encoding.UTF8.GetByteCount(item) + 1;
            if (current.Count > 0 && (current.Count >= maxCount || bytes + size > maxBytes))
            {
                yield return [.. current];
                current.Clear();
                bytes = 0;
            }

            current.Add(item);
            bytes += size;
        }

        if (current.Count > 0)
        {
            yield return [.. current];
        }
    }
}
