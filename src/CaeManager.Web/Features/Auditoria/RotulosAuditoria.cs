using CaeManager.Web.Features.Auditoria.Recursos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Auditoria;

/// <summary>
/// Rótulos que lee la persona para el tipo de entidad y la acción de un registro de auditoría. Los usan la pantalla de
/// Auditoría y su exportación a Excel, para que la copia que sale de la aplicación diga lo mismo que la pantalla.
/// Salen de <see cref="TextosAuditoria"/> (es-ES y ca-ES) con las claves <c>Entidad_{tipo}</c> y <c>Accion_{acción}</c>.
/// Un valor sin texto (el interceptor registra el nombre de CUALQUIER entidad del dominio) se rotula con un texto
/// genérico y nunca con el identificador interno. El Excel, que es la copia de auditoría del Administrador, conserva
/// además el tipo tal como está guardado y el identificador del registro en columnas técnicas propias.
/// </summary>
public static class RotulosAuditoria
{
    public static string Entidad(IStringLocalizer<TextosAuditoria> textos, string entidadTipo) =>
        TextoOGenerico(textos, "Entidad_", entidadTipo, "EntidadOtra");

    public static string Accion(IStringLocalizer<TextosAuditoria> textos, string accion) =>
        TextoOGenerico(textos, "Accion_", accion, "AccionOtra");

    private static string TextoOGenerico(IStringLocalizer<TextosAuditoria> textos, string prefijo, string valor, string claveGenerica)
    {
        var texto = textos[prefijo + valor];
        return texto.ResourceNotFound ? textos[claveGenerica].Value : texto.Value;
    }
}
