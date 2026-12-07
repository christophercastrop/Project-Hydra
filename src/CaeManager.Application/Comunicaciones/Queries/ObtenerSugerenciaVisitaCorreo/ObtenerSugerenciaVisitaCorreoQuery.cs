using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciaVisitaCorreo;

/// <summary>Prellena /visitas desde una conversación visible anclada a un Cliente empresarial, con el Centro visible si se ha identificado.</summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerSugerenciaVisitaCorreoQuery(Guid Id) : IRequest<SugerenciaVisitaPrefillDto?>;

public record SugerenciaVisitaPrefillDto(Guid Id, Guid? CentroId, DateOnly? FechaInicio, DateOnly? FechaFin, string Resumen);

public class ObtenerSugerenciaVisitaCorreoQueryHandler(
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerSugerenciaVisitaCorreoQuery, SugerenciaVisitaPrefillDto?>
{
    public async Task<SugerenciaVisitaPrefillDto?> Handle(ObtenerSugerenciaVisitaCorreoQuery request, CancellationToken cancellationToken)
    {
        var sugerencia = await (
            from s in comunicacionesContext.SugerenciasVisitaCorreo
            join m in comunicacionesContext.Mensajes on s.MensajeId equals m.Id
            join c in comunicacionesContext.Conversaciones on m.ConversacionId equals c.Id
            where s.Id == request.Id
            select new { s.Id, s.CentroId, s.FechaInicioSugerida, s.FechaFinSugerida, s.Resumen, c.ClienteId, c.EmpresaId, c.ConexionIntegracionId })
            .FirstOrDefaultAsync(cancellationToken);

        if (sugerencia is null || sugerencia.ClienteId is null || !await alcanceDatos.ConversacionVisibleAsync(
                sugerencia.ClienteId, sugerencia.EmpresaId, sugerencia.ConexionIntegracionId, cancellationToken))
            return null;

        var cartera = new CarteraEnMemoria(alcanceDatos, comoConjunto: false);
        if (!await SugerenciasDeConversacionVisibles.VisitaVisibleAsync(sugerencia.CentroId, cartera, cancellationToken))
            return null;

        return new SugerenciaVisitaPrefillDto(sugerencia.Id, sugerencia.CentroId, sugerencia.FechaInicioSugerida, sugerencia.FechaFinSugerida, sugerencia.Resumen);
    }
}
