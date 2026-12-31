using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Retencion;
using CaeManager.Application.Tenants;
using CaeManager.Application.TiposDocumento;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Configuracion;

public sealed record PlazoPorTipoDto(Guid Id, string Nombre, int? AniosPropios);
public sealed record PlazosConservacionDto(Guid TenantId, int AniosGenerales, IReadOnlyList<PlazoPorTipoDto> Tipos);

public sealed class LecturaPlazosConservacion(
    ISesionPrivilegiadaActual sesion,
    ITenantActual tenant,
    ICurrentUserService usuario,
    IAdministradorDelTenantPropietario administrador,
    ITenantsQueryContext tenants,
    IConfiguracionQueryContext configuracion,
    ITiposDocumentoQueryContext tipos)
{
    public async Task<PlazosConservacionDto?> LeerAsync(CancellationToken cancellationToken)
    {
        if (tenant.TenantId is not { } id || !await AutoridadPlazoRetencionDocumentos.PuedeFijarAsync(
                sesion, tenant, usuario, administrador, tenants, cancellationToken))
            return null;

        var general = await CriterioPurgaDocumentos.PlazoDelTenantAsync(configuracion.ParametrosSistema, id, cancellationToken);
        var filas = await tipos.TiposDocumento.Where(t => t.TenantId == id)
            .OrderBy(t => t.Nombre).ThenBy(t => t.Id)
            .Select(t => new PlazoPorTipoDto(t.Id, t.Nombre, t.AniosRetencionDocumentos))
            .ToListAsync(cancellationToken);
        return new PlazosConservacionDto(id, general, filas);
    }
}
