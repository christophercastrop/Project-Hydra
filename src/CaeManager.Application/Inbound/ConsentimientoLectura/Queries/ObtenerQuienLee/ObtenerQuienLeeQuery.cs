using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants.Encargo;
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

/// <summary>El consentimiento único vigente, sin su id: el id nunca sale del Tenant TEC, y aquí no hace falta.</summary>
/// <param name="OtorgadoPor">Nombre visible de quien lo dio, si es alcanzable desde el Tenant activo; null si no.</param>
public sealed record ConsentimientoVigenteDto(DateTime OtorgadoEnUtc, string VersionTexto, string? OtorgadoPor);

/// <param name="Estado">El estado del contrato tal y como lo guarda la base; la pantalla no lo muestra en crudo.</param>
public sealed record ContratoQuienLeeDto(
    Guid ContratoAccesoId, Guid CentroId, string? CentroNombre, string Estado, DateOnly FechaInicio, DateOnly? FechaFin);

/// <summary>Un Tenant TCE con contrato vinculado o con una revocación vigente, visto desde el Tenant TEC.</summary>
/// <param name="Nombre">Razón social de la Empresa propia única del Tenant TCE; null si no la hay. La pantalla pone un texto neutro.</param>
/// <param name="RevocadaEnUtc">Desde cuándo tiene la lectura revocada; null si no tiene una revocación vigente.</param>
/// <param name="TrabajadoresAsignados">Trabajadores distintos con una asignación vigente a alguno de sus contratos.</param>
/// <param name="UltimaLecturaUtc">La lectura más reciente que dejó traza en el Tenant TEC; null si no hay ninguna.</param>
public sealed record TenantTceQuienLeeDto(
    Guid TenantTceId,
    string? Nombre,
    DateTime? RevocadaEnUtc,
    EstadoConfirmacionPar Confirmacion,
    int TrabajadoresAsignados,
    DateTime? UltimaLecturaUtc,
    IReadOnlyList<ContratoQuienLeeDto> Contratos);

/// <param name="Consentimiento">El consentimiento sin revocar; null si no hay ninguno.</param>
public sealed record QuienLeeDto(ConsentimientoVigenteDto? Consentimiento, IReadOnlyList<TenantTceQuienLeeDto> TenantsTce);

/// <summary>
/// Panorama de «Quién lee mis documentos» del Tenant TEC (B-09b): su consentimiento único y, por cada Tenant TCE con un
/// contrato de acceso vinculado (o con una revocación vigente, para poder restablecerla aunque ya no tenga contratos),
/// su nombre, su revocación, la confirmación del par, sus contratos, sus Trabajadores asignados y su última lectura.
/// Solo filas del Tenant activo (filtro de Tenant y RLS) más lo que da <see cref="ILectorContratosVinculadosTec"/>.
/// Solo el Administrador del Tenant TEC, el mismo criterio que escribirlo (<see cref="AutorizacionLecturaAutoridad"/>);
/// para el resto, null.
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerQuienLeeQuery : IRequest<QuienLeeDto?>;

public class ObtenerQuienLeeQueryHandler(
    IConsentimientoLecturaQueryContext contexto,
    ILectorContratosVinculadosTec contratosVinculados,
    IDirectorioUsuariosService directorioUsuarios,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerQuienLeeQuery, QuienLeeDto?>
{
    public async Task<QuienLeeDto?> Handle(ObtenerQuienLeeQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return null;

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return null;

        var consentimiento = await contexto.ConsentimientosLecturaDocumental
            .Where(c => c.RevocadoEnUtc == null)
            .Select(c => new { c.OtorgadoEnUtc, c.VersionTexto, c.OtorgadoPorUsuarioId })
            .FirstOrDefaultAsync(cancellationToken);

        var contratos = await contratosVinculados.ContratosVinculadosAsync(cancellationToken);

        var revocaciones = await contexto.RevocacionesLecturaTenantTce
            .Where(r => r.RestablecidaEnUtc == null)
            .Select(r => new { r.TenantTceId, r.RevocadaEnUtc })
            .ToListAsync(cancellationToken);

        var confirmaciones = await contexto.ConfirmacionesTenantTce
            .Where(c => c.SustituidaEnUtc == null)
            .Select(c => new { c.TenantTceId, c.Estado })
            .ToListAsync(cancellationToken);

        var asignaciones = await contexto.AsignacionesTrabajadorContratoAcceso
            .Where(a => a.RetiradaEnUtc == null)
            .Select(a => new { a.TenantTceId, a.TrabajadorId })
            .Distinct()
            .ToListAsync(cancellationToken);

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
                var confirmacion = confirmaciones.FirstOrDefault(c => c.TenantTceId == tenantTceId);
                return new TenantTceQuienLeeDto(
                    tenantTceId,
                    suyos.Select(c => c.NombreTce).FirstOrDefault(n => n is not null),
                    revocaciones.FirstOrDefault(r => r.TenantTceId == tenantTceId)?.RevocadaEnUtc,
                    confirmacion is null
                        ? EstadoConfirmacionPar.SinDecidir
                        : confirmacion.Estado == EstadoConfirmacionTenantTce.Confirmado
                            ? EstadoConfirmacionPar.Confirmado
                            : EstadoConfirmacionPar.Rechazado,
                    asignaciones.Count(a => a.TenantTceId == tenantTceId),
                    ultimas.FirstOrDefault(u => u.TenantTceId == tenantTceId)?.Ultima,
                    suyos
                        .OrderBy(c => c.FechaInicio).ThenBy(c => c.ContratoAccesoId)
                        .Select(c => new ContratoQuienLeeDto(c.ContratoAccesoId, c.CentroId, c.CentroNombre, c.Estado, c.FechaInicio, c.FechaFin))
                        .ToList());
            })
            .OrderBy(t => t.Nombre is null).ThenBy(t => t.Nombre, StringComparer.CurrentCulture).ThenBy(t => t.TenantTceId)
            .ToList();

        return new QuienLeeDto(
            consentimiento is null ? null : new ConsentimientoVigenteDto(consentimiento.OtorgadoEnUtc, consentimiento.VersionTexto, otorgadoPor),
            tenantsTce);
    }
}
