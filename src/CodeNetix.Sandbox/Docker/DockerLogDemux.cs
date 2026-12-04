using System.Buffers.Binary;
using System.Text;

namespace CodeNetix.Sandbox.Docker;

/// <summary>
/// Convierte la respuesta de <c>GET /containers/{id}/logs</c> en texto. Un contenedor sin TTY devuelve el flujo
/// multiplexado de Docker (tramas con cabecera de 8 bytes: <c>[tipo, 0, 0, 0, tamaño uint32 big-endian]</c>, tipo 1 stdout
/// y 2 stderr); uno con TTY devuelve texto plano, que se detecta porque no empieza con una cabecera válida.
/// </summary>
internal static class DockerLogDemux
{
    private const int HeaderLength = 8;

    /// <summary>Texto UTF-8 de las tramas de stdout y stderr, en orden y sin cabeceras. Una trama cortada se conserva hasta donde llega.</summary>
    public static string Demultiplex(ReadOnlySpan<byte> data)
    {
        if (!LooksMultiplexed(data))
        {
            return Encoding.UTF8.GetString(data);
        }

        using var output = new MemoryStream();
        var offset = 0;
        while (data.Length - offset >= HeaderLength && IsHeader(data[offset..]))
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
            offset += HeaderLength;
            var available = (int)Math.Min(size, (uint)(data.Length - offset));
            if (data[offset - HeaderLength] is 0 or 1 or 2)
            {
                output.Write(data.Slice(offset, available));
            }

            offset += available;
        }

        return Encoding.UTF8.GetString(output.GetBuffer().AsSpan(0, (int)output.Length));
    }

    /// <summary>Las últimas <paramref name="maxLines"/> líneas no vacías de los registros demultiplexados.</summary>
    public static string Tail(ReadOnlySpan<byte> data, int maxLines)
    {
        var lines = Demultiplex(data)
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.Join('\n', lines.Length <= maxLines ? lines : lines[^maxLines..]);
    }

    private static bool LooksMultiplexed(ReadOnlySpan<byte> data) => data.Length >= HeaderLength && IsHeader(data);

    private static bool IsHeader(ReadOnlySpan<byte> data) =>
        data[0] <= 3 && data[1] == 0 && data[2] == 0 && data[3] == 0;
}
