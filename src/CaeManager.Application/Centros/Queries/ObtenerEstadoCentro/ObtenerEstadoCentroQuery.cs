using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerEstadoCentro;

/// <summary>
/// Respalda el badge de cumplimiento y su desglose en el Context Workspace de Centro (ver CalculoEstadoCentroService).
/// Devuelve <c>null</c> si el Centro no existe en el ámbito de quien consulta o no es visible, sin distinguir cuál.
/// </summary>
[AreaDelEncargo("Centros")]
public record ObtenerEstadoCentroQuery(Guid CentroId) : IRequest<EstadoCentroDto?>;

/// <param name="CumplimientoPorcentaje">
/// Mismo cálculo que <c>CentroListaDto.CumplimientoPorcentaje</c> (D-17): <c>null</c> cuando no hay ningún
/// Trabajador×TipoDocumento obligatorio aplicable, es decir, no se ha medido nada. La UI lo usa para rotular
/// «Sin datos» en vez de «Vigente» (<c>EstadoCentroUi.Texto(estado, cumplimiento)</c>).
/// </param>
public record EstadoCentroDto(EstadoCentro Estado, IReadOnlyList<CausaEstadoCentroDto> Causas, int? CumplimientoPorcentaje);

/// <param name="PendienteEnPlataforma">El documento vale, pero está sin subir o sin validar en la plataforma CAE del Centro.</param>
/// <param name="BloqueaAcceso">Solo con <paramref name="PendienteEnPlataforma"/>: el Centro marca el tipo «bloquea el acceso», así que el Pendiente bloquea a personas (no al Centro: <paramref name="Bloqueante"/> sigue falso).</param>
public record CausaEstadoCentroDto(string Descripcion, EstadoDocumento? Estado, bool Bloqueante, bool PendienteEnPlataforma = false, bool BloqueaAcceso = false);

public class ObtenerEstadoCentroQueryHandler(
    ICalculoEstadoCentroService calculoEstadoCentro, ICentrosQueryContext centrosContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerEstadoCentroQuery, EstadoCentroDto?>
{
    public async Task<EstadoCentroDto?> Handle(ObtenerEstadoCentroQuery request, CancellationToken cancellationToken)
    {
        // Con alcance total, CentroVisibleAsync admite cualquier id: que exista lo decide el filtro global de Tenant y eliminados.
        if (!await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken)
            || !await centrosContext.Centros.AnyAsync(c => c.Id == request.CentroId, cancellationToken))
            return null;

        var resultados = await calculoEstadoCentro.CalcularAsync([request.CentroId], cancellationToken);
        if (!resultados.TryGetValue(request.CentroId, out var resultado))
            return null;

        var cumplimiento = await calculoEstadoCentro.CalcularCumplimientoAsync([request.CentroId], cancellationToken);

        return new EstadoCentroDto(
            resultado.Estado,
            resultado.Causas.Select(c => new CausaEstadoCentroDto(c.Descripcion, c.Estado, c.Bloqueante, c.PendienteEnPlataforma, c.BloqueaAcceso)).ToList(),
            cumplimiento.TryGetValue(request.CentroId, out var fraccion) ? fraccion.Porcentaje : null);
    }
}
