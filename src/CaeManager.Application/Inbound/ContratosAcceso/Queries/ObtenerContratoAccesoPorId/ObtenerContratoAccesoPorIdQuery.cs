using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;

[AreaDelEncargo("ContratosAcceso")]
public record ObtenerContratoAccesoPorIdQuery(Guid Id) : IRequest<ContratoAccesoDto?>
{
    public bool IncluirActividades { get; init; }
}

/// <summary>
/// Mismo criterio de alcance que <c>ObtenerProyectoPorIdQuery</c>: el contrato existe para quien ve su Cliente
/// empresarial (<see cref="ContratoAccesoAutorizacion"/>); fuera de ese alcance responde null, igual que si no existiera.
/// </summary>
public class ObtenerContratoAccesoPorIdQueryHandler(
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, IPoliticaNotaInterna politicaNotaInterna, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerContratoAccesoPorIdQuery, ContratoAccesoDto?>
{
    public async Task<ContratoAccesoDto?> Handle(ObtenerContratoAccesoPorIdQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        var contrato = await contratosContext.ContratosAcceso
            .AsNoTracking()
            .Include(c => c.Participaciones)
            .FirstOrDefaultAsync(c => c.Id == request.Id, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return null;

        var conNotaInterna = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        var ficha = ContratoAccesoDto.Desde(contrato, hoy, conNotaInterna);
        if (!request.IncluirActividades) return ficha;

        var actividades = await contratosContext.ActividadesContrato
            .Where(a => a.ContratoAccesoId == contrato.Id)
            .Select(a => new ActividadContratoDto(a.Id, a.ActividadId,
                a.VigenteDesde.HasValue && a.VigenteDesde.Value > contrato.FechaInicio ? a.VigenteDesde.Value : contrato.FechaInicio,
                a.VigenteHasta, a.CerradaEnUtc != null && a.VigenteHasta == null, a.Version))
            .ToListAsync(cancellationToken);

        return ficha with { Actividades = actividades.OrderBy(a => a.PrimerDia).ThenBy(a => a.Id).ToArray() };
    }
}
