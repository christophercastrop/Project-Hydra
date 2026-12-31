using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Exportacion;

namespace CaeManager.Application.Exportacion;

public sealed record EstadoExportacionCompletaDto(
    Guid Id, DateTime SolicitadaEnUtc, EstadoSolicitudExportacionCompleta Estado, DateTime? DescargableHastaUtc);

/// <summary>Estado de la última solicitud y del ZIP disponible, sin ubicación ni contraseña.</summary>
public interface IConsultaExportacionesCompletas
{
    Task<Result<IReadOnlyList<EstadoExportacionCompletaDto>>> ConsultarAsync(CancellationToken cancellationToken);
}

public sealed class ConsultaExportacionesCompletas(
    ICurrentUserService usuarioActual,
    ITenantActual tenantActual,
    IActorAuditoria actorAuditoria,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ITenantsQueryContext tenants,
    ISolicitudExportacionCompletaRepository repositorio,
    TimeProvider reloj,
    IGuardaSeleccionVigente seleccion,
    PuertaAccesoDatos puerta) : IConsultaExportacionesCompletas
{
    // Esta lectura directa comparte el DbContext del circuito con los comandos y las consultas de MediatR.
    public Task<Result<IReadOnlyList<EstadoExportacionCompletaDto>>> ConsultarAsync(CancellationToken cancellationToken) =>
        puerta.EjecutarAsync(() => ConsultarDentroDeLaPuertaAsync(cancellationToken), cancellationToken);

    private async Task<Result<IReadOnlyList<EstadoExportacionCompletaDto>>> ConsultarDentroDeLaPuertaAsync(CancellationToken cancellationToken)
    {
        var (error, _, tenantId) = await AutoridadExportacionCompleta.ComprobarAsync(
            usuarioActual, tenantActual, actorAuditoria, sesionPrivilegiada, administradorDelTenant, tenants, cancellationToken);
        if (error is not null || seleccion.Comprobar() is not null)
            return Result.Fallo<IReadOnlyList<EstadoExportacionCompletaDto>>(error ?? AutoridadExportacionCompleta.SoloAdministradorDelTenant);

        var solicitudes = await repositorio.ListarActualesAsync(cancellationToken);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        IReadOnlyList<EstadoExportacionCompletaDto> filas = solicitudes.Where(s => s.TenantId == tenantId)
            .Select(s => new EstadoExportacionCompletaDto(s.Id, s.SolicitadaEnUtc, s.Estado,
                s.EstaDisponibleParaDescarga(ahora) ? s.CaducaEnUtc : null)).ToList();
        return Result.Exito(filas);
    }
}
