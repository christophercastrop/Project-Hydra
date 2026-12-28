using CaeManager.Domain.Common;

namespace CaeManager.Application.Integraciones;

/// <summary>
/// La única dirección a la que sale una respuesta de correo. La decide quien llama, es la que enseña la pantalla y la que queda
/// en el registro de salidas; el cliente de Graph la comprueba contra el mensaje y no envía si no puede cumplirla.
/// </summary>
/// <param name="OtraDireccionVista">
/// Quien envía ya sabe que el correo pide la respuesta en otra dirección (Reply-To) y ha elegido esta. Sin ello, un correo que la
/// pide no se responde: se devuelve <see cref="DireccionesDeRespuesta.PideOtraDireccion"/>.
/// </param>
public sealed record DestinoRespuesta(string Direccion, bool OtraDireccionVista = false);

/// <summary>Quién escribió un correo y las direcciones en las que pide que se le responda (Reply-To).</summary>
/// <param name="ResponderA">
/// Una por entrada del Reply-To, también las que llegan sin dirección (<see cref="SinLeer"/>): descartarlas haría pasar el correo por
/// uno que no pide nada, y Graph podría responder a otro sitio sin que nadie lo supiera.
/// </param>
public sealed record DireccionesDeRespuesta(string Remitente, IReadOnlyList<string> ResponderA)
{
    /// <summary>Entrada del Reply-To de la que no se ha podido leer la dirección.</summary>
    public const string SinLeer = "";

    public static readonly Error PideOtraDireccion = Error.Crear(
        "Integraciones.Microsoft365.PideOtraDireccion",
        "Este correo pide la respuesta en una dirección distinta de la de quien lo envió. No ha salido nada: confirma a quién se responde.");

    public static readonly Error DestinatarioAjeno = Error.Crear(
        "Integraciones.Microsoft365.DestinatarioAjeno",
        "La dirección elegida no es la de quien envió el correo ni la que pide para responder. No ha salido nada.");

    /// <summary>Las del Reply-To que no son la de quien escribió, sin repetir ni contar las que no se han podido leer.</summary>
    public IReadOnlyList<string> Otras =>
        ResponderA.Select(d => d.Trim()).Where(d => d.Length > 0 && !Misma(d, Remitente)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Por qué no se puede responder a <paramref name="destino"/>; <c>null</c> si se puede.</summary>
    public Error? Comprobar(DestinoRespuesta destino)
    {
        if (Misma(destino.Direccion, Remitente))
            return !SonSolo(Remitente) && !destino.OtraDireccionVista ? PideOtraDireccion : null;
        if (!Otras.Any(d => Misma(d, destino.Direccion)))
            return DestinatarioAjeno;
        return destino.OtraDireccionVista ? null : PideOtraDireccion;
    }

    /// <summary>Una respuesta normal de Graph iría a <paramref name="direccion"/> y a ninguna más: al Reply-To si lo hay y, si no, al remitente.</summary>
    public bool SonSolo(string direccion) =>
        ResponderA.Count == 0 ? Misma(Remitente, direccion) : ResponderA.All(d => Misma(d, direccion));

    public static bool Misma(string a, string b) => a.Trim().Equals(b.Trim(), StringComparison.OrdinalIgnoreCase);
}
