using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

/// <summary>
/// Los veredictos que siguen sin aplicarse <see cref="CerrarVeredictoInboundCommand.Espera"/> después de acabar su plazo de
/// Deshacer, de los contratos en la Asignación de Cartera de quien pregunta: los que puede intentar cerrar
/// <see cref="CerrarVeredictoInboundCommand"/>, con la misma autoridad y también vacía bajo impersonación. Lee solo del Tenant TCE:
/// ni el sujeto ni el archivo, que son del otro Tenant, ni el motivo de un rechazo. No dice quién puede cerrar cada uno, porque
/// eso depende de una lectura que deja traza en el Tenant TEC: lo decide el Command.
/// </summary>
/// <param name="Tramos">De cuántos tramos de <see cref="Tramo"/> se traen las más antiguas.</param>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerVeredictosSinAplicarInboundQuery(int Tramos = 1) : IRequest<VeredictosSinAplicarInboundDto>
{
    public const int Tramo = 20;

    /// <summary>Más no caben en una lectura; al cerrar las primeras salen las siguientes.</summary>
    public const int MaximoTramos = 25;
}

/// <param name="Veredictos">Los más antiguos, los tramos pedidos.</param>
/// <param name="Total">Todos, también los que no caben.</param>
public record VeredictosSinAplicarInboundDto(IReadOnlyList<VeredictoSinAplicarInboundDto> Veredictos, int Total);

/// <param name="Centro">Null si se eliminó: la decisión sigue ahí y se puede cerrar.</param>
/// <param name="RegistradoPor">Null si la cuenta ya no se ve desde el Tenant activo.</param>
public record VeredictoSinAplicarInboundDto(
    Guid Id, string? Centro, string TipoDocumento, TipoVeredictoInbound Tipo, string? RegistradoPor, DateTime RegistradoEnUtc);

public class ObtenerVeredictosSinAplicarInboundQueryHandler(
    IAutorizacionInbound autorizacionInbound,
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IActorAuditoria actorAuditoria,
    IVeredictosInboundQueryContext veredictosContext,
    ITiposDocumentoQueryContext tiposContext,
    ICentrosQueryContext centrosContext,
    IDirectorioUsuariosService directorio,
    TimeProvider reloj)
    : IRequestHandler<ObtenerVeredictosSinAplicarInboundQuery, VeredictosSinAplicarInboundDto>
{
    public async Task<VeredictosSinAplicarInboundDto> Handle(
        ObtenerVeredictosSinAplicarInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || await GuardaD12.HayImpersonacionAsync(actorAuditoria))
            return new([], 0);

        // Como la cola de validación: cada petición, con la cartera de ahora y no con la que recuerde el circuito.
        (alcanceDatos as IInvalidadorAlcance)?.Invalidar();
        var cuantas = Math.Clamp(request.Tramos, 1, ObtenerVeredictosSinAplicarInboundQuery.MaximoTramos) * ObtenerVeredictosSinAplicarInboundQuery.Tramo;
        var limite = reloj.GetUtcNow().UtcDateTime - CerrarVeredictoInboundCommand.Espera;
        var legibles = await LecturaInboundAutoridad.LegiblesAsync(contratosContext.ContratosAcceso, alcanceDatos, currentUser, cancellationToken);
        var sinAplicar =
            from v in veredictosContext.VeredictosInbound
            where v.Estado == EstadoVeredictoInbound.EnVentana && v.EfectivoDesdeUtc <= limite
            join c in legibles on v.ContratoAccesoId equals c.Id
            select new { Veredicto = v, c.CentroId };

        var filas = await (
            from s in sinAplicar
            join c in centrosContext.Centros on s.CentroId equals c.Id into centros
            from centro in centros.DefaultIfEmpty()
            join tipo in tiposContext.TiposDocumento on s.Veredicto.TipoDocumentoId equals tipo.Id
            orderby s.Veredicto.RegistradoEnUtc, s.Veredicto.Id
            select new
            {
                s.Veredicto.Id,
                Centro = centro == null ? null : centro.Nombre,
                TipoDocumento = tipo.Nombre,
                s.Veredicto.Tipo,
                s.Veredicto.RegistradoPorUsuarioId,
                s.Veredicto.RegistradoEnUtc
            })
            .Take(cuantas)
            .ToListAsync(cancellationToken);
        if (filas.Count == 0)
            return new([], 0);

        var total = filas.Count < cuantas ? filas.Count : await sinAplicar.CountAsync(cancellationToken);
        var nombres = await directorio.ObtenerNombresVisiblesAsync([.. filas.Select(f => f.RegistradoPorUsuarioId).Distinct()], cancellationToken);
        return new(
            [.. filas.Select(f => new VeredictoSinAplicarInboundDto(
                f.Id, f.Centro, f.TipoDocumento, f.Tipo, nombres.GetValueOrDefault(f.RegistradoPorUsuarioId), f.RegistradoEnUtc))],
            total);
    }
}
