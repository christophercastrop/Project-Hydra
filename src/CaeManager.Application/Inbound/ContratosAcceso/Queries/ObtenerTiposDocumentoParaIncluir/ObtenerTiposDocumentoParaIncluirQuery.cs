using CaeManager.Application.Centros;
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
/// Devuelve nulo si no se puede gestionar el contrato (o, en el alta, el Centro) y una lista vacía si no hay tipos elegibles.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerTiposDocumentoParaIncluirQuery(Guid ContratoAccesoId) : IRequest<IReadOnlyList<TipoDocumentoParaIncluirDto>?>
{
    /// <summary>El Centro del contrato que se está dando de alta. Con él no hay contrato guardado que comprobar.</summary>
    public Guid? CentroDelAltaId { get; private init; }

    public static ObtenerTiposDocumentoParaIncluirQuery ParaElAltaEn(Guid centroId) => new(Guid.Empty) { CentroDelAltaId = centroId };
}

public sealed record TipoDocumentoParaIncluirDto(Guid Id, string Nombre, AmbitoAplicacion AmbitoAplicacion, bool AdmiteTolerancia);

public class ObtenerTiposDocumentoParaIncluirQueryHandler(
    IContratosAccesoQueryContext contratosContext, ITiposDocumentoQueryContext tiposContext,
    ICentrosQueryContext centrosContext, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerTiposDocumentoParaIncluirQuery, IReadOnlyList<TipoDocumentoParaIncluirDto>?>
{
    public async Task<IReadOnlyList<TipoDocumentoParaIncluirDto>?> Handle(
        ObtenerTiposDocumentoParaIncluirQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;

        if (!await (request.CentroDelAltaId is { } centroId
                ? CentroGestionableAsync(centroId, cancellationToken) : ContratoAjustableAsync(request.ContratoAccesoId, cancellationToken)))
            return null;

        return await tiposContext.TiposDocumento.AsNoTracking()
            .Where(t => !t.Archivado && (t.AmbitoAplicacion == AmbitoAplicacion.Empresa
                || t.AmbitoAplicacion == AmbitoAplicacion.Trabajador || t.AmbitoAplicacion == AmbitoAplicacion.Vehiculo))
            .OrderBy(t => t.Orden).ThenBy(t => t.Nombre).ThenBy(t => t.Id)
            .Select(t => new TipoDocumentoParaIncluirDto(t.Id, t.Nombre, t.AmbitoAplicacion,
                ReglaToleranciaRequisito.AdmiteTolerancia(t.Grupo, t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud)))
            .ToListAsync(cancellationToken);
    }

    private async Task<bool> ContratoAjustableAsync(Guid contratoId, CancellationToken cancellationToken)
    {
        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == contratoId, cancellationToken);
        return contrato is not null
            && await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            && contrato.EstadoEfectivo is not (EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado);
    }

    private async Task<bool> CentroGestionableAsync(Guid centroId, CancellationToken cancellationToken)
    {
        var clienteEmpresarialId = await centrosContext.Centros.AsNoTracking()
            .Where(c => c.Id == centroId && !c.EstaEliminado).Select(c => (Guid?)c.ClienteId).FirstOrDefaultAsync(cancellationToken);
        return clienteEmpresarialId is { } cliente && await alcanceDatos.CentroVisibleAsync(centroId, cancellationToken)
            && await ContratoAccesoAutorizacion.GestionableAsync(cliente, alcanceDatos, cancellationToken);
    }
}
