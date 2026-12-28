using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;

/// <summary>
/// Una asignación sin retirar, Pendiente de confirmar o Confirmada, de un Trabajador propio al contrato. <paramref name="Documento"/> es el
/// documento de identidad enmascarado con <see cref="DniParcialAptosHoy"/>; vacío si el Trabajador no lo tiene. <paramref name="EsNie"/>:
/// el documento empieza por X, Y o Z (la letra que el enmascarado ya no deja ver).
/// </summary>
public sealed record AsignacionContratoTecDto(
    Guid AsignacionId, Guid TrabajadorId, string Nombre, string Apellidos, string? Puesto, string Documento, bool EsNie, bool Confirmada);

/// <summary>
/// Un Trabajador propio del Tenant TEC que se puede elegir en «Asignar Trabajadores»; <paramref name="YaAsignado"/> si ya tiene una
/// asignación vigente al contrato. <paramref name="Documento"/>, enmascarado como en <see cref="AsignacionContratoTecDto"/>.
/// </summary>
public sealed record TrabajadorAsignableTecDto(
    Guid TrabajadorId, string Nombre, string Apellidos, string? Puesto, bool YaAsignado, string Documento = "");

/// <summary>
/// El contrato de acceso visto por el Tenant TEC, con sus asignaciones y los Trabajadores que puede asignar.
/// <paramref name="Estado"/> es el de <see cref="ObtenerQuienLeeQueryHandler.EstadoMostrado"/> (un Activo con cierre real
/// llega como Finalizado). <paramref name="PuedeAsignar"/> es la autoridad de los Commands de asignar
/// (<see cref="AutoridadDecisionTenantTec"/>: cuenta Administrador del propio Tenant TEC, sin Sesión Privilegiada ni
/// impersonación). Quien lee con rol Administrador pero sin esa cuenta (el Administrador de un Operador CAE externo) ve el
/// detalle y no puede asignar: la pantalla no le ofrece la acción.
/// </summary>
public sealed record AsignacionesContratoTecDto(
    Guid ContratoAccesoId,
    Guid CentroId,
    string? CentroNombre,
    string? NombreTce,
    string? EmpresaPropia,
    string Estado,
    DateOnly FechaInicio,
    DateOnly? FechaFin,
    IReadOnlyList<AsignacionContratoTecDto> Asignaciones,
    IReadOnlyList<TrabajadorAsignableTecDto> Trabajadores,
    bool PuedeAsignar);

/// <summary>
/// Detalle de un contrato de acceso del Tenant TEC para asignarle Trabajadores (maqueta «Acceso a Centros · confirmar, asignar y
/// emitir», tableros 2.1 y 2.2). Null si quien mira no puede verlo o el contrato no es uno vinculado con su Tenant: la misma
/// respuesta para «no existe» y «no es tuyo».
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerAsignacionesContratoTecQuery(Guid ContratoAccesoId) : IRequest<AsignacionesContratoTecDto?>;

public sealed record AsignacionSinContratoVisibleTecDto(
    Guid TenantTceId, Guid AsignacionId, string Trabajador, bool Confirmada, DateTime AsignadaEnUtc);

/// <summary>Asignaciones propias que el Tenant TEC puede retirar aunque ya no pueda abrir la ficha del contrato.</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerAsignacionesSinContratoVisibleTecQuery : IRequest<IReadOnlyList<AsignacionSinContratoVisibleTecDto>>;

/// <summary>
/// Mismo criterio de lectura que <see cref="ObtenerQuienLeeQueryHandler"/>: la capacidad ParticipanteTec y el rol
/// Administrador, antes de leer nada. Sin recorte por cartera: solo lee el Administrador, cuyo alcance de datos es el Tenant
/// entero (como el resto de AutorizacionesLectura); si la lectura se abre a otro rol, hay que recortar por
/// IAlcanceDatosService. El contrato sale de <see cref="ILectorContratosVinculadosTec"/> (vinculado con el Tenant TEC del
/// contexto) y nunca puede ser del propio Tenant. Las asignaciones y los Trabajadores son filas del Tenant activo (filtro de
/// Tenant y RLS), con el Tenant comprobado además aquí, como en <c>AsignarTrabajadorContratoAccesoCommandHandler</c>.
/// Una asignación Rechazada no ocupa el hueco (el mismo criterio que el índice de una vigente por contrato y Trabajador) y aquí
/// no se lista. La consulta de asignaciones sin contrato visible exige además la autoridad de retirada
/// antes de consultar los contratos o los Trabajadores.
/// </summary>
public class ObtenerAsignacionesContratoTecQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    IConsentimientoLecturaQueryContext consentimientoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext)
    : IRequestHandler<ObtenerAsignacionesContratoTecQuery, AsignacionesContratoTecDto?>,
      IRequestHandler<ObtenerAsignacionesSinContratoVisibleTecQuery, IReadOnlyList<AsignacionSinContratoVisibleTecDto>>
{
    async Task<IReadOnlyList<AsignacionSinContratoVisibleTecDto>>
        IRequestHandler<ObtenerAsignacionesSinContratoVisibleTecQuery, IReadOnlyList<AsignacionSinContratoVisibleTecDto>>.Handle(
            ObtenerAsignacionesSinContratoVisibleTecQuery request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual,
            administradorDelTenant, cancellationToken);
        if (!autoridad.EsExitoso || tenantActual.TenantId is not { } tenantPropio)
            return [];

        // Solo se usa la lista de la ficha para excluir contratos visibles, incluso con Participación futura.
        // Todos los datos de las filas proceden del Tenant TEC.
        var visibles = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .Select(c => c.ContratoAccesoId).ToArray();
        var asignaciones = await consentimientoContext.AsignacionesTrabajadorContratoAcceso
            .Where(a => a.TenantId == tenantPropio && a.TenantTceId != tenantPropio && a.RetiradaEnUtc == null
                        && !visibles.Contains(a.ContratoAccesoId)
                        && (a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
                            || a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada))
            .Select(a => new { a.TenantTceId, a.Id, a.TrabajadorId, a.Estado, a.AsignadaEnUtc })
            .ToListAsync(cancellationToken);
        if (asignaciones.Count == 0)
            return [];

        var ids = asignaciones.Select(a => a.TrabajadorId).Distinct().ToArray();
        var trabajadores = await trabajadoresContext.Trabajadores
            .Where(t => t.TenantId == tenantPropio && ids.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => new { t.Id, t.Nombre, t.Apellidos })
            .ToListAsync(cancellationToken);
        return asignaciones.Join(trabajadores, a => a.TrabajadorId, t => t.Id,
                (a, t) => new AsignacionSinContratoVisibleTecDto(a.TenantTceId, a.Id,
                    $"{t.Nombre} {t.Apellidos}".Trim(), a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada, a.AsignadaEnUtc))
            .OrderBy(a => a.Trabajador).ThenBy(a => a.AsignacionId).ToList();
    }

    public async Task<AsignacionesContratoTecDto?> Handle(ObtenerAsignacionesContratoTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return null;

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return null;

        if (tenantActual.TenantId is not { } tenantPropio)
            return null;

        var contrato = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .FirstOrDefault(c => c.ContratoAccesoId == request.ContratoAccesoId);
        if (contrato is null || contrato.TenantTceId == tenantPropio)
            return null;

        var vigentes = await consentimientoContext.AsignacionesTrabajadorContratoAcceso
            .Where(a => a.ContratoAccesoId == request.ContratoAccesoId && a.TenantId == tenantPropio && a.RetiradaEnUtc == null
                        && (a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
                            || a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada))
            .Select(a => new { a.Id, a.TrabajadorId, a.Estado })
            .ToListAsync(cancellationToken);

        var trabajadores = await trabajadoresContext.Trabajadores
            .Where(t => t.TenantId == tenantPropio && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => new { t.Id, t.Nombre, t.Apellidos, t.Puesto, t.Dni })
            .ToListAsync(cancellationToken);
        var porId = trabajadores.ToDictionary(t => t.Id);
        var asignadosIds = vigentes.Select(a => a.TrabajadorId).ToHashSet();

        var asignaciones = vigentes
            .Where(a => porId.ContainsKey(a.TrabajadorId))
            .Select(a =>
            {
                var t = porId[a.TrabajadorId];
                return new AsignacionContratoTecDto(
                    a.Id, t.Id, t.Nombre, t.Apellidos, t.Puesto, DniParcialAptosHoy.Enmascarar(t.Dni), EsNie(t.Dni),
                    a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada);
            })
            .OrderBy(a => a.Confirmada ? 0 : 1).ThenBy(a => a.Nombre).ThenBy(a => a.Apellidos)
            .ToList();

        var asignables = trabajadores
            .Select(t => new TrabajadorAsignableTecDto(t.Id, t.Nombre, t.Apellidos, t.Puesto, asignadosIds.Contains(t.Id),
                DniParcialAptosHoy.Enmascarar(t.Dni)))
            .OrderBy(t => t.YaAsignado ? 1 : 0).ThenBy(t => t.Nombre).ThenBy(t => t.Apellidos)
            .ToList();

        // EP-6, como ObtenerRequerimientosTecQuery: la Empresa propia solo cuenta si es la única no eliminada del Tenant TEC.
        var propias = await empresasContext.Empresas
            .Where(e => e.EsPropia && !e.EstaEliminado)
            .Select(e => e.RazonSocial)
            .Take(2)
            .ToListAsync(cancellationToken);
        var empresaPropia = propias.Count == 1 ? propias[0] : null;

        // Las mismas comprobaciones que los Commands de asignar, sin repetir la de la lectura: la autoridad y que el contrato
        // admita asignaciones (ronda 2 de Codex: con la Participación retirada o anulada no se ofrece). Si no las pasa, no se le
        // ofrece. Fuera de una transacción, los FOR SHARE y el candado por contrato de la función se sueltan al acabar el
        // statement; mientras tanto, la lectura espera a una asignación en curso del mismo contrato.
        var puedeAsignar = (await AutoridadDecisionTenantTec.ComprobarAsync(
                               autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual,
                               administradorDelTenant, cancellationToken)).EsExitoso
                           && await contratosVinculados.ContratoAdmiteAsignacionesAsync(contrato.ContratoAccesoId, cancellationToken);

        return new AsignacionesContratoTecDto(
            contrato.ContratoAccesoId, contrato.CentroId, contrato.CentroNombre, contrato.NombreTce, empresaPropia,
            ObtenerQuienLeeQueryHandler.EstadoMostrado(contrato), contrato.FechaInicio, contrato.FechaFin, asignaciones, asignables, puedeAsignar);
    }

    private static bool EsNie(string? documento) =>
        documento?.TrimStart() is { Length: > 0 } d && char.ToUpperInvariant(d[0]) is 'X' or 'Y' or 'Z';
}
