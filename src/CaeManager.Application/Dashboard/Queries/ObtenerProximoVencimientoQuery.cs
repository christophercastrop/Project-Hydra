using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Dashboard.Queries;

/// <summary>
/// El vencimiento más cercano por delante (hoy incluido) entre los Documentos operativos de Trabajador que la persona
/// ve, o null si no hay ninguno. Alimenta el estado de cierre de Inicio (DDL-071): "cero pendientes" solo es
/// tranquilizador si dice también qué viene después.
/// </summary>
[AreaDelEncargo("Dashboard")]
public record ObtenerProximoVencimientoQuery : IRequest<ProximoVencimientoDto?>;

public record ProximoVencimientoDto(
    string TrabajadorNombre,
    string TipoDocumentoNombre,
    DateOnly FechaVencimiento,
    int DiasRestantes);

/// <summary>Documento que vence el primer día con vencimientos por delante.</summary>
public record CandidatoProximoVencimiento
{
    public required Guid DocumentoId { get; init; }
    public required string TrabajadorNombre { get; init; }
    public required string TipoDocumentoNombre { get; init; }
    public required DateOnly FechaVencimiento { get; init; }
}

public class ObtenerProximoVencimientoQueryHandler(
    IDocumentosQueryContext documentosContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerProximoVencimientoQuery, ProximoVencimientoDto?>
{
    public async Task<ProximoVencimientoDto?> Handle(ObtenerProximoVencimientoQuery request, CancellationToken cancellationToken)
    {
        var hoy = DiaDeNegocio.Hoy();
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);

        var candidatos = await DelPrimerDiaConVencimiento(
                documentosContext.Documentos.Operativos(), trabajadoresContext.Trabajadores,
                tiposDocumentoContext.TiposDocumento, trabajadorIdsVisibles, hoy)
            .ToListAsync(cancellationToken);

        // El desempate por nombre es ordinal y en SQL dependería de la intercalación de la base: se resuelve aquí, solo
        // entre los Documentos que vencen ese mismo día.
        return candidatos
            .OrderBy(c => c.TrabajadorNombre, StringComparer.Ordinal)
            .ThenBy(c => c.DocumentoId)
            .Select(c => new ProximoVencimientoDto(
                c.TrabajadorNombre, c.TipoDocumentoNombre, c.FechaVencimiento, c.FechaVencimiento.DayNumber - hoy.DayNumber))
            .FirstOrDefault();
    }

    /// <summary>
    /// Los Documentos visibles que vencen el primer día, desde <paramref name="hoy"/>, en que vence alguno. La fecha mínima
    /// sale del mismo universo (alcance incluido) y en la misma sentencia, para que ambas lecturas vean los mismos datos.
    /// </summary>
    public static IQueryable<CandidatoProximoVencimiento> DelPrimerDiaConVencimiento(
        IQueryable<Documento> documentosOperativos, IQueryable<Trabajador> trabajadores, IQueryable<TipoDocumento> tiposDocumento,
        IReadOnlyList<Guid>? trabajadorIdsVisibles, DateOnly hoy)
    {
        var porVencer =
            from documento in documentosOperativos
            where documento.TrabajadorId != null
            where trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(documento.TrabajadorId!.Value)
            where documento.FechaVencimiento != null && documento.FechaVencimiento.Value >= hoy
            join trabajador in trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in tiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            select new CandidatoProximoVencimiento
            {
                DocumentoId = documento.Id,
                TrabajadorNombre = trabajador.Nombre + " " + trabajador.Apellidos,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                FechaVencimiento = documento.FechaVencimiento!.Value
            };

        return porVencer.Where(c => c.FechaVencimiento == porVencer.Min(otro => otro.FechaVencimiento));
    }
}
