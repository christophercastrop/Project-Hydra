using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;

/// <summary>
/// Tipos del catálogo del Tenant TCE para incluir un requisito en el contrato de acceso.
/// Devuelve nulo si no se puede gestionar el contrato y una lista vacía si no hay tipos elegibles.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerTiposDocumentoParaIncluirQuery(Guid ContratoAccesoId) : IRequest<IReadOnlyList<TipoDocumentoParaIncluirDto>?>;

public sealed record TipoDocumentoParaIncluirDto(Guid Id, string Nombre, AmbitoAplicacion AmbitoAplicacion, bool AdmiteTolerancia);

public class ObtenerTiposDocumentoParaIncluirQueryHandler(
    IContratosAccesoQueryContext contratosContext, ITiposDocumentoQueryContext tiposContext,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerTiposDocumentoParaIncluirQuery, IReadOnlyList<TipoDocumentoParaIncluirDto>?>
{
    public async Task<IReadOnlyList<TipoDocumentoParaIncluirDto>?> Handle(
        ObtenerTiposDocumentoParaIncluirQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;

        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return null;
        if (contrato.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado)
            return null;

        return await tiposContext.TiposDocumento.AsNoTracking()
            .Where(t => !t.Archivado && (t.AmbitoAplicacion == AmbitoAplicacion.Empresa
                || t.AmbitoAplicacion == AmbitoAplicacion.Trabajador || t.AmbitoAplicacion == AmbitoAplicacion.Vehiculo))
            .OrderBy(t => t.Orden).ThenBy(t => t.Nombre).ThenBy(t => t.Id)
            .Select(t => new TipoDocumentoParaIncluirDto(t.Id, t.Nombre, t.AmbitoAplicacion,
                ReglaToleranciaRequisito.AdmiteTolerancia(t.Grupo, t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud)))
            .ToListAsync(cancellationToken);
    }
}
