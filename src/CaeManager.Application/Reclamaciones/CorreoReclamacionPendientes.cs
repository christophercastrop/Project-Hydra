using CaeManager.Domain.Common;
using System.Text;

namespace CaeManager.Application.Reclamaciones;

/// <summary>
/// La parte del correo de reclamación que pide lo que no vence: documentos que FALTAN o cuya vigencia está sin confirmar.
/// Es el mismo correo que el de vencimiento (misma apertura, misma tabla, mismo cierre) diciendo que el documento falta en
/// lugar de que vence; los dos constructores de cuerpo (Cliente empresarial y Empresa) la comparten para que no puedan
/// divergir. Sin pendientes no añade nada. Usa el idioma del grupo de agenda.
/// </summary>
internal static class CorreoReclamacionPendientes
{
    /// <summary>
    /// Añade al cuerpo el párrafo y la tabla de lo pendiente. <paramref name="conTrabajador"/> es la columna «Trabajador»: se
    /// oculta en un documento de Empresa, donde el propietario es la propia destinataria.
    /// </summary>
    public static void Anexar(StringBuilder builder, IReadOnlyList<DocumentoPendienteDto> pendientes, bool conTrabajador,
        IdiomaPreferido idioma = IdiomaPreferido.Espanol)
    {
        if (pendientes.Count == 0)
            return;

        string Texto(string clave) => IdiomaReclamacion.Texto(idioma, clave);
        var haySinConfirmar = pendientes.Any(p => p.Motivo == MotivoPendienteDeReclamacion.SinConfirmar);
        builder.Append("<p>").Append(Texto(haySinConfirmar ? "SinConfirmar" : "Faltan")).Append("</p>");

        builder.Append("<table style=\"border-collapse:collapse;width:100%\"><caption>").Append(IdiomaReclamacion.Cantidad(idioma, pendientes.Count)).Append("</caption><thead><tr>");
        if (conTrabajador)
            builder.Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Trabajador")).Append("</th>");
        builder.Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Documento")).Append("</th>")
            .Append("<th style=\"text-align:left;border-bottom:1px solid #ccc;padding:4px\">").Append(Texto("Situacion")).Append("</th>")
            .Append("</tr></thead><tbody>");

        foreach (var p in pendientes
                     .OrderBy(p => p.TrabajadorNombre, StringComparer.Ordinal)
                     .ThenBy(p => p.TipoDocumentoNombre, StringComparer.Ordinal)
                     .ThenBy(p => p.Clave, StringComparer.Ordinal))
        {
            builder.Append("<tr>");
            if (conTrabajador)
                builder.Append("<td style=\"padding:4px\">").Append(System.Net.WebUtility.HtmlEncode(p.TrabajadorNombre ?? string.Empty)).Append("</td>");
            builder.Append("<td style=\"padding:4px\">").Append(System.Net.WebUtility.HtmlEncode(p.TipoDocumentoNombre)).Append("</td>")
                .Append("<td style=\"padding:4px\">")
                .Append(p.Motivo == MotivoPendienteDeReclamacion.SinConfirmar ? Texto("Confirmar") : Texto("Falta"))
                .Append("</td></tr>");
        }

        builder.Append("</tbody></table>");
    }
}
