using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Domain.Retencion;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Retencion.Queries;

/// <summary>
/// En modo SoloPlazos consulta únicamente la configuración del Administrador del Tenant propietario.
/// Por defecto solo el Administrador con rol efectivo puede consultar las propuestas de purga del
/// Tenant propietario, las abiertas primero. Incluye las ya
/// resueltas —ejecutadas y canceladas— porque son el registro de qué se
/// destruyó, cuándo y con qué autorización: es lo que se enseña si alguien
/// pregunta.
/// </summary>
[AreaDelEncargo("Retencion")]
public record ObtenerSolicitudesPurgaQuery(bool SoloPlazos = false) : IRequest<ResumenRetencionDto>;

public sealed record ResumenRetencionDto(IReadOnlyList<SolicitudPurgaDto> Solicitudes, PlazosConservacionDto? Plazos);

public record SolicitudPurgaDto(
    Guid Id,
    TipoDatoPurgable TipoDato,
    EstadoSolicitudPurga Estado,
    int RegistrosAfectados,
    DateOnly FechaCorte,
    DateTime DetectadaEnUtc,
    DateTime? AvisadaAlTenantEnUtc,
    DateOnly? FechaEjecucionProgramada,
    DateTime? EjecutadaEnUtc,
    string? Motivo,
    ResultadoEjecucionPurga? ResultadoEjecucion,
    int? CandidatosEnEjecucion,
    int? SuprimidosEnEjecucion)
{
    public bool BorradoPendiente { get; init; }

    public bool EstaResuelta => Estado is EstadoSolicitudPurga.Ejecutada or EstadoSolicitudPurga.Cancelada;

    public bool PuedeEjecutarseHoy =>
        Estado == EstadoSolicitudPurga.Programada &&
        FechaEjecucionProgramada is { } fecha &&
        DiaDeNegocio.Hoy() >= fecha;
}

public class ObtenerSolicitudesPurgaQueryHandler(
    IRetencionQueryContext dbContext, ISolicitudPurgaRepository repositorio, LecturaPlazosConservacion plazos,
    ICurrentUserService usuario)
    : IRequestHandler<ObtenerSolicitudesPurgaQuery, ResumenRetencionDto>
{
    public async Task<ResumenRetencionDto> Handle(
        ObtenerSolicitudesPurgaQuery request, CancellationToken cancellationToken)
    {
        // La consulta de retención queda fuera del Encargo de administración. Organización
        // solo pide plazos y nunca recibe el historial de solicitudes ni los motivos.
        if (request.SoloPlazos)
            return new ResumenRetencionDto([], await plazos.LeerAsync(cancellationToken));

        if (!await AutoridadPurgaRetencion.PuedeGestionarAsync(usuario))
            return new ResumenRetencionDto([], null);

        var solicitudes = await dbContext.SolicitudesPurga
            .OrderBy(s => s.Estado == EstadoSolicitudPurga.Ejecutada || s.Estado == EstadoSolicitudPurga.Cancelada)
            .ThenByDescending(s => s.DetectadaEnUtc)
            .Select(s => new SolicitudPurgaDto(
                s.Id, s.TipoDato, s.Estado, s.RegistrosAfectados, s.FechaCorte, s.DetectadaEnUtc,
                s.AvisadaAlTenantEnUtc, s.FechaEjecucionProgramada, s.EjecutadaEnUtc, s.Motivo,
                s.ResultadoEjecucion, s.CandidatosEnEjecucion, s.SuprimidosEnEjecucion))
            .ToListAsync(cancellationToken);
        // Una solicitud antigua sin resultado no basta para ofrecer el reintento.
        var sinResultado = solicitudes.Where(s => s.TipoDato == TipoDatoPurgable.Documentos
                && s.Estado == EstadoSolicitudPurga.Ejecutada && s.ResultadoEjecucion is null)
            .Select(s => s.Id).ToArray();
        if (sinResultado.Length > 0)
        {
            var pendientes = await repositorio.ConLoteDeArchivosAsync(sinResultado, cancellationToken);
            solicitudes = solicitudes.Select(s => s with { BorradoPendiente = pendientes.Contains(s.Id) }).ToList();
        }
        return new ResumenRetencionDto(solicitudes, null);
    }
}
