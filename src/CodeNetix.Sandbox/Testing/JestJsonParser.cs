using System.Text.Json;
using CodeNetix.Contracts;

namespace CodeNetix.Sandbox.Testing;

/// <summary>
/// Lector del informe JSON de Jest (<c>jest --json --outputFile=…</c>, historia 9.2): <c>testResults[].assertionResults[]</c>
/// con <c>fullName</c> (o <c>ancestorTitles</c> + <c>title</c>) y estado <c>passed</c>, <c>failed</c>, <c>pending</c>,
/// <c>skipped</c>, <c>todo</c> o <c>disabled</c>. Un archivo de test que no llega a ejecutarse (p. ej. error de sintaxis)
/// cuenta como un fallo con el nombre del archivo.
/// </summary>
internal static class JestJsonParser
{
    public static ParsedTestRun Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        if (json.Length > SafeXml.MaxDocumentBytes)
        {
            throw new FormatException($"El informe Jest supera {SafeXml.MaxDocumentBytes / (1024 * 1024)} MB.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.TrimStart('﻿'), new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException ex)
        {
            throw new FormatException($"El informe Jest no es un JSON válido: {ex.Message}", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("testResults", out var files)
                || files.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("El informe no es el JSON de Jest: falta 'testResults'.");
            }

            var results = new List<TestCaseResult>();
            var duration = TimeSpan.Zero;
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var testFile = RelativeFile(GetString(file, "name"));
                var fileFailures = 0;
                if (file.TryGetProperty("assertionResults", out var cases) && cases.ValueKind == JsonValueKind.Array)
                {
                    foreach (var assertion in cases.EnumerateArray())
                    {
                        if (assertion.ValueKind != JsonValueKind.Object || NameOf(assertion) is not { } title)
                        {
                            continue;
                        }

                        // El archivo forma parte de la clave: dos tests homónimos en archivos distintos no chocan.
                        var name = testFile is null ? title : $"{testFile} > {title}";

                        if (assertion.TryGetProperty("duration", out var ms) && ms.ValueKind == JsonValueKind.Number
                            && ms.TryGetDouble(out var millis) && millis is > 0 and < 86_400_000)
                        {
                            duration += TimeSpan.FromMilliseconds(millis);
                        }

                        var status = GetString(assertion, "status") ?? string.Empty;
                        if (status.Equals("passed", StringComparison.OrdinalIgnoreCase))
                        {
                            results.Add(new TestCaseResult(name, TestOutcomes.PassedOutcome));
                        }
                        else if (status.Equals("failed", StringComparison.OrdinalIgnoreCase))
                        {
                            fileFailures++;
                            var messages = assertion.TryGetProperty("failureMessages", out var list) && list.ValueKind == JsonValueKind.Array
                                ? string.Join('\n', list.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()))
                                : string.Empty;
                            results.Add(new TestCaseResult(
                                name,
                                TestOutcomes.FailedOutcome,
                                string.IsNullOrWhiteSpace(messages) ? "failed" : FirstLine(messages.Trim()),
                                string.IsNullOrWhiteSpace(messages) ? null : messages.Trim()));
                        }
                        else
                        {
                            results.Add(new TestCaseResult(name, TestOutcomes.SkippedOutcome));
                        }
                    }
                }

                // Archivo que falló sin ningún caso fallido (no compila, error al importar…): fallo con el nombre del archivo.
                if (fileFailures == 0
                    && string.Equals(GetString(file, "status"), "failed", StringComparison.OrdinalIgnoreCase)
                    && testFile is { Length: > 0 } fileName)
                {
                    var message = GetString(file, "message")?.Trim();
                    results.Add(new TestCaseResult(
                        fileName,
                        TestOutcomes.FailedOutcome,
                        string.IsNullOrEmpty(message) ? "el archivo de test no se pudo ejecutar" : FirstLine(message),
                        string.IsNullOrEmpty(message) ? null : message));
                }
            }

            return TestOutcomes.FromResults(results, duration);
        }
    }

    /// <summary>Ruta del archivo de test relativa a <c>/workspace</c> (Jest la da absoluta), o <c>null</c>.</summary>
    internal static string? RelativeFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Trim().Replace('\\', '/');
        const string Workspace = "/workspace/";
        return normalized.StartsWith(Workspace, StringComparison.Ordinal) ? normalized[Workspace.Length..] : normalized;
    }

    private static string? NameOf(JsonElement assertion)
    {
        if (GetString(assertion, "fullName") is { } fullName && !string.IsNullOrWhiteSpace(fullName))
        {
            return fullName.Trim();
        }

        var title = GetString(assertion, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var ancestors = assertion.TryGetProperty("ancestorTitles", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!.Trim()).Where(a => a.Length > 0)
            : [];
        return string.Join(' ', ancestors.Append(title.Trim()));
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string FirstLine(string text)
    {
        var newline = text.IndexOfAny(['\r', '\n']);
        return newline < 0 ? text : text[..newline].Trim();
    }
}
