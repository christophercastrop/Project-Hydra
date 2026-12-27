using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CaeManager.Web.Components.Layout;

/// <summary>
/// Guarda un valor del estado persistido comprimido, como texto en base64: una lista de Empresas repite en cada una los mismos
/// nombres de propiedad, y así ocupa una fracción. Solo para el estado que va y vuelve cifrado y firmado con Data Protection: lo
/// que se descomprime lo escribió este servidor.
/// </summary>
public sealed class JsonComprimido<T> : JsonConverter<T>
{
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var brotli = new BrotliStream(new MemoryStream(reader.GetBytesFromBase64()), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<T>(brotli, options);
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        using var comprimido = new MemoryStream();
        using (var brotli = new BrotliStream(comprimido, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(brotli, value, options);
        writer.WriteBase64StringValue(comprimido.ToArray());
    }
}
