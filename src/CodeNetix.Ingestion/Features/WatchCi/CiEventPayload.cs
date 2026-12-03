using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNetix.Ingestion.Features.WatchCi;

/// <summary>
/// Datos persistidos en <c>ing_events.payload_json</c> para un Evento <c>Source = GitHubActions</c> (historia 9.4).
/// Nunca contiene registros crudos, tokens ni secretos.
/// </summary>
internal sealed record CiEventPayload(
    string Repository,
    long WorkflowId,
    string Workflow,
    long WorkflowRunId,
    long RunNumber,
    string Branch,
    string HeadSha,
    string Event,
    string Conclusion,
    string RunUrl,
    DateTimeOffset FailedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeliveryId = null)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CiEventPayload? TryDeserialize(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<CiEventPayload>(payloadJson, Json);
            return parsed is not null
                && !string.IsNullOrWhiteSpace(parsed.Repository)
                && parsed.WorkflowId > 0
                && parsed.WorkflowRunId > 0
                && !string.IsNullOrWhiteSpace(parsed.HeadSha)
                    ? parsed
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
