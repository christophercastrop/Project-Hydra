using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Tenants;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerPrimerAccesoTec;

/// <summary>Lo que necesita la ventana del primer acceso: la versión del texto que se enseña y quién autorizaría.</summary>
public sealed record PrimerAccesoTecDto(string VersionTexto, EmpresaAutorizanteTec? Autorizante)
{
    public IReadOnlyList<EmpresaAutorizanteTec> OpcionesAutorizantes { get; init; } = [];
}

/// <summary>
/// Si a quien entra hay que ofrecerle la autorización única en la ventana del primer acceso, o null si no: está apagada, no es
/// quien puede responder por su organización (<see cref="AutoridadAutorizacionUnica"/>), su organización no está acreditada
/// como Empresa contratista, no tiene ninguna Empresa propia identificada, o ya respondió a esta versión.
/// </summary>
/// <remarks>
/// <see cref="Tenant.EsParticipanteTec"/> solo decide a quién se le enseña, nunca qué puede hacer: la autoridad se comprueba aquí
/// y otra vez al guardar. Una organización que además es Cliente empresarial también la ve; un Operador CAE externo no la ve
/// por operar un Tenant ajeno. Hueco conocido para producción: las marcas anteriores a la acreditación por CIF cuentan igual.
/// </remarks>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerPrimerAccesoTecQuery : IRequest<PrimerAccesoTecDto?>;

public class ObtenerPrimerAccesoTecQueryHandler(
    IConsentimientoLecturaQueryContext contexto,
    ITenantsQueryContext tenants,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    DisponibilidadAutorizacionUnica? publicacion = null)
    : IRequestHandler<ObtenerPrimerAccesoTecQuery, PrimerAccesoTecDto?>
{
    public async Task<PrimerAccesoTecDto?> Handle(ObtenerPrimerAccesoTecQuery request, CancellationToken cancellationToken)
    {
        // Lo primero y sin tocar la base: esta consulta corre en cada navegación de cualquier cuenta.
        if (publicacion?.Disponible != true)
            return null;

        var autoridad = await AutoridadAutorizacionUnica.ComprobarAsync(autorizacionInbound, sesionPrivilegiada, actorAuditoria,
            currentUserService, tenantActual, administradorDelTenant, cancellationToken);
        if (autoridad.EsFallido || tenantActual.TenantId is not { } tenantId)
            return null;

        var estado = await tenants.Tenants
            .Where(t => t.Id == tenantId && t.EsParticipanteTec)
            .Select(t => new { t.Estado, t.EstadoComercial })
            .SingleOrDefaultAsync(cancellationToken);
        // Suspendido, o con las escrituras bloqueadas por el estado comercial, los dos Commands se rechazarían siempre: no se ofrece lo que no se puede guardar.
        if (estado is null || BloqueoEscrituraPorEstadoTenant.ErrorDe(estado.Estado, estado.EstadoComercial) is not null)
            return null;

        var version = TextoAutorizacionUnica.Vigente.Version;
        // Una autorización vigente de cualquier versión, o una respuesta a esta, aunque después se revocara.
        if (await contexto.ConsentimientosLecturaDocumental
                .AnyAsync(c => c.RevocadoEnUtc == null || c.VersionTexto == version, cancellationToken)
            || await contexto.ContinuacionesSinAutorizacion.AnyAsync(c => c.VersionTexto == version, cancellationToken))
            return null;

        var (unica, opciones) = await EmpresaAutorizanteTec.ConsultarAsync(contexto, cancellationToken);
        return unica is not null || opciones.Count > 0
            ? new PrimerAccesoTecDto(version, unica) { OpcionesAutorizantes = opciones }
            : null;
    }
}
