using CaeManager.Application.Common;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries;

public sealed class ObtenerProcedenciaAdjuntoQueryHandler(
    IComunicacionesQueryContext contexto, IAlcanceDatosService alcance, ICurrentUserService usuario,
    IPoliticaNotaInterna politica, ITenantActual tenant, TimeProvider reloj)
    : IRequestHandler<ObtenerProcedenciaAdjuntoQuery, ProcedenciaAdjuntoDto?>
{
    public async Task<ProcedenciaAdjuntoDto?> Handle(ObtenerProcedenciaAdjuntoQuery request, CancellationToken ct)
    {
        if (tenant.TenantId is not { } propietario || propietario == Guid.Empty || propietario != request.TenantPropietarioId
            || request.EmpresaId == Guid.Empty || request.Referencia is not { } origen
            || origen.ConversacionId == Guid.Empty || origen.AdjuntoId == Guid.Empty || origen.Version == Guid.Empty
            || !await politica.PuedeLeerAsync(ct))
            return null;

        // Solo una conversación ya anclada a la Empresa. El destino de reparto no acredita la procedencia.
        var fila = await (
            from a in contexto.AdjuntosMensaje
            join m in contexto.Mensajes on a.MensajeId equals m.Id
            join c in RepartoAdjuntos.Anclas(contexto) on m.ConversacionId equals c.Id
            where a.TenantId == propietario && m.TenantId == propietario && c.TenantId == propietario
                && c.Id == origen.ConversacionId && c.EmpresaId == request.EmpresaId
                && m.Direccion == DireccionMensaje.Entrante && m.Canal == CanalConversacion.Correo
                && a.Id == origen.AdjuntoId && a.Version == origen.Version && !a.IsInline
                && a.EstadoReparto == EstadoRepartoAdjunto.Pendiente && a.DocumentoId == null
                && a.DestinoTrabajadorId == null && a.DestinoEmpresaId == null && a.TipoDocumentoPropuestoId == null
                && a.TamanoBytes > 0 && a.FechaIngestaUtc != null
            select new
            {
                c.ClienteEmpresarialId,
                c.EmpresaId,
                c.ConexionIntegracionId,
                a.MensajeId,
                a.FechaIngestaUtc,
                a.NombreArchivo,
                a.TipoContenido
            }).SingleOrDefaultAsync(ct);

        if (fila is null || !await AccesoATriage.AdjuntoAlcanzableAsync(
                alcance, usuario, fila.ClienteEmpresarialId, fila.EmpresaId, fila.ConexionIntegracionId, ct)
            || fila.FechaIngestaUtc is not { Kind: DateTimeKind.Utc } fecha || fecha > reloj.GetUtcNow().UtcDateTime
            || !fila.TipoContenido.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
            || !fila.NombreArchivo.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || tenant.TenantId != propietario)
            return null;

        return new(origen, fila.MensajeId, fecha);
    }
}
