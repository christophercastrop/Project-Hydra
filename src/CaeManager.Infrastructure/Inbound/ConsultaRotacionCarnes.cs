using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound;

public sealed class ConsultaRotacionCarnes(
    ICurrentUserService usuarioActual,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IAutorizacionAdminPlataforma autorizacion,
    PuertaAccesoDatos puerta,
    CaeManagerDbContext contexto,
    LlaveroCredencialAcceso llavero) : IConsultaRotacionCarnes
{
    public Task<EstadoRotacionCarnes?> ConsultarAsync(CancellationToken cancellationToken = default) =>
        puerta.EjecutarAsync<EstadoRotacionCarnes?>(async () =>
        {
            var actor = await AutorizacionRotacionCarnes.ComprobarAsync(
                usuarioActual, sesionPrivilegiada, autorizacion, cancellationToken);
            if (actor.EsFallido)
                return null;

            // La RLS vuelve a comprobar la concesión global. No proyectar ni el motivo ni el detalle en la pantalla.
            var fila = await contexto.RegistrosAuditoriaPlataforma.AsNoTracking()
                .Where(r => r.Accion == AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales
                    || r.Accion == AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales)
                .OrderByDescending(r => r.FechaUtc).ThenByDescending(r => r.Id)
                .Select(r => new { r.ActorUsuarioId, r.FechaUtc, r.Accion, r.Detalle })
                .FirstOrDefaultAsync(cancellationToken);
            var ultima = fila is null ? null : new RotacionCarnesAuditada(fila.ActorUsuarioId, fila.FechaUtc,
                fila.Accion == AccionAuditoriaPlataforma.RotacionEmergenciaClaveFirmaCredenciales, KidAuditado(fila.Detalle));
            try
            {
                var (activa, creadaUtc) = llavero.ConsultarActiva();
                return new EstadoRotacionCarnes(activa, creadaUtc, ultima);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidOperationException { InnerException: IOException or UnauthorizedAccessException })
            {
                // La fila autorizada sigue siendo útil para investigar la incidencia. No hay versión que confirmar.
                return new EstadoRotacionCarnes(null, null, ultima);
            }
        }, cancellationToken);

    private static string? KidAuditado(string? detalle)
    {
        const string prefijo = "kid nuevo ";
        if (detalle is null || !detalle.StartsWith(prefijo, StringComparison.Ordinal))
            return null;

        var fin = detalle.IndexOf(';');
        if (fin <= prefijo.Length)
            return null;
        var kid = detalle[prefijo.Length..fin];
        return FormatoTokenCredencial.EsKidValido(kid) ? kid : null;
    }
}
