using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace CaeManager.Web.Documentos;

/// <summary>
/// Vales de la vista previa de la Subida múltiple: qué PDF temporal enseña cada fila abierta y a quién. El PDF todavía no es un
/// Documento, así que no hay Id que autorizar: lo que se pide es un vale al azar, de un solo archivo y de la persona que lo subió.
///
/// <para>
/// <b>Qué protege.</b> La ruta nunca recibe una clave de almacenamiento ni una ruta de disco, y un vale ajeno, caducado o
/// inventado da la misma respuesta. El vale vive lo que la fila abierta: la pantalla lo retira al cerrarla, al confirmar o
/// descartar el archivo y al cerrarse.
/// </para>
///
/// <para>
/// <b>Es de este proceso</b>, como el circuito y sus temporales: si durante un relevo la petición llega al otro, la vista previa
/// queda en blanco y la fila se puede confirmar igual.
/// </para>
/// </summary>
public sealed class VistasPreviasSubidaMasiva
{
    private const int BytesDelVale = 32;

    private readonly ConcurrentDictionary<string, VistaPrevia> _vistas = new(StringComparer.Ordinal);

    private sealed record VistaPrevia(Guid UsuarioId, AlmacenTemporalSubidaMasiva Almacen, ArchivoTemporal Archivo);

    public string Publicar(Guid usuarioId, AlmacenTemporalSubidaMasiva almacen, ArchivoTemporal archivo)
    {
        var vale = Convert.ToHexString(RandomNumberGenerator.GetBytes(BytesDelVale));
        _vistas[vale] = new VistaPrevia(usuarioId, almacen, archivo);
        return vale;
    }

    public void Retirar(string vale) => _vistas.TryRemove(vale, out _);

    /// <summary>El PDF del vale, que cierra quien llama; nulo si el vale no existe, es de otra persona o su archivo ya se borró.</summary>
    public Stream? Abrir(string vale, Guid usuarioId)
    {
        if (!_vistas.TryGetValue(vale, out var vista) || vista.UsuarioId != usuarioId)
            return null;

        try
        {
            return vista.Almacen.AbrirLectura(vista.Archivo);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or FileNotFoundException or DirectoryNotFoundException)
        {
            // La pantalla se cerró o soltó el archivo entre las dos líneas.
            return null;
        }
    }
}
