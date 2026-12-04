using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNetix.Contracts;
using CodeNetix.Sandbox.Docker;
using Microsoft.Extensions.Logging;

namespace CodeNetix.Sandbox;

/// <summary>
/// Relevo del Gateway para Docker Desktop. Con CodeNetix en el host (<c>dotnet codenetix.dll serve</c>) la IP del bridge
/// <c>codenetix-sandbox</c> pertenece a la VM Linux de Docker Desktop y no al host, así que <c>ExtraHosts gateway:&lt;ip&gt;</c>
/// no llega a ningún sitio (ECONNREFUSED en los puertos del LLM y del proxy <c>CONNECT</c>). Solución: un único contenedor
/// de larga vida, <see cref="ContainerName"/>, que
/// <list type="bullet">
/// <item>escucha únicamente el puerto del LLM y el del proxy y reenvía cada conexión a <c>host.docker.internal:&lt;mismo puerto&gt;</c>;</item>
/// <item>está en el bridge por defecto (para alcanzar el host) y, además, en la red <c>internal</c> del Sandbox con el alias
/// <c>gateway</c>: los Sandboxes siguen solo en la red interna y su única salida son esos dos puertos;</item>
/// <item>no publica ningún puerto en el host, corre sin privilegios (usuario 1000, <c>CapDrop ALL</c>, raíz de solo lectura) y con
/// memoria y procesos limitados.</item>
/// </list>
/// Se crea de forma perezosa antes del primer Sandbox, se reutiliza entre Ejecuciones y se recrea si falta, está parado o
/// cambian su imagen o sus puertos. Al apagar CodeNetix se deja en marcha (cuesta unos MiB; la siguiente instancia lo reutiliza);
/// no lleva la etiqueta <c>codenetix.run</c>, por lo que la limpieza de huérfanos del arranque nunca lo toca.
/// </summary>
internal sealed partial class GatewayRelay(DockerClient docker, ILogger<GatewayRelay> logger)
{
    public const string ContainerName = "codenetix-gateway-relay";

    public const string RoleLabel = "codenetix.role";

    public const string RoleValue = "gateway-relay";

    public const string SpecLabel = "codenetix.relay.spec";

    public const string ReadyFile = "/tmp/relay-ready";

    public const string HostAlias = "host.docker.internal";

    // 64 MiB no bastaba: Node lo superó con el tráfico de Claude Code y Docker lo mató (OOM) a mitad de Ejecución.
    internal const int MemoryMb = 256;

    internal const int PidsLimit = 64;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(15);

    private bool? _dockerDesktop;

    /// <summary>
    /// Decide si hace falta el relevo. Un contenedor host (configurado o autodetectado) manda siempre: ya está en la red con el
    /// alias <c>gateway</c>. Sin él: <c>off</c> nunca, <c>on</c> siempre y <c>auto</c> solo con Docker Desktop.
    /// </summary>
    internal static bool ShouldUse(GatewayRelayMode mode, bool dockerDesktop, bool hostContainerPresent) =>
        !hostContainerPresent
        && mode switch
        {
            GatewayRelayMode.Off => false,
            GatewayRelayMode.On => true,
            _ => dockerDesktop,
        };

    /// <summary>
    /// ¿El motor corre en una VM, de modo que la IP del bridge no es del host? Sí si <c>/info</c> dice
    /// <c>Docker Desktop</c> (<c>OperatingSystem</c>, o <c>Name = docker-desktop</c>) o si CodeNetix corre en Windows o macOS
    /// (cubre también Rancher Desktop, Colima, Podman machine…, cuyo <c>OperatingSystem</c> es el de la VM). En Linux nativo, no.
    /// </summary>
    internal static bool IsDockerDesktop(string? operatingSystem, string? name, bool hostIsWindowsOrMac) =>
        hostIsWindowsOrMac
        || (operatingSystem?.Contains("Docker Desktop", StringComparison.OrdinalIgnoreCase) ?? false)
        || string.Equals(name, "docker-desktop", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Asegura el relevo y devuelve <c>true</c> si queda en la red del Sandbox con el alias <c>gateway</c>; <c>false</c> si no
    /// hace falta (el llamante usa entonces <c>ExtraHosts</c>).
    /// </summary>
    public async Task<bool> EnsureAsync(SandboxOptions settings, string networkName, bool hostContainerPresent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // /info solo se consulta cuando la decisión depende de él.
        var dockerDesktop = !hostContainerPresent
            && settings.GatewayRelay == GatewayRelayMode.Auto
            && await IsDockerDesktopAsync(cancellationToken).ConfigureAwait(false);
        if (!ShouldUse(settings.GatewayRelay, dockerDesktop, hostContainerPresent))
        {
            return false;
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var image = string.IsNullOrWhiteSpace(settings.Image) ? SandboxOptions.DefaultImage : settings.Image.Trim();
            var body = BuildBody(image, settings);
            var spec = body["Labels"]![SpecLabel]!.GetValue<string>();

            using (var existing = await docker.InspectContainerAsync(ContainerName, cancellationToken).ConfigureAwait(false))
            {
                if (existing is not null)
                {
                    if (IsReusable(existing.RootElement, spec))
                    {
                        await docker.ConnectNetworkAsync(networkName, ContainerName, SandboxOptions.GatewayAlias, cancellationToken).ConfigureAwait(false);
                        return true;
                    }

                    LogRecreating();
                    await docker.RemoveContainerAsync(ContainerName, cancellationToken).ConfigureAwait(false);
                }
            }

            var id = await docker.CreateContainerAsync(ContainerName, body, cancellationToken).ConfigureAwait(false);
            try
            {
                await docker.ConnectNetworkAsync(networkName, id, SandboxOptions.GatewayAlias, cancellationToken).ConfigureAwait(false);
                await docker.StartContainerAsync(id, cancellationToken).ConfigureAwait(false);
                await WaitReadyAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await RemoveQuietlyAsync(id).ConfigureAwait(false);
                throw;
            }

            LogStarted(settings.LlmGatewayPort > 0 ? settings.LlmGatewayPort : SandboxOptions.DefaultLlmGatewayPort, ProxyPortOf(settings));
            return true;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Cuerpo de <c>POST /containers/create</c> del relevo (la forma la comprueban las pruebas).</summary>
    internal static JsonObject BuildBody(string image, SandboxOptions settings)
    {
        var llmPort = settings.LlmGatewayPort > 0 ? settings.LlmGatewayPort : SandboxOptions.DefaultLlmGatewayPort;
        var proxyPort = ProxyPortOf(settings);
        var labels = new JsonObject();
        foreach (var (key, value) in settings.ExtraLabels)
        {
            labels[key] = value;
        }

        labels[SandboxManager.ManagedLabel] = "true";
        labels[RoleLabel] = RoleValue;

        var memoryBytes = (long)MemoryMb * 1024 * 1024;
        var body = new JsonObject
        {
            ["Image"] = image,
            ["Cmd"] = new JsonArray("node", "--max-old-space-size=96", "-e", ScriptOf([llmPort, proxyPort])),
            ["User"] = SandboxManager.SandboxUser,
            ["Labels"] = labels,
            ["AttachStdin"] = false,
            ["AttachStdout"] = false,
            ["AttachStderr"] = false,
            ["Tty"] = false,
            ["OpenStdin"] = false,
            ["ExposedPorts"] = new JsonObject(),
            ["HostConfig"] = new JsonObject
            {
                // Bridge por defecto (alcanza el host); la red interna se une después con el alias gateway.
                ["NetworkMode"] = "bridge",
                ["ExtraHosts"] = new JsonArray($"{HostAlias}:host-gateway"),

                // Ningún puerto publicado en el host.
                ["PortBindings"] = new JsonObject(),
                ["PublishAllPorts"] = false,
                ["Privileged"] = false,
                ["Binds"] = new JsonArray(),
                ["Mounts"] = new JsonArray(),
                ["NanoCpus"] = 500_000_000L,
                ["Memory"] = memoryBytes,
                ["MemorySwap"] = memoryBytes,
                ["PidsLimit"] = PidsLimit,
                ["CapDrop"] = new JsonArray("ALL"),
                ["SecurityOpt"] = new JsonArray("no-new-privileges"),
                ["ReadonlyRootfs"] = true,
                ["Tmpfs"] = new JsonObject { ["/tmp"] = "rw,nosuid,nodev,noexec,size=1m,mode=1777" },
                ["Init"] = true,
                ["AutoRemove"] = false,
                // Si cae a mitad de una Ejecución, Docker lo vuelve a levantar (sin esto el Sandbox pierde el Gateway).
                ["RestartPolicy"] = new JsonObject { ["Name"] = "unless-stopped" },
            },
        };

        // La huella cubre todo lo anterior (imagen, puertos, límites, script): si cambia algo, se recrea.
        labels[SpecLabel] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString()))).ToLowerInvariant();
        return body;
    }

    /// <summary>Script de Node: un servidor TCP por puerto que reenvía a <c>host.docker.internal:&lt;puerto&gt;</c>.</summary>
    internal static string ScriptOf(IReadOnlyList<int> ports)
    {
        var list = string.Join(',', ports.Select(p => p.ToString(CultureInfo.InvariantCulture)));
        return
            "const net=require('net'),fs=require('fs');" +
            $"const ports=[{list}];let up=0;" +
            "for(const p of ports){" +
            $"net.createServer(c=>{{const u=net.connect(p,'{HostAlias}');" +
            "c.pipe(u);u.pipe(c);" +
            "c.on('error',()=>u.destroy());u.on('error',()=>c.destroy());" +
            "c.on('close',()=>u.destroy());u.on('close',()=>c.destroy());})" +
            $".listen(p,'0.0.0.0',()=>{{if(++up===ports.length)fs.writeFileSync('{ReadyFile}','1');}});" +
            "}";
    }

    /// <summary>En marcha y con la misma huella (imagen, puertos, límites y script).</summary>
    internal static bool IsReusable(JsonElement inspect, string spec) =>
        inspect.TryGetProperty("State", out var state)
        && state.TryGetProperty("Running", out var running)
        && running.ValueKind == JsonValueKind.True
        && inspect.TryGetProperty("Config", out var config)
        && config.TryGetProperty("Labels", out var labels)
        && labels.ValueKind == JsonValueKind.Object
        && labels.TryGetProperty(SpecLabel, out var current)
        && string.Equals(current.GetString(), spec, StringComparison.Ordinal);

    private static int ProxyPortOf(SandboxOptions settings) =>
        settings.ConnectProxyPort > 0 ? settings.ConnectProxyPort : SandboxOptions.DefaultConnectProxyPort;

    private async Task<bool> IsDockerDesktopAsync(CancellationToken cancellationToken)
    {
        if (_dockerDesktop is { } known)
        {
            return known;
        }

        var hostIsWindowsOrMac = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        try
        {
            using var info = await docker.GetInfoAsync(cancellationToken).ConfigureAwait(false);
            var root = info.RootElement;
            var detected = IsDockerDesktop(StringOf(root, "OperatingSystem"), StringOf(root, "Name"), hostIsWindowsOrMac);
            _dockerDesktop = detected;
            return detected;
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException)
        {
            // Sin /info solo vale la plataforma de CodeNetix; no se guarda para volver a intentarlo.
            return hostIsWindowsOrMac;
        }
    }

    private static string? StringOf(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task WaitReadyAsync(string id, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < ReadyTimeout)
        {
            if (await IsReadyAsync(id, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        string? logs = null;
        try
        {
            logs = await docker.GetContainerLogsTailAsync(id, 20, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException)
        {
            // Sin registros: el mensaje principal basta.
        }

        throw new SandboxCreationException(
            $"el relevo del gateway '{ContainerName}' no ha arrancado en {ReadyTimeout.TotalSeconds:0} s"
            + (string.IsNullOrWhiteSpace(logs) ? string.Empty : $": {string.Join(" | ", logs.Split('\n'))}"));
    }

    private async Task<bool> IsReadyAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var execId = await docker.CreateExecAsync(
                id,
                new JsonObject
                {
                    ["AttachStdout"] = false,
                    ["AttachStderr"] = false,
                    ["Tty"] = false,
                    ["User"] = SandboxManager.SandboxUser,
                    ["Cmd"] = new JsonArray("test", "-f", ReadyFile),
                },
                cancellationToken).ConfigureAwait(false);
            using var response = await docker.StartExecAsync(execId, cancellationToken).ConfigureAwait(false);
            _ = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var (running, exitCode) = await docker.InspectExecAsync(execId, cancellationToken).ConfigureAwait(false);
            return !running && exitCode == 0;
        }
        catch (DockerApiException)
        {
            // Aún arrancando (o ya caído): se reintenta hasta el plazo.
            return false;
        }
    }

    private async Task RemoveQuietlyAsync(string id)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await docker.RemoveContainerAsync(id, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (SandboxSession.IsNonFatal(ex))
        {
            LogRemoveFailed(id, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Relevo del gateway (Docker Desktop) en marcha: reenvía los puertos {LlmPort} y {ProxyPort} a host.docker.internal.")]
    private partial void LogStarted(int llmPort, int proxyPort);

    [LoggerMessage(Level = LogLevel.Information, Message = "El relevo del gateway no coincide con la configuración actual o está parado: se recrea.")]
    private partial void LogRecreating();

    [LoggerMessage(Level = LogLevel.Warning, Message = "No se ha podido borrar el relevo del gateway '{Id}': {Reason}.")]
    private partial void LogRemoveFailed(string id, string reason);
}
