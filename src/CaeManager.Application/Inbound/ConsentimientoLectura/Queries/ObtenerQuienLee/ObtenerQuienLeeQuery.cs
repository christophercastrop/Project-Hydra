using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;

/// <summary>Cómo está la confirmación del par Tenant TEC–Tenant TCE (C3). La decide el Tenant TEC; su escritura es la PR 2 de B-09b.</summary>
public enum EstadoConfirmacionPar
{
    SinDecidir,
    Confirmado,
    Rechazado,
}

/// <summary>
/// Si un Tenant TCE lee hoy los Documentos del Tenant TEC y, si no, el primer motivo, en este orden de precedencia: primero
/// las decisiones del Tenant TEC sobre ese par (revocación y confirmación), que puede cambiar desde la pantalla; después
/// el contrato; y al final el consentimiento único, que es el mismo para todos y la pantalla ya enseña en su cabecera.
/// Replica en C# la regla de <c>app_inbound_lectura_del_contrato</c> (C1 a C3 y contrato en vigor); que el contrato dé hoy
/// lectura por una Participación vigente no se replica: lo da la base (<see cref="ILectorContratosVinculadosTec.ContratosConParticipacionVigenteAsync"/>).
/// </summary>
public enum EstadoLecturaTenantTce
{
    /// <summary>Lee: consentimiento sin revocar, sin revocación del par, par Confirmado y algún contrato vinculado en vigor.</summary>
    Lee,

    /// <summary>El Tenant TEC le revocó la lectura y no la ha restablecido. Gana a cualquier otro motivo.</summary>
    RevocadaPorTi,

    /// <summary>El Tenant TEC no ha decidido todavía sobre el par (sin confirmación vigente).</summary>
    SinConfirmar,

    /// <summary>El Tenant TEC rechazó el par (confirmación vigente en estado Rechazado).</summary>
    Rechazado,

    /// <summary>Ningún contrato vinculado está en vigor hoy con una Participación vigente vinculada al Tenant TEC.</summary>
    SinContratoEnVigor,

    /// <summary>Todo lo del par se cumple, pero el Tenant TEC no tiene un consentimiento único sin revocar.</summary>
    SinConsentimiento,
}

/// <summary>El consentimiento único vigente, sin su id: el id nunca sale del Tenant TEC, y aquí no hace falta.</summary>
/// <param name="OtorgadoPor">Nombre visible de quien lo dio, si es alcanzable desde el Tenant activo; null si no.</param>
public sealed record ConsentimientoVigenteDto(DateTime OtorgadoEnUtc, string VersionTexto, string? OtorgadoPor);

/// <param name="Estado">El estado del contrato tal y como lo guarda la base, salvo que un Activo o un Suspendido con cierre
/// real llega como «Finalizado» (<see cref="ObtenerQuienLeeQueryHandler.EstadoMostrado"/>); la pantalla no lo muestra en crudo.</param>
/// <param name="EnVigor">Si el contrato cuenta hoy para la lectura: en vigor (<see cref="ObtenerQuienLeeQueryHandler.EstaEnVigor"/>) y
/// con una Participación vigente vinculada al Tenant TEC (<see cref="ILectorContratosVinculadosTec.ContratosConParticipacionVigenteAsync"/>).
/// Un contrato vinculado que ya no da lectura sigue en la lista, con false.</param>
public sealed record ContratoQuienLeeDto(
    Guid ContratoAccesoId, Guid CentroId, string? CentroNombre, string Estado, DateOnly FechaInicio, DateOnly? FechaFin, bool EnVigor);

/// <summary>Un Tenant TCE con contrato vinculado o con una revocación vigente, visto desde el Tenant TEC.</summary>
/// <param name="Nombre">Razón social de la Empresa propia única del Tenant TCE; null si no la hay. La pantalla pone un texto neutro.</param>
/// <param name="RevocadaEnUtc">Desde cuándo tiene la lectura revocada; null si no tiene una revocación vigente. Se conserva
/// aparte de <paramref name="Estado"/> para poder restablecerla.</param>
/// <param name="TrabajadoresAsignados">Trabajadores distintos, ni eliminados ni anonimizados, con una asignación vigente y Confirmada a un
/// contrato vinculado que cuenta hoy para la lectura (<see cref="ContratoQuienLeeDto.EnVigor"/>) y a su mismo Centro (C4): los únicos
/// cuyos Documentos lee o leería.</param>
/// <param name="UltimaLecturaUtc">La lectura más reciente que dejó traza en el Tenant TEC; null si no hay ninguna.</param>
/// <param name="Estado">Si lee hoy y, si no, el primer motivo.</param>
public sealed record TenantTceQuienLeeDto(
    Guid TenantTceId,
    string? Nombre,
    DateTime? RevocadaEnUtc,
    EstadoConfirmacionPar Confirmacion,
    int TrabajadoresAsignados,
    DateTime? UltimaLecturaUtc,
    IReadOnlyList<ContratoQuienLeeDto> Contratos,
    EstadoLecturaTenantTce Estado);

/// <param name="Consentimiento">El consentimiento sin revocar; null si no hay ninguno.</param>
public sealed record QuienLeeDto(ConsentimientoVigenteDto? Consentimiento, IReadOnlyList<TenantTceQuienLeeDto> TenantsTce);

/// <summary>
/// Panorama de «Quién lee mis documentos» del Tenant TEC (B-09b): su consentimiento único y, por cada Tenant TCE con un
/// contrato de acceso vinculado (o con una revocación vigente, para poder restablecerla aunque ya no tenga contratos),
/// su nombre, su estado de lectura efectivo, su revocación, la confirmación del par, sus contratos, sus Trabajadores
/// asignados y su última lectura. Solo filas del Tenant activo (filtro de Tenant y RLS) más lo que da
/// <see cref="ILectorContratosVinculadosTec"/>. Solo el Administrador del Tenant TEC, el mismo criterio que escribirlo
/// (<see cref="AutorizacionLecturaAutoridad"/>); para el resto, null, sin leer nada.
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerQuienLeeQuery : IRequest<QuienLeeDto?>;

public class ObtenerQuienLeeQueryHandler(
    IConsentimientoLecturaQueryContext contexto,
    ILectorContratosVinculadosTec contratosVinculados,
    ITrabajadoresQueryContext trabajadores,
    IDirectorioUsuariosService directorioUsuarios,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerQuienLeeQuery, QuienLeeDto?>
{
    private const string EstadoActivo = "Activo";
    private const string EstadoFinalizado = "Finalizado";
    private const string EstadoSuspendido = "Suspendido";

    public async Task<QuienLeeDto?> Handle(ObtenerQuienLeeQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return null;

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return null;

        var hoy = DiaDeNegocio.Hoy();

        var consentimiento = await contexto.ConsentimientosLecturaDocumental
            .Where(c => c.RevocadoEnUtc == null)
            .Select(c => new { c.OtorgadoEnUtc, c.VersionTexto, c.OtorgadoPorUsuarioId })
            .FirstOrDefaultAsync(cancellationToken);

        // El vínculo histórico (todos los contratos, también los que ya no dan lectura) sale de la primera lista; si cuentan
        // hoy, del contrato y de la Participación vigente, como en la lectura efectiva.
        var contratos = await contratosVinculados.ContratosVinculadosAsync(cancellationToken);
        var conParticipacionVigente = await contratosVinculados.ContratosConParticipacionVigenteAsync(cancellationToken);
        bool CuentaHoy(ContratoVinculadoTecDto c) => EstaEnVigor(c, hoy) && conParticipacionVigente.Contains(c.ContratoAccesoId);
        var contratosEnVigor = contratos
            .Where(CuentaHoy)
            .Select(c => (c.TenantTceId, c.ContratoAccesoId, c.CentroId))
            .ToHashSet();

        var revocaciones = await contexto.RevocacionesLecturaTenantTce
            .Where(r => r.RestablecidaEnUtc == null)
            .Select(r => new { r.TenantTceId, r.RevocadaEnUtc })
            .ToListAsync(cancellationToken);

        var confirmaciones = await contexto.ConfirmacionesTenantTce
            .Where(c => c.SustituidaEnUtc == null)
            .Select(c => new { c.TenantTceId, c.Estado })
            .ToListAsync(cancellationToken);

        // C4: solo una asignación Confirmada por el Tenant TCE le da lectura; una pendiente o rechazada no cuenta aquí.
        var asignaciones = await contexto.AsignacionesTrabajadorContratoAcceso
            .Where(a => a.RetiradaEnUtc == null && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .Select(a => new { a.TenantTceId, a.ContratoAccesoId, a.CentroId, a.TrabajadorId })
            .ToListAsync(cancellationToken);

        // C4: un Trabajador eliminado o anonimizado no se lee aunque su asignación siga vigente.
        var asignados = asignaciones.Select(a => a.TrabajadorId).Distinct().ToList();
        var trabajadoresLegibles = (await trabajadores.Trabajadores
                .Where(t => asignados.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
                .Select(t => t.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var ultimas = await contexto.AccesosLecturaInbound
            .GroupBy(a => a.TenantLectorId)
            .Select(g => new { TenantTceId = g.Key, Ultima = g.Max(a => a.MomentoUtc) })
            .ToListAsync(cancellationToken);

        string? otorgadoPor = null;
        if (consentimiento is not null)
        {
            var nombres = await directorioUsuarios.ObtenerNombresVisiblesAsync([consentimiento.OtorgadoPorUsuarioId], cancellationToken);
            otorgadoPor = nombres.GetValueOrDefault(consentimiento.OtorgadoPorUsuarioId);
        }

        var tenantsTce = contratos.Select(c => c.TenantTceId)
            .Union(revocaciones.Select(r => r.TenantTceId))
            .Distinct()
            .Select(tenantTceId =>
            {
                var suyos = contratos.Where(c => c.TenantTceId == tenantTceId).ToList();
                var revocadaEnUtc = revocaciones.FirstOrDefault(r => r.TenantTceId == tenantTceId)?.RevocadaEnUtc;
                var confirmacion = confirmaciones.FirstOrDefault(c => c.TenantTceId == tenantTceId) switch
                {
                    null => EstadoConfirmacionPar.SinDecidir,
                    { Estado: EstadoConfirmacionTenantTce.Confirmado } => EstadoConfirmacionPar.Confirmado,
                    _ => EstadoConfirmacionPar.Rechazado,
                };
                var trabajadoresAsignados = asignaciones
                    .Where(a => a.TenantTceId == tenantTceId
                                && contratosEnVigor.Contains((a.TenantTceId, a.ContratoAccesoId, a.CentroId))
                                && trabajadoresLegibles.Contains(a.TrabajadorId))
                    .Select(a => a.TrabajadorId)
                    .Distinct()
                    .Count();
                return new TenantTceQuienLeeDto(
                    tenantTceId,
                    suyos.Select(c => c.NombreTce).FirstOrDefault(n => n is not null),
                    revocadaEnUtc,
                    confirmacion,
                    trabajadoresAsignados,
                    ultimas.FirstOrDefault(u => u.TenantTceId == tenantTceId)?.Ultima,
                    suyos
                        .OrderBy(c => c.FechaInicio).ThenBy(c => c.ContratoAccesoId)
                        .Select(c => new ContratoQuienLeeDto(
                            c.ContratoAccesoId, c.CentroId, c.CentroNombre, EstadoMostrado(c), c.FechaInicio, c.FechaFin, CuentaHoy(c)))
                        .ToList(),
                    EstadoDeLectura(
                        revocadaEnUtc is not null, confirmacion, suyos.Any(CuentaHoy), consentimiento is not null));
            })
            .OrderBy(t => t.Nombre is null).ThenBy(t => t.Nombre, StringComparer.CurrentCulture).ThenBy(t => t.TenantTceId)
            .ToList();

        return new QuienLeeDto(
            consentimiento is null ? null : new ConsentimientoVigenteDto(consentimiento.OtorgadoEnUtc, consentimiento.VersionTexto, otorgadoPor),
            tenantsTce);
    }

    /// <summary>
    /// El estado que ve el Tenant TEC: el de la columna, salvo un Activo o un Suspendido con cierre real, que es Finalizado
    /// (<c>ContratoAcceso.EstadoEfectivo</c>). El Suspendido con cierre real es el contrato suspendido que el Tenant TCE
    /// finalizó (DECISION_LOG 2026-12-06): conserva la columna en Suspendido para no dar acceso, pero ya no está suspendido.
    /// </summary>
    internal static string EstadoMostrado(ContratoVinculadoTecDto contrato) =>
        contrato.FechaCierreReal is not null && contrato.Estado is EstadoActivo or EstadoSuspendido
            ? EstadoFinalizado
            : contrato.Estado;

    /// <summary>La precedencia de <see cref="EstadoLecturaTenantTce"/>: el primer motivo que impide leer.</summary>
    internal static EstadoLecturaTenantTce EstadoDeLectura(
        bool revocadaPorTi, EstadoConfirmacionPar confirmacion, bool algunContratoEnVigor, bool hayConsentimiento) =>
        revocadaPorTi ? EstadoLecturaTenantTce.RevocadaPorTi
        : confirmacion == EstadoConfirmacionPar.SinDecidir ? EstadoLecturaTenantTce.SinConfirmar
        : confirmacion == EstadoConfirmacionPar.Rechazado ? EstadoLecturaTenantTce.Rechazado
        : !algunContratoEnVigor ? EstadoLecturaTenantTce.SinContratoEnVigor
        : !hayConsentimiento ? EstadoLecturaTenantTce.SinConsentimiento
        : EstadoLecturaTenantTce.Lee;

    /// <summary>
    /// Un contrato vinculado está en vigor hoy si está Activo o Finalizado, ya ha empezado y hoy no pasa de su fin
    /// ni de su cierre real (el día de fin y el de cierre cuentan): el mismo criterio que el gate D10 de la base
    /// (<c>app_inbound_tenant_contratista_del_contrato</c>) y que <c>ContratoAcceso.VigenteEn</c>. Cerrar un contrato lo
    /// deja Finalizado con cierre real, así que sin esa fecha un contrato cerrado saldría «en vigor» mientras la base ya
    /// no deja leer por él. Solo es la mitad del contrato: para contar hoy para la lectura hace falta además la
    /// Participación vigente que da <see cref="ILectorContratosVinculadosTec.ContratosConParticipacionVigenteAsync"/>.
    /// </summary>
    internal static bool EstaEnVigor(ContratoVinculadoTecDto contrato, DateOnly hoy) =>
        contrato.Estado is EstadoActivo or EstadoFinalizado
        && contrato.FechaInicio <= hoy
        && (contrato.FechaFin is null || hoy <= contrato.FechaFin)
        && (contrato.FechaCierreReal is null || hoy <= contrato.FechaCierreReal);
}
