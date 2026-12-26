using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Deteccion;

/// <summary>
/// Cuándo no corresponde leer un Documento de Empresa en busca de altas y bajas de Trabajadores. Lo pregunta el análisis antes
/// de abrir el archivo y también quien vuelve a pedirlo, para no aceptar una petición que el análisis descartaría sin avisar.
/// La instrucción de tratamiento con IA del Tenant propietario la comprueba cada uno aparte.
/// </summary>
internal static class CondicionesDeteccionTrabajadores
{
    /// <returns>El motivo, o <c>null</c> si se puede leer.</returns>
    public static async Task<string?> MotivoParaNoLeerAsync(
        Documento documento, IReadOnlyList<Guid> clientesVinculados, ITiposDocumentoQueryContext tiposDocumento,
        ITrabajadoresQueryContext trabajadores, CancellationToken cancellationToken)
    {
        if (!await tiposDocumento.TiposDocumento.AnyAsync(
                t => t.Id == documento.TipoDocumentoId && t.LecturaIaActiva && t.DeteccionTrabajadoresActiva, cancellationToken))
            return "El Tipo de Documento no existe o no tiene activa la lectura con IA o la detección de Trabajadores con IA.";

        if (clientesVinculados.Count > 0)
        {
            var desactivados = await tiposDocumento.ConfiguracionesIaDocumentoCliente
                .Where(c => c.TipoDocumentoId == documento.TipoDocumentoId && !c.Activa && clientesVinculados.Contains(c.ClienteId))
                .Select(c => c.ClienteId)
                .ToListAsync(cancellationToken);
            if (clientesVinculados.All(desactivados.Contains))
                return "Todos los Clientes empresariales vinculados tienen desactivada la lectura con IA de este Tipo de Documento.";
        }

        return await trabajadores.DeteccionesTrabajador.AnyAsync(d => d.DocumentoId == documento.Id && !d.Resuelta, cancellationToken)
            ? "El Documento ya tenía una detección de personal por resolver: no se leyó de nuevo."
            : null;
    }
}
