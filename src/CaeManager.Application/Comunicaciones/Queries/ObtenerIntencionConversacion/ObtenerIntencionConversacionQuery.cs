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
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerIntencionConversacionQuery, IntencionConversacionDto?>
{
    public async Task<IntencionConversacionDto?> Handle(ObtenerIntencionConversacionQuery request, CancellationToken cancellationToken)
    {
        // Las anclas que deciden la visibilidad y la intención que se devuelve salen de la misma sentencia, así que son del
        // mismo instante. Sin seguimiento, y no por los repositorios de los Commands: si el circuito ya tiene rastreado el
        // hilo o su intención, EF devolvería las anclas o la confirmación anteriores y no las de la base.
        var hilo = await (
            from c in comunicacionesContext.Conversaciones
            join i in comunicacionesContext.IntencionesConversacion on c.Id equals i.ConversacionId
            where c.Id == request.ConversacionId
            // ClienteId es deuda terminológica del ancla a la Empresa en posición de Cliente empresarial.
            select new { AnclaCliente = c.ClienteId, c.EmpresaId, c.ConexionIntegracionId, Intencion = i })
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
        if (hilo is null || !await alcanceDatos.ConversacionVisibleAsync(
            hilo.AnclaCliente, hilo.EmpresaId, hilo.ConexionIntegracionId, cancellationToken)) return null;
        var intencion = hilo.Intencion;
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
