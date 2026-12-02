using CodeNetix.Agents;
using CodeNetix.GitHub;
using CodeNetix.Host.Secrets;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Configuration;

/// <summary>
/// Claves desde el Panel (historia 8.1), solo en <c>serve</c> (<c>action</c> sigue usando únicamente los <i>secrets</i>
/// del workflow):
/// <list type="bullet">
/// <item>almacén cifrado, validador y servicio;</item>
/// <item>las claves guardadas rellenan los huecos de <see cref="InstanceOptions"/> y <see cref="GitHubOptions"/> (el
/// entorno y el YAML tienen prioridad);</item>
/// <item><c>IOptions&lt;T&gt;</c> de esas opciones y de <see cref="AgentsOptions"/> leen el valor vigente del monitor, para
/// aplicar una clave nueva sin reiniciar;</item>
/// <item>el redactor conoce las claves guardadas desde el arranque.</item>
/// </list>
/// </summary>
internal static class PanelSecretsComposition
{
    public static void AddPanelSecrets(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;

        services.AddSingleton<PanelSecretStore>();
        services.AddSingleton<SecretValidator>();
        services.AddSingleton<PanelSecretsService>();

        services.AddOptions<InstanceOptions>()
            .PostConfigure<PanelSecretStore, IConfiguration>((instance, store, configuration) =>
                PanelSecretCatalog.Apply(instance, store.Current, configuration));
        // Precedencia de la credencial de GitHub (historia 9.1): CODENETIX__GitHub__Token/YAML > app conectada > token del
        // Panel > GH_TOKEN/GITHUB_TOKEN del equipo.
        services.AddOptions<GitHubOptions>()
            .PostConfigure<PanelSecretStore, IConfiguration>((gitHub, store, configuration) =>
            {
                gitHub.UseApp(null);
                if (PanelSecretCatalog.IsSetByConfiguration(configuration, PanelSecretId.GitHubToken))
                {
                    return;
                }

                var panel = store.Current;
                if (panel.GitHubApp is { } app)
                {
                    gitHub.Token = null;
                    gitHub.UseApp(app.Credentials);
                    return;
                }

                if ((panel.Get(PanelSecretId.GitHubToken) ?? PanelSecretCatalog.StandardValue(configuration, PanelSecretId.GitHubToken)?.Value) is { } token)
                {
                    gitHub.Token = token;
                }
            });

        // Registros cerrados: ganan al IOptions<> genérico de Microsoft.Extensions.Options.
        services.AddSingleton<IOptions<InstanceOptions>>(sp => new LiveOptions<InstanceOptions>(sp.GetRequiredService<IOptionsMonitor<InstanceOptions>>()));
        services.AddSingleton<IOptions<GitHubOptions>>(sp => new LiveOptions<GitHubOptions>(sp.GetRequiredService<IOptionsMonitor<GitHubOptions>>()));
        services.AddSingleton<IOptions<AgentsOptions>>(sp => new LiveOptions<AgentsOptions>(sp.GetRequiredService<IOptionsMonitor<AgentsOptions>>()));

        // Sustituye al de la composición común (el último registro gana): mismo redactor, más las claves guardadas.
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var redactor = new SecretRedactor(configuration);
            redactor.AddSecrets(sp.GetRequiredService<PanelSecretStore>().Current.Values);

            // Variables estándar del equipo con formato válido (historia 9.1): desde el arranque.
            redactor.AddSecrets(PanelSecretCatalog.All
                .Select(id => PanelSecretCatalog.StandardValue(configuration, id)?.Value)
                .OfType<string>());
            return redactor;
        });

        services.AddSingleton<GitHubConnectionService>();
    }
}
