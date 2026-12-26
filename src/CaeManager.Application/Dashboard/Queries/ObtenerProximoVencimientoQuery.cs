using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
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
/// ve, o null si no hay ninguno. Cuenta tanto la fecha propia del Documento como la que le adelanta la periodicidad de un
/// Centro de Trabajo visible (<see cref="VencimientosEnCentros"/>). Alimenta el estado de cierre de Inicio (DDL-071): "cero pendientes" solo es
/// tranquilizador si dice también qué viene después.
/// </summary>
[AreaDelEncargo("Dashboard")]
public record ObtenerProximoVencimientoQuery : IRequest<ProximoVencimientoDto?>;

public record ProximoVencimientoDto(
    string TrabajadorNombre,
    string TipoDocumentoNombre,
    DateOnly FechaVencimiento,
    int DiasRestantes)
{
    /// <summary>Los Centros que ponen esa fecha; <c>null</c> si es la propia del Documento.</summary>
    public VencimientoAdelantado? Adelanto { get; init; }
}

/// <summary>Documento que vence el primer día con vencimientos por delante.</summary>
public record CandidatoProximoVencimiento
{
    public required Guid DocumentoId { get; init; }
    public required string TrabajadorNombre { get; init; }
    public required string TipoDocumentoNombre { get; init; }
    public required DateOnly FechaVencimiento { get; init; }

    /// <summary>Los Centros que ponen esa fecha; <c>null</c> si es la propia. No se lee en la sentencia de la fecha propia.</summary>
    public VencimientoAdelantado? Adelanto { get; init; }
}

public class ObtenerProximoVencimientoQueryHandler(
    IDocumentosQueryContext documentosContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajadoresQueryContext trabajadoresContext, IAsignacionesQueryContext asignacionesContext,
    ICentrosQueryContext centrosContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerProximoVencimientoQuery, ProximoVencimientoDto?>
{
    public async Task<ProximoVencimientoDto?> Handle(ObtenerProximoVencimientoQuery request, CancellationToken cancellationToken)
    {
        var hoy = DiaDeNegocio.Hoy();
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);

        var documentosOperativos = documentosContext.Documentos.Operativos();

        var candidatos = await DelPrimerDiaConVencimiento(
                documentosOperativos, trabajadoresContext.Trabajadores,
                tiposDocumentoContext.TiposDocumento, trabajadorIdsVisibles, hoy)
            .ToListAsync(cancellationToken);

        // Un Centro solo cambia la respuesta si adelanta algún Documento a ese primer día o a uno anterior: con esa cota, sin
        // periodicidades es una lectura más, y con ellas no se traen los vencimientos posteriores.
        var adelantados = await VencimientosEnCentros.LeerAdelantadosAsync(
            documentosOperativos.Where(d => d.TrabajadorId != null
                && (trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(d.TrabajadorId!.Value))),
            null, tiposDocumentoContext, asignacionesContext, centrosContext, trabajadoresContext,
            await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken),
            desde: hoy, hasta: candidatos.Count > 0 ? candidatos[0].FechaVencimiento : DateOnly.MaxValue, cancellationToken);
        if (adelantados.Count > 0)
        {
            var primerDia = adelantados.Values.Min(a => a.Fecha);
            candidatos = candidatos.Where(c => c.FechaVencimiento == primerDia)
                .Concat(await QueVencenEnUnCentroAsync(adelantados, primerDia, cancellationToken)).ToList();
        }

        // El desempate por nombre es ordinal y en SQL dependería de la intercalación de la base: se resuelve aquí, solo
        // entre los Documentos que vencen ese mismo día.
        return candidatos
            .OrderBy(c => c.TrabajadorNombre, StringComparer.Ordinal)
            .ThenBy(c => c.DocumentoId)
            .Select(c => new ProximoVencimientoDto(
                c.TrabajadorNombre, c.TipoDocumentoNombre, c.FechaVencimiento, c.FechaVencimiento.DayNumber - hoy.DayNumber)
            {
                Adelanto = c.Adelanto
            })
            .FirstOrDefault();
    }

    /// <summary>Los Documentos que vencen <paramref name="dia"/> en algún Centro, con su nombre y solo los Centros de ese día.</summary>
    private async Task<List<CandidatoProximoVencimiento>> QueVencenEnUnCentroAsync(
        IReadOnlyDictionary<Guid, VencimientoAdelantado> adelantados, DateOnly dia, CancellationToken cancellationToken)
    {
        var delDia = adelantados.Where(a => a.Value.Fecha == dia).ToDictionary(
            a => a.Key, a => a.Value with { Centros = a.Value.Centros.Where(c => c.Fecha == dia).ToList() });
        var ids = delDia.Keys.ToList();

        var documentos = await (
            from documento in documentosContext.Documentos.Operativos()
            where ids.Contains(documento.Id)
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            select new { documento.Id, Trabajador = trabajador.Nombre + " " + trabajador.Apellidos, Tipo = tipoDocumento.Nombre })
            .ToListAsync(cancellationToken);

        return documentos.Select(d => new CandidatoProximoVencimiento
        {
            DocumentoId = d.Id,
            TrabajadorNombre = d.Trabajador,
            TipoDocumentoNombre = d.Tipo,
            FechaVencimiento = dia,
            Adelanto = delDia[d.Id]
        }).ToList();
    }

    /// <summary>
    /// Los Documentos visibles que vencen por su fecha propia el primer día, desde <paramref name="hoy"/>, en que vence alguno. La fecha mínima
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
