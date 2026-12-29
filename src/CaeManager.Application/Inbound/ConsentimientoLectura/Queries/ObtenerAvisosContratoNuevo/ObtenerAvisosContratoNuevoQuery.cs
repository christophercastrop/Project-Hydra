using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;

/// <summary>Un contrato de acceso activo o pendiente de confirmar del Tenant TCE del aviso, según la lectura vinculada.</summary>
public sealed record ContratoAvisoDto(
    Guid ContratoAccesoId, Guid CentroId, string? CentroNombre, DateOnly FechaInicio, DateOnly? FechaFin, bool PendienteDeConfirmar);

/// <summary>
/// Un Tenant TCE que ha dado de alta contratos de acceso con el Tenant TEC y espera que el Administrador del Tenant TEC lo
/// confirme o lo rechace (<c>DecidirTenantTceCommand</c>).
/// </summary>
/// <param name="Nombre">Razón social de la Empresa propia única del Tenant TCE; null si no la hay. La pantalla pone un texto neutro.</param>
public sealed record AvisoContratoNuevoDto(
    Guid TenantTceId, string? Nombre, IReadOnlyList<ContratoAvisoDto> Contratos, bool TienePendientes)
{
    // Condiciones de la lectura original, nunca fuente de autoridad para decidir.
    public Guid TenantTecId { get; init; }
    public Guid UsuarioId { get; init; }

    public bool MismaLectura(AvisoContratoNuevoDto otro) =>
        TenantTecId == otro.TenantTecId && UsuarioId == otro.UsuarioId && TenantTceId == otro.TenantTceId
        && Nombre == otro.Nombre && TienePendientes == otro.TienePendientes && Contratos.SequenceEqual(otro.Contratos);

    internal static bool VigenteParaAvisar(ContratoVinculadoTecDto contrato, DateOnly hoy) =>
        contrato.Estado is "PendienteDeConfirmar" or "Activo"
        && !contrato.CentroEliminado
        && contrato.FechaCierreReal is null
        && (contrato.FechaFin is null || contrato.FechaFin >= hoy);

    internal static AvisoContratoNuevoDto Crear(Guid tenantTecId, Guid usuarioId, Guid tenantTceId,
        IEnumerable<ContratoVinculadoTecDto> vigentes)
    {
        var filas = vigentes.OrderBy(c => c.FechaInicio).ThenBy(c => c.ContratoAccesoId).ToList();
        return new(tenantTceId, filas.Select(c => c.NombreTce).FirstOrDefault(n => n is not null),
            filas.Select(c => new ContratoAvisoDto(c.ContratoAccesoId, c.CentroId, c.CentroNombre, c.FechaInicio,
                c.FechaFin, PendienteDeConfirmar: c.Estado == "PendienteDeConfirmar")).ToArray(),
            TienePendientes: filas.Any(c => c.Estado == "PendienteDeConfirmar"))
        {
            TenantTecId = tenantTecId,
            UsuarioId = usuarioId,
        };
    }
}

/// <summary>
/// Los avisos de contrato nuevo del Tenant TEC (B-09b). Solo avisan los pares sin decisión ni revocación de lectura
/// vigentes. Cuentan los contratos vinculados activos o pendientes de confirmar sin cierre real, hasta el último día
/// incluido en hora peninsular. Solo los pares con algún pendiente abren el diálogo del Inicio.
/// <para>
/// Misma autoridad que <c>DecidirTenantTceCommand</c> (<see cref="AutoridadDecisionTenantTec"/>, B9-2): solo un
/// Administrador con cuenta del propio Tenant TEC, sin Sesión Privilegiada ni impersonación. El Administrador de un
/// Operador CAE externo, ni con encargo pleno, no recibe el aviso porque no puede responderlo. Para cualquier otro, una
/// lista vacía sin leer los contratos vinculados: no poder decidir el par no es un fallo, sino que no hay nada que
/// preguntarle, y un fallo en cada carga de Requerimientos acabaría en LoggingBehavior y en la ventana de salud.
/// Esa lista vacía se reserva a los códigos de <see cref="NoDecideElPar"/>; la puerta de capacidad (sin
/// <c>ParticipanteTec</c>) responde su fallo <c>SinCapacidad</c>, como todo handler de Inbound
/// (<c>HandlersInboundDeniegaSinCapacidadTests</c>), y cualquier otro fallo se propaga.
/// </para>
/// <para>
/// Responde un <see cref="Result{T}"/> para que <see cref="ExclusionesDelEncargoBehavior{TRequest,TResponse}"/> (área
/// AutorizacionesLectura, excluida del encargo no pleno) devuelva su fallo en vez de lanzar
/// <see cref="ActoExcluidoDelEncargoException"/>: la pantalla trata cualquier fallo como «sin avisos».
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerAvisosContratoNuevoQuery : IRequest<Result<IReadOnlyList<AvisoContratoNuevoDto>>>;

public class ObtenerAvisosContratoNuevoQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    ILectorContratosVinculadosTec contratosVinculados,
    IConsentimientoLecturaQueryContext contexto,
    TimeProvider reloj)
    : IRequestHandler<ObtenerAvisosContratoNuevoQuery, Result<IReadOnlyList<AvisoContratoNuevoDto>>>
{
    /// <summary>
    /// Las denegaciones de <see cref="AutoridadDecisionTenantTec"/> que solo dicen que esta persona no decide el par: se
    /// responden con una lista vacía. Cualquier otro fallo (la puerta de capacidad <c>SinCapacidad</c> o uno nuevo) se
    /// propaga como fallo.
    /// </summary>
    internal static readonly IReadOnlySet<string> NoDecideElPar = new HashSet<string>(StringComparer.Ordinal)
    {
        DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo,
        AutorizacionLecturaAutoridad.SoloAdministrador.Codigo,
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
    };

    public async Task<Result<IReadOnlyList<AvisoContratoNuevoDto>>> Handle(
        ObtenerAvisosContratoNuevoQuery request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacionInbound, sesionPrivilegiada, actorAuditoria, currentUserService, tenantActual, administradorDelTenant, cancellationToken);
        if (autoridad.EsFallido)
            return NoDecideElPar.Contains(autoridad.Error.Codigo)
                ? Result.Exito<IReadOnlyList<AvisoContratoNuevoDto>>([])
                : Result.Fallo<IReadOnlyList<AvisoContratoNuevoDto>>(autoridad.Error);
        if (tenantActual.TenantId is not { } tenantPropio)
            return Result.Exito<IReadOnlyList<AvisoContratoNuevoDto>>([]);

        var hoy = DiaDeNegocio.Hoy(reloj);
        var candidatos = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .Where(c => c.TenantTceId != tenantPropio && AvisoContratoNuevoDto.VigenteParaAvisar(c, hoy))
            .ToList();
        if (candidatos.Count == 0)
            return Result.Exito<IReadOnlyList<AvisoContratoNuevoDto>>([]);

        var excluidos = (await contexto.ConfirmacionesTenantTce
                .Where(c => c.SustituidaEnUtc == null)
                .Select(c => c.TenantTceId)
                .Union(contexto.RevocacionesLecturaTenantTce
                    .Where(r => r.RestablecidaEnUtc == null)
                    .Select(r => r.TenantTceId))
                .ToListAsync(cancellationToken))
            .ToHashSet();

        IReadOnlyList<AvisoContratoNuevoDto> avisos = candidatos
            .Where(c => !excluidos.Contains(c.TenantTceId))
            .GroupBy(c => c.TenantTceId)
            .Select(g => AvisoContratoNuevoDto.Crear(tenantPropio, autoridad.Valor, g.Key, g))
            .OrderBy(a => a.Contratos[0].FechaInicio).ThenBy(a => a.TenantTceId)
            .ToList();
        return Result.Exito(avisos);
    }
}
