using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace CodeNetix.Sandbox;

/// <summary>
/// Cuerpo de <c>PUT /containers/{id}/archive</c>: reescribe al vuelo el tar de <c>git archive</c> para subirlo a
/// <c>/workspace</c> sin que nada escape de esa raíz:
/// <list type="bullet">
/// <item>primero una entrada <c>./</c> (directorio 0755 de 1000:1000), para que la raíz del volumen sea del usuario
/// <c>sandbox</c>;</item>
/// <item>todas las entradas pasan a ser de 1000:1000 (<c>git archive</c> las marca como root);</item>
/// <item>se descartan la cabecera global PAX, las rutas absolutas o con <c>..</c>, cualquier entrada bajo <c>.git</c> o
/// bajo un enlace simbólico ya visto, los enlaces simbólicos absolutos o que salen de la raíz y los tipos especiales
/// (dispositivos, FIFO);</item>
/// <item>un enlace duro (que <c>git archive</c> nunca produce) hace fallar la subida con <see cref="InvalidDataException"/>.</item>
/// </list>
/// </summary>
internal sealed class WorkspaceArchiveContent : HttpContent
{
    public const int SandboxUid = 1000;

    public const int SandboxGid = 1000;

    private const UnixFileMode RootMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private readonly Stream _source;

    private WorkspaceManifest _manifest = new();

    public WorkspaceArchiveContent(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        _source.Position = 0;
        _manifest = new WorkspaceManifest();
        _gradleWrapperDirectories.Clear();
        var reader = new TarReader(_source, leaveOpen: true);
        await using (reader.ConfigureAwait(false))
        {
            var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true);
            await using (writer.ConfigureAwait(false))
            {
                await writer.WriteEntryAsync(Owned(new PaxTarEntry(TarEntryType.Directory, "./") { Mode = RootMode }), cancellationToken).ConfigureAwait(false);

                var symlinks = new List<string[]>();
                while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                {
                    if (entry.EntryType == TarEntryType.HardLink)
                    {
                        throw new InvalidDataException($"el tar contiene un enlace duro ('{entry.Name}'), que git archive nunca produce");
                    }

                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory or TarEntryType.SymbolicLink)
                        || SegmentsOf(entry.Name) is not { Length: > 0 } segments
                        || segments.Contains(".git")
                        || symlinks.Any(link => IsUnder(segments, link)))
                    {
                        continue;
                    }

                    if (entry.EntryType == TarEntryType.SymbolicLink)
                    {
                        // Lo que haya bajo el enlace se escribiría a través de él: se descarta en cualquier caso.
                        symlinks.Add(segments);
                        if (!IsContainedLink(segments, entry.LinkName))
                        {
                            continue;
                        }
                    }

                    var copy = Owned(new PaxTarEntry(entry));
                    await RecordAsync(_manifest, segments, entry, copy, cancellationToken).ConfigureAwait(false);
                    await writer.WriteEntryAsync(copy, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Huella (<see cref="WorkspaceManifest"/>) del árbol subido, calculada mientras se serializa el cuerpo (sin
    /// peticiones adicionales a Docker). Solo es válida tras una serialización completa.
    /// </summary>
    public string BaseDigest => _manifest.ComputeDigest();

    /// <summary>
    /// Lo que el Sandbox necesita saber del árbol del <c>BaseSha</c> (historia 9.3), calculado durante la misma
    /// serialización: los archivos versionados bajo <c>node_modules</c> (el tar sale de <c>git archive</c>, es decir, son
    /// los que devolvería <c>git ls-files</c>) con su huella, y las carpetas con Gradle Wrapper.
    /// </summary>
    public WorkspaceBaseFacts BaseFacts => new(
        _manifest.ComputeNodeModulesDigest(),
        [.. _manifest.NodeModulesPaths],
        _gradleWrapperDirectories.ToHashSet(StringComparer.Ordinal));

    /// <summary>Archivo que delata un Gradle Wrapper versionado.</summary>
    internal const string GradleWrapperProperties = "gradle/wrapper/gradle-wrapper.properties";

    private readonly List<string> _gradleWrapperDirectories = [];

    /// <summary>Anota en <paramref name="manifest"/> un archivo regular (su SHA-256) o un enlace simbólico escrito.</summary>
    private async Task RecordAsync(WorkspaceManifest manifest, string[] segments, TarEntry entry, PaxTarEntry copy, CancellationToken cancellationToken)
    {
        var path = string.Join('/', segments);
        if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
            && (path == GradleWrapperProperties || path.EndsWith("/" + GradleWrapperProperties, StringComparison.Ordinal)))
        {
            _gradleWrapperDirectories.Add(path.Length == GradleWrapperProperties.Length ? "." : path[..^(GradleWrapperProperties.Length + 1)]);
        }

        switch (entry.EntryType)
        {
            case TarEntryType.SymbolicLink:
                manifest.AddSymlink(path, entry.LinkName);
                break;

            case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                if (copy.DataStream is not { } data)
                {
                    manifest.AddFile(path, SHA256.HashData(ReadOnlySpan<byte>.Empty));
                    break;
                }

                if (!data.CanSeek)
                {
                    // Sin posibilidad de rebobinar: se copia para poder leerlo dos veces (hash y escritura).
                    var buffer = new MemoryStream();
                    await data.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
                    buffer.Position = 0;
                    copy.DataStream = buffer;
                    data = buffer;
                }

                var start = data.Position;
                manifest.AddFile(path, await SHA256.HashDataAsync(data, cancellationToken).ConfigureAwait(false));
                data.Position = start;
                break;
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    /// <summary>¿Algún segmento de la ruta es <c>.git</c>?</summary>
    internal static bool IsUnderGit(string name) =>
        name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment == ".git");

    /// <summary>
    /// Segmentos de una ruta relativa (sin <c>.</c>); <c>null</c> si es absoluta o tiene <c>..</c>. Vacío para la raíz.
    /// </summary>
    internal static string[]? SegmentsOf(string name)
    {
        var normalized = name.Replace('\\', '/');
        if (normalized.StartsWith('/'))
        {
            return null;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToArray();
        return segments.Contains("..") ? null : segments;
    }

    /// <summary>¿El destino relativo del enlace en <paramref name="link"/> se queda dentro de la raíz?</summary>
    internal static bool IsContainedLink(string[] link, string target)
    {
        if (string.IsNullOrEmpty(target) || target.Replace('\\', '/').StartsWith('/'))
        {
            return false;
        }

        // Se resuelve desde el directorio del enlace; la profundidad nunca puede bajar de la raíz.
        var depth = link.Length - 1;
        foreach (var segment in target.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (--depth < 0)
                {
                    return false;
                }
            }
            else if (segment != ".")
            {
                depth++;
            }
        }

        return true;
    }

    private static bool IsUnder(string[] path, string[] ancestor) =>
        path.Length > ancestor.Length && path.AsSpan(0, ancestor.Length).SequenceEqual(ancestor);

    private static PaxTarEntry Owned(PaxTarEntry entry)
    {
        entry.Uid = SandboxUid;
        entry.Gid = SandboxGid;
        entry.UserName = "sandbox";
        entry.GroupName = "sandbox";
        return entry;
    }
}

/// <summary>Datos del árbol del <c>BaseSha</c> que usa el Sandbox (historia 9.3).</summary>
/// <param name="NodeModulesDigest">Huella de lo versionado bajo <c>node_modules</c> (<see cref="WorkspaceManifest.ComputeNodeModulesDigest"/>).</param>
/// <param name="NodeModulesPaths">Rutas relativas versionadas bajo <c>node_modules</c> (vacío en casi todos los repos).</param>
/// <param name="GradleWrapperDirectories">Carpetas (<c>.</c> para la raíz) con <c>gradle/wrapper/gradle-wrapper.properties</c>.</param>
internal sealed record WorkspaceBaseFacts(
    string NodeModulesDigest,
    IReadOnlyList<string> NodeModulesPaths,
    IReadOnlySet<string> GradleWrapperDirectories)
{
    public static readonly WorkspaceBaseFacts Empty = new(new WorkspaceManifest().ComputeNodeModulesDigest(), [], new HashSet<string>());

    /// <summary>¿Trae el commit base un Gradle Wrapper en <paramref name="workdir"/> (relativo, <c>.</c> para la raíz)?</summary>
    public bool HasGradleWrapperIn(string workdir)
    {
        var normalized = string.IsNullOrEmpty(workdir) ? "." : workdir.Trim('/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return GradleWrapperDirectories.Contains(normalized.Length == 0 ? "." : normalized);
    }
}
