using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Dashboard.Queries;

/// <summary>
/// Pulso semanal del equipo (DDL-071): cuántas verificaciones de Documento
/// se resolvieron esta semana (automáticas + manuales, ver
/// AprobacionDocumento), comparadas con la semana anterior y con la mejor
/// semana histórica. Competición contra el propio histórico, nunca entre
/// personas: el agregado no se desglosa por usuario a propósito. El alcance
/// es el mismo que el resto del Dashboard (IAlcanceDatosService) — "equipo"
/// significa lo que el usuario supervisa, no el tenant entero saltándose la
/// visibilidad por cartera.
/// </summary>
[AreaDelEncargo("Dashboard")]
public record ObtenerPulsoEquipoQuery : IRequest<PulsoEquipoDto>;

public record PulsoEquipoDto(
    int ResueltosEstaSemana,
    int ResueltosSemanaAnterior,
    int MejorSemanaHistorica,
    DateOnly? MejorSemanaInicio,
    bool EsMejorSemana);

/// <summary>Aprobaciones de un día de negocio: <paramref name="Dia"/> es la medianoche peninsular, sin zona.</summary>
public record AprobacionesPorDia(DateTime Dia, int Total);

public class ObtenerPulsoEquipoQueryHandler(IDocumentosQueryContext dbContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerPulsoEquipoQuery, PulsoEquipoDto>
{
    public async Task<PulsoEquipoDto> Handle(ObtenerPulsoEquipoQuery request, CancellationToken cancellationToken)
    {
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);

        var porDia = await ContarPorDia(dbContext.AprobacionesDocumento, dbContext.Documentos, trabajadorIdsVisibles)
            .ToListAsync(cancellationToken);

        var hoy = DiaDeNegocio.Hoy();
        var inicioSemanaActual = InicioSemana(hoy);

        var porSemana = porDia
            .GroupBy(d => InicioSemana(DateOnly.FromDateTime(d.Dia)))
            .ToDictionary(g => g.Key, g => g.Sum(d => d.Total));

        var estaSemana = porSemana.GetValueOrDefault(inicioSemanaActual);
        var semanaAnterior = porSemana.GetValueOrDefault(inicioSemanaActual.AddDays(-7));

        // La mejor semana se busca solo entre semanas ya cerradas: comparar la
        // semana en curso (parcial) consigo misma la convertiría en "mejor
        // semana" cada lunes con un solo documento resuelto.
        var semanasCerradas = porSemana.Where(s => s.Key < inicioSemanaActual).ToList();
        var mejor = semanasCerradas.OrderByDescending(s => s.Value).ThenByDescending(s => s.Key).FirstOrDefault();

        return new PulsoEquipoDto(
            ResueltosEstaSemana: estaSemana,
            ResueltosSemanaAnterior: semanaAnterior,
            MejorSemanaHistorica: mejor.Value,
            MejorSemanaInicio: semanasCerradas.Count > 0 ? mejor.Key : (DateOnly?)null,
            EsMejorSemana: estaSemana > 0 && estaSemana > mejor.Value);
    }

    /// <summary>
    /// Una fila por día de negocio con aprobaciones visibles. El día es el mismo que da <see cref="DiaDeNegocio.De(DateTime)"/>,
    /// escrito en la forma que PostgreSQL traduce (<c>AT TIME ZONE</c>), para agrupar en la base de datos y no traer una fila
    /// por aprobación.
    /// </summary>
    public static IQueryable<AprobacionesPorDia> ContarPorDia(
        IQueryable<AprobacionDocumento> aprobaciones, IQueryable<Documento> documentos, IReadOnlyList<Guid>? trabajadorIdsVisibles) =>
        from aprobacion in aprobaciones
        join documento in documentos on aprobacion.DocumentoId equals documento.Id
        where documento.TrabajadorId != null
        where trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(documento.TrabajadorId!.Value)
        group aprobacion by TimeZoneInfo.ConvertTimeBySystemTimeZoneId(aprobacion.CreadaEnUtc, DiaDeNegocio.IdZonaHoraria).Date into dia
        select new AprobacionesPorDia(dia.Key, dia.Count());

    /// <summary>Lunes de la semana a la que pertenece la fecha.</summary>
    private static DateOnly InicioSemana(DateOnly fecha) => fecha.AddDays(-(((int)fecha.DayOfWeek + 6) % 7));
}
