using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciaVisitaCorreo;

/// <summary>Prellena /visitas desde una sugerencia cuyo Cliente empresarial y cuyo Centro, si se ha identificado, son visibles.</summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerSugerenciaVisitaCorreoQuery(Guid Id) : IRequest<SugerenciaVisitaPrefillDto?>;

public record SugerenciaVisitaPrefillDto(Guid Id, Guid? CentroId, DateOnly? FechaInicio, DateOnly? FechaFin, string Resumen);

public class ObtenerSugerenciaVisitaCorreoQueryHandler(
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerSugerenciaVisitaCorreoQuery, SugerenciaVisitaPrefillDto?>
{
    public async Task<SugerenciaVisitaPrefillDto?> Handle(ObtenerSugerenciaVisitaCorreoQuery request, CancellationToken cancellationToken)
    {
        // Conserva la comprobación del Cliente empresarial del hilo y aplica el mismo recorte de Centro que el detalle.
        var sugerencia = await (
            from s in comunicacionesContext.SugerenciasVisitaCorreo
            join m in comunicacionesContext.Mensajes on s.MensajeId equals m.Id
            join c in comunicacionesContext.Conversaciones on m.ConversacionId equals c.Id
            where s.Id == request.Id
            select new { s.Id, s.CentroId, s.FechaInicioSugerida, s.FechaFinSugerida, s.Resumen, c.ClienteId })
            .FirstOrDefaultAsync(cancellationToken);

        if (sugerencia is null) return null;

        if (sugerencia.ClienteId is null || !await alcanceDatos.ClienteVisibleAsync(sugerencia.ClienteId.Value, cancellationToken))
            return null;

        var cartera = new CarteraEnMemoria(alcanceDatos, comoConjunto: false);
        if (!await SugerenciasDeConversacionVisibles.VisitaVisibleAsync(sugerencia.CentroId, cartera, cancellationToken))
            return null;

        return new SugerenciaVisitaPrefillDto(sugerencia.Id, sugerencia.CentroId, sugerencia.FechaInicioSugerida, sugerencia.FechaFinSugerida, sugerencia.Resumen);
    }
}
