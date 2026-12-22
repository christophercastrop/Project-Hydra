using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;

public record IntencionConversacionDto(IntencionCae IntencionActual, IntencionCae IntencionPropuesta,
    ConfianzaIntencion Confianza, bool ConfirmadaPorPersona, TipoEntidadIntencion? TipoEntidadPropuesta, Guid? EntidadPropuestaId)
{
    public bool CambiadaPorPersona => ConfirmadaPorPersona && IntencionActual != IntencionPropuesta;

    public static IntencionConversacionDto Desde(IntencionConversacion intencion, bool entidadVisible) =>
        new(intencion.IntencionActual, intencion.IntencionPropuesta, intencion.Confianza, intencion.ConfirmadaPorPersona,
            entidadVisible ? intencion.TipoEntidadPropuesta : null, entidadVisible ? intencion.EntidadPropuestaId : null);
}

[AreaDelEncargo("Comunicaciones")]
public record ObtenerIntencionConversacionQuery(Guid ConversacionId) : IRequest<IntencionConversacionDto?>;

public class ObtenerIntencionConversacionQueryHandler(
    IConversacionRepository conversaciones, IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerIntencionConversacionQuery, IntencionConversacionDto?>
{
    public async Task<IntencionConversacionDto?> Handle(ObtenerIntencionConversacionQuery request, CancellationToken cancellationToken)
    {
        var conversacion = await conversaciones.ObtenerPorIdAsync(request.ConversacionId, cancellationToken);
        // ClienteId es deuda terminológica del ancla a la Empresa en posición de Cliente empresarial.
        if (conversacion is null || !await alcanceDatos.ConversacionVisibleAsync(conversacion.ClienteId,
            conversacion.EmpresaId, conversacion.ConexionIntegracionId, cancellationToken)) return null;
        // Sin seguimiento, y no por el repositorio de los Commands: si el circuito ya la tiene rastreada, EF devolvería la
        // confirmación anterior y no la de la base.
        var intencion = await comunicacionesContext.IntencionesConversacion
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.ConversacionId == request.ConversacionId, cancellationToken);
        if (intencion is null) return null;
        var entidadVisible = intencion.EntidadPropuestaId is { } entidadId && intencion.TipoEntidadPropuesta switch
        {
            TipoEntidadIntencion.Trabajador => await alcanceDatos.TrabajadorVisibleAsync(entidadId, cancellationToken),
            TipoEntidadIntencion.Empresa => await alcanceDatos.EmpresaParaGestionVisibleAsync(entidadId, cancellationToken),
            TipoEntidadIntencion.Centro => await alcanceDatos.CentroParaGestionVisibleAsync(entidadId, cancellationToken),
            TipoEntidadIntencion.TipoDocumento => true,
            _ => false
        };
        return IntencionConversacionDto.Desde(intencion, entidadVisible);
    }
}
