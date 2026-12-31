using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Cumplimiento.Subencargados;

namespace CaeManager.Application.Cumplimiento.Subencargados;

public sealed record SubencargadoDto(
    Guid Id, string Nombre, string Finalidad, string UbicacionYTransferencia, bool AdmiteExclusionPorTenant,
    EstadoSubencargado Estado, DateTime? FechaMinimaActivacionUtc, Guid Version, Guid? TenantPropietarioId, bool Objetado);

public interface ICatalogoSubencargados
{
    Task<Result<IReadOnlyList<SubencargadoDto>>> ListarAsync(
        bool plataforma, Guid? tenantPropietarioVistoId, CancellationToken cancellationToken = default);
}

/// <summary>Lectura de solo consulta. El Tenant visto protege contra cambios de contexto,
/// nunca determina la autoridad ni el filtro de las objeciones.</summary>
public sealed class CatalogoSubencargados(
    PuertaAccesoDatos puerta,
    ICurrentUserService usuarioActual,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    ICoordenadaSesionPrivilegiada coordenada,
    IAdministradorDelTenantPropietario administradorEnBase,
    IAutorizacionAdminPlataforma autorizacion,
    ITenantsQueryContext tenants,
    ISubencargadoRepository repositorio)
    : ICatalogoSubencargados
{
    public Task<Result<IReadOnlyList<SubencargadoDto>>> ListarAsync(
        bool plataforma, Guid? tenantPropietarioVistoId, CancellationToken cancellationToken = default) =>
        puerta.EjecutarAsync(() => LeerAsync(plataforma, tenantPropietarioVistoId, cancellationToken), cancellationToken);

    private async Task<Result<IReadOnlyList<SubencargadoDto>>> LeerAsync(
        bool plataforma, Guid? tenantPropietarioVistoId, CancellationToken cancellationToken)
    {
        // Una sesión caducada puede seguir seleccionada en el circuito aunque ObtenerAsync ya devuelva null.
        if (coordenada.HaySeleccionada)
            return Result.Fallo<IReadOnlyList<SubencargadoDto>>(plataforma
                ? ErroresSubencargado.SoloActorDePlataforma
                : ErroresSubencargado.SoloAdministradorDelTenantPropietario);

        Guid? tenantId = null;
        IReadOnlySet<Guid>? objetados = null;
        if (plataforma)
        {
            var actor = await AutorizacionSubencargados.ActorDePlataformaAsync(
                usuarioActual, sesionPrivilegiada, autorizacion, cancellationToken);
            if (actor.EsFallido)
                return Result.Fallo<IReadOnlyList<SubencargadoDto>>(actor.Error);
        }
        else
        {
            var administrador = await AutorizacionSubencargados.AdministradorDelTenantPropietarioAsync(
                usuarioActual, tenantActual, sesionPrivilegiada, autorizacion, tenants, administradorEnBase, cancellationToken);
            if (administrador.EsFallido)
                return Result.Fallo<IReadOnlyList<SubencargadoDto>>(administrador.Error);
            tenantId = administrador.Valor.TenantId;
            if (tenantId != tenantPropietarioVistoId)
                return Result.Fallo<IReadOnlyList<SubencargadoDto>>(ErroresSubencargado.SoloAdministradorDelTenantPropietario);
            objetados = await repositorio.ObjetadosAsync(tenantId.Value, cancellationToken);
        }

        var catalogo = await repositorio.ListarAsync(plataforma, cancellationToken);
        return Result.Exito<IReadOnlyList<SubencargadoDto>>(catalogo.Select(s => new SubencargadoDto(
            s.Id, s.Nombre, s.Finalidad, s.UbicacionYTransferencia, s.AdmiteExclusionPorTenant,
            s.Estado, plataforma ? s.FechaMinimaActivacionUtc : null,
            s.Version, tenantId, objetados?.Contains(s.Id) == true)).ToList());
    }
}
