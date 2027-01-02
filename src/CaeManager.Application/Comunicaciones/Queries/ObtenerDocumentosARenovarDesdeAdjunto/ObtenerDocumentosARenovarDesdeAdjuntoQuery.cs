using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.ActualizarDocumentoDesdeAdjunto;
using CaeManager.Application.Documentos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerDocumentosARenovarDesdeAdjunto;

/// <summary>
/// Un Documento vigente que el adjunto puede renovar, con lo que lo distingue de los otros. <paramref name="Version"/> vuelve con la
/// elección: si otra persona lo cambia entretanto, la renovación es un conflicto.
/// </summary>
public record DocumentoARenovarDto(
    Guid Id, DateOnly FechaEmision, EstadoVigenciaDocumento EstadoVigencia, DateOnly? FechaVencimiento, DateTime CreadoEnUtc, Guid Version);

/// <summary>
/// Los Documentos vigentes entre los que la persona elige cuál renueva el adjunto, cuando
/// <see cref="ActualizarDocumentoDesdeAdjuntoCommand"/> responde
/// <see cref="ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoVariosVigentes"/>. Mira el hilo y el destino con el mismo
/// alcance que él. El rol es otra puerta: aquí, la lista de <see cref="AccesoATriage"/>, que incluye a quien solo consulta;
/// allí, la autorización de escritura de los Commands. Lo que no se alcanza, lo que no existe y un adjunto
/// ya resuelto dan la misma lista vacía. La
/// elección no autoriza nada: el alta vuelve a comprobar que el Documento es de ese destino y ese tipo.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record ObtenerDocumentosARenovarDesdeAdjuntoQuery(Guid AdjuntoId, Guid TipoDocumentoId, Guid? TrabajadorId, Guid? EmpresaId)
    : IRequest<IReadOnlyList<DocumentoARenovarDto>>
{
    public bool GeneralConfirmado { get; init; }
}

public class ObtenerDocumentosARenovarDesdeAdjuntoQueryHandler(
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
    IDocumentosQueryContext documentosContext)
    : IRequestHandler<ObtenerDocumentosARenovarDesdeAdjuntoQuery, IReadOnlyList<DocumentoARenovarDto>>
{
    public async Task<IReadOnlyList<DocumentoARenovarDto>> Handle(
        ObtenerDocumentosARenovarDesdeAdjuntoQuery request, CancellationToken cancellationToken)
    {
        var origen = await RepartoAdjuntos.ObtenerAsync(comunicacionesContext, request.AdjuntoId, cancellationToken);
        if (origen is not { Estado: EstadoRepartoAdjunto.Pendiente } || !await origen.AlcanzableAsync(alcanceDatos, currentUserService, cancellationToken))
            return [];

        var destinoEnCartera = (request.TrabajadorId, request.EmpresaId) switch
        {
            ({ } trabajadorId, null) => await alcanceDatos.TrabajadorVisibleAsync(trabajadorId, cancellationToken),
            (null, { } empresaId) => await alcanceDatos.EmpresaParaGestionVisibleAsync(empresaId, cancellationToken),
            _ => false
        };
        if (!destinoEnCartera) return [];

        var candidatos = await DocumentoARenovar.CandidatosAsync(
            documentosContext, request.TipoDocumentoId, request.TrabajadorId, request.EmpresaId, request.GeneralConfirmado, cancellationToken);
        if (candidatos is null) return [];

        return [.. DocumentoARenovar.Vigentes(candidatos, DiaDeNegocio.Hoy())
            .Select(c => new DocumentoARenovarDto(c.Id, c.FechaEmision, c.EstadoVigencia, c.FechaVencimiento, c.CreadoEnUtc, c.Version))];
    }
}
