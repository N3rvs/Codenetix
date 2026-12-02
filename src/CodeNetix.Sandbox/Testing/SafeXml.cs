using System.Xml;
using System.Xml.Linq;

namespace CodeNetix.Sandbox.Testing;

/// <summary>
/// Carga de informes XML que escribe el código del repositorio (dato no confiable): sin DTD
/// (<see cref="DtdProcessing.Prohibit"/>), sin resolver entidades externas y con un tamaño máximo.
/// </summary>
internal static class SafeXml
{
    /// <summary>Tamaño máximo de un informe (20 MB).</summary>
    public const int MaxDocumentBytes = 20 * 1024 * 1024;

    /// <summary>Carga <paramref name="xml"/>; lanza <see cref="FormatException"/> si no es un XML válido o seguro.</summary>
    public static XDocument Load(string xml, string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        if (xml.Length > MaxDocumentBytes)
        {
            throw new FormatException($"El informe {kind} supera {MaxDocumentBytes / (1024 * 1024)} MB.");
        }

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxDocumentBytes,
            };
            using var stringReader = new StringReader(xml.TrimStart('﻿'));
            using var xmlReader = XmlReader.Create(stringReader, settings);
            return XDocument.Load(xmlReader);
        }
        catch (XmlException ex)
        {
            throw new FormatException($"El archivo {kind} no es un XML válido: {ex.Message}", ex);
        }
    }
}
