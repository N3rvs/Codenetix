using CodeNetix.Contracts;

namespace CodeNetix.Host.Configuration;

/// <summary>
/// Convierte los motivos técnicos de arranque en mensajes claros y sin jerga para el Panel (historia 10.7).
/// </summary>
internal static class InstanceHealthClassifier
{
    public static bool IsRunningInContainer() =>
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase)
        || File.Exists("/.dockerenv");

    public static InstanceHealthReason Classify(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);

        if (string.Equals(reason, InstanceOptionsValidator.MissingGitHubToken, StringComparison.Ordinal))
        {
            return new InstanceHealthReason(
                Code: "missing_github",
                Title: "Falta conectar GitHub",
                Action: "Conecta tu cuenta de GitHub en un clic.",
                ActionKind: "connect_github",
                TechnicalDetail: reason);
        }

        if (string.Equals(reason, InstanceOptionsValidator.MissingGitHubAppInstallation, StringComparison.Ordinal))
        {
            return new InstanceHealthReason(
                Code: "missing_github_repos",
                Title: "Falta elegir repositorios",
                Action: "Elige en qué repositorios puede trabajar CodeNetix.",
                ActionKind: "connect_github",
                TechnicalDetail: reason);
        }

        if (string.Equals(reason, InstanceOptionsValidator.MissingProviderApiKey, StringComparison.Ordinal))
        {
            return new InstanceHealthReason(
                Code: "missing_provider_key",
                Title: "Falta tu clave de IA",
                Action: "Elige un proveedor (Anthropic, OpenAI u Ollama) y pega tu clave.",
                ActionKind: "open_settings",
                TechnicalDetail: reason);
        }

        if (reason.StartsWith("Docker no responde", StringComparison.Ordinal))
        {
            if (IsRunningInContainer())
            {
                return new InstanceHealthReason(
                    Code: "docker_container_no_socket",
                    Title: "Falta el acceso a Docker",
                    Action: "Vuelve a arrancar con el comando del README.",
                    ActionKind: "docs",
                    TechnicalDetail: reason);
            }

            if (reason.Contains("503", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("starting", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("iniciando", StringComparison.OrdinalIgnoreCase))
            {
                return new InstanceHealthReason(
                    Code: "docker_starting",
                    Title: "Docker se está iniciando…",
                    Action: "Espera unos segundos, seguimos solos.",
                    ActionKind: "open_docker",
                    TechnicalDetail: reason);
            }

            return new InstanceHealthReason(
                Code: "docker_closed",
                Title: "Docker está cerrado",
                Action: "Abre Docker Desktop y espera a que diga «Engine running». Seguimos solos.",
                ActionKind: "open_docker",
                TechnicalDetail: reason);
        }

        if (reason.StartsWith("El motor Docker", StringComparison.Ordinal))
        {
            return new InstanceHealthReason(
                Code: "docker_unsupported",
                Title: "Docker necesita actualizarse",
                Action: "Actualiza Docker Desktop a la versión 24 o superior.",
                ActionKind: "open_docker",
                TechnicalDetail: reason);
        }

        if (reason.StartsWith("Falta la imagen ", StringComparison.Ordinal))
        {
            return new InstanceHealthReason(
                Code: "sandbox_image_missing",
                Title: "Falta la imagen de trabajo",
                Action: "Descarga la imagen de trabajo con el comando del README.",
                ActionKind: "docs",
                TechnicalDetail: reason);
        }

        if (reason.Contains("reiniciar", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("reconciliación", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("sigue en marcha", StringComparison.OrdinalIgnoreCase))
        {
            return new InstanceHealthReason(
                Code: "restart_required",
                Title: "Hace falta reiniciar CodeNetix",
                Action: "Reinicia CodeNetix para cerrar las ejecuciones anteriores.",
                ActionKind: "restart",
                TechnicalDetail: reason);
        }

        return new InstanceHealthReason(
            Code: "config_invalid",
            Title: "Hay un ajuste pendiente",
            Action: "Revisa el aviso en los detalles técnicos.",
            ActionKind: "docs",
            TechnicalDetail: reason);
    }
}
