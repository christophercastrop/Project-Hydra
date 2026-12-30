using System.Globalization;
using System.Resources;
using CaeManager.Application.Contactos;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Reclamaciones;

public static class IdiomaReclamacion
{
    private static readonly ResourceManager Recursos = new(
        "CaeManager.Application.Reclamaciones.Recursos.CorreoReclamacion", typeof(IdiomaReclamacion).Assembly);

    public static IdiomaPreferido DelGrupo(IEnumerable<DestinatarioAgendaDto> contactos)
    {
        var hayContactos = false;
        foreach (var contacto in contactos)
        {
            if (contacto.Idioma != IdiomaPreferido.Catalan) return IdiomaPreferido.Espanol;
            hayContactos = true;
        }
        return hayContactos ? IdiomaPreferido.Catalan : IdiomaPreferido.Espanol;
    }

    internal static CultureInfo Cultura(IdiomaPreferido idioma) =>
        CultureInfo.GetCultureInfo(idioma == IdiomaPreferido.Catalan ? "ca-ES" : "es-ES");

    internal static string Texto(IdiomaPreferido idioma, string clave) =>
        Recursos.GetString(clave, Cultura(idioma)) ?? throw new InvalidOperationException(clave);

    internal static string Cantidad(IdiomaPreferido idioma, int numero) =>
        string.Format(Cultura(idioma), Texto(idioma, numero == 1 ? "Uno" : "Varios"), numero);
}
