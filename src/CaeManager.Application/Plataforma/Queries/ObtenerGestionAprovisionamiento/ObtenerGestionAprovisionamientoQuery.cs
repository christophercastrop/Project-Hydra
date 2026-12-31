using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Plataforma;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Plataforma.Queries.ObtenerGestionAprovisionamiento;

public record CuentaBeneficiariaDto(Guid Id, string Nombre);
public record OpcionesConcesionDto(
    IReadOnlyList<CuentaBeneficiariaDto> Cuentas, IReadOnlyList<OrganizacionObjetivo> Organizaciones);
public record AprovisionamientoRevocableDto(
    Guid ConcesionId, Guid BeneficiarioId, bool EsPropia, string? Organizaciones, DateTime DesdeUtc, DateTime? HastaUtc,
    string? NombreBeneficiario = null);
public record GestionAprovisionamientoDto(
    OpcionesConcesionDto? Opciones, IReadOnlyList<AprovisionamientoRevocableDto> Revocables);

[AreaDelEncargo("Plataforma")]
public record ObtenerGestionAprovisionamientoQuery : IRequest<GestionAprovisionamientoDto?>
{
    public CapacidadPrivilegio Capacidad { get; init; } = CapacidadPrivilegio.Aprovisionamiento;
}

public class ObtenerGestionAprovisionamientoQueryHandler(
    IConcesionesAprovisionamientoQueryContext contexto,
    IActorAuditoria actorAuditoria,
    ICurrentUserService usuario,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesion,
    IAutorizacionAdminPlataforma autorizacion)
    : IRequestHandler<ObtenerGestionAprovisionamientoQuery, GestionAprovisionamientoDto?>
{
    public async Task<GestionAprovisionamientoDto?> Handle(
        ObtenerGestionAprovisionamientoQuery request, CancellationToken cancellationToken)
    {
        if (!ConcesionesEnPantalla.Admiten(request.Capacidad)) return null;
        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.ActorRealUsuarioId is not { } id || id == Guid.Empty
            || actor.UsuarioSimuladoId is not null || actor.Via != TipoViaAcceso.Normal
            || await sesion.RevalidarAsync(cancellationToken) is not null
            || await usuario.ObtenerUsuarioActualIdAsync() != id
            || await usuario.ObtenerTenantOrigenIdAsync() is not { } origen || origen == Guid.Empty
            || tenantActual.TenantId != origen
            || await usuario.ObtenerRolEfectivoAsync() is not { } rol
            || !AutorizacionEscrituraBehavior<object, object>.RolesConEscritura.Contains(rol)
            || !await usuario.TieneDobleFactorActivoAsync())
            return null;

        OpcionesConcesionDto? opciones = null;
        if (await autorizacion.PuedeGlobalmenteAsync(id, cancellationToken))
        {
            var cuentas = await contexto.BeneficiariasDeAprovisionamiento(origen)
                .Where(c => c.Id != id)
                .OrderBy(c => c.Nombre)
                .Select(c => new CuentaBeneficiariaDto(c.Id, c.Nombre))
                .ToListAsync(cancellationToken);
            var organizaciones = await contexto.OrganizacionesObjetivo
                .Where(o => o.Id != origen)
                .OrderBy(o => o.Nombre)
                .ToListAsync(cancellationToken);
            opciones = new(cuentas, organizaciones);
        }

        // Revocar solo exige figurar como concedente o beneficiario. Se cierra la concesión entera.
        var ahora = DateTime.UtcNow;
        var filas = await contexto.ConcesionesPrivilegio
            .Where(c => (c.UsuarioPlataformaId == id || c.ConcedidaPorUsuarioId == id)
                && c.Capacidad == request.Capacidad
                && c.Estado == EstadoConcesionPrivilegio.Vigente
                && c.VigenciaDesde <= ahora && (c.VigenciaHasta == null || ahora < c.VigenciaHasta))
            .OrderByDescending(c => c.VigenciaDesde).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.UsuarioPlataformaId, c.VigenciaDesde, c.VigenciaHasta })
            .ToListAsync(cancellationToken);

        // La cuenta puede haber dejado de ser apta después de recibir la concesión.
        Dictionary<Guid, string> beneficiarios = opciones is null || filas.Count == 0 ? []
            : await contexto.NombresDeBeneficiariosAsync(origen,
                filas.Select(f => f.UsuarioPlataformaId).Distinct().ToArray(), cancellationToken);

        // La RLS solo permite al beneficiario leer las filas hijas. Su ausencia no impide revocar.
        var propias = filas.Where(f => f.UsuarioPlataformaId == id).Select(f => f.Id).ToArray();
        List<ObjetivoDeConcesion> objetivos = propias.Length == 0 ? [] : await contexto.ObjetivosDeConcesion
            .Where(o => propias.Contains(o.ConcesionId)).OrderBy(o => o.Nombre)
            .ToListAsync(cancellationToken);
        var nombres = objetivos.GroupBy(o => o.ConcesionId)
            .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(o => o.Nombre)));
        var revocables = filas.Select(f => new AprovisionamientoRevocableDto(f.Id,
            f.UsuarioPlataformaId, f.UsuarioPlataformaId == id, nombres.GetValueOrDefault(f.Id),
            f.VigenciaDesde, f.VigenciaHasta, beneficiarios.GetValueOrDefault(f.UsuarioPlataformaId))).ToList();
        return new(opciones, revocables);
    }
}
