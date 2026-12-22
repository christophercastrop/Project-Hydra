using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerRespuestaSugerida;

[AreaDelEncargo("Comunicaciones")]
public record ObtenerRespuestaSugeridaQuery(Guid ConversacionId) : IRequest<RespuestaSugeridaDto?>;

public record RespuestaSugeridaDto(
    Guid Id, Guid ConversacionId, Guid MensajeOrigenId, OrigenRespuestaSugerida Origen, Guid? MacroId, string Texto,
    EstadoRespuestaSugerida Estado, Guid GeneradaPorUsuarioId, DateTime GeneradaEnUtc);

/// <summary>
/// Sugerencia activa de una conversación, o null. Consulta aparte del detalle, como las notas internas: es un borrador del
/// equipo y su audiencia es la de <see cref="IPoliticaNotaInterna"/>, más estrecha que la del hilo. Se deniega con null,
/// igual que un hilo sin sugerencia: la respuesta no delata si la hay.
///
/// <para>
/// Soporte TALVEG en una Sesión Privilegiada no la recibe, aunque esa política le deje leer la nota interna: es contenido de
/// un borrador dirigido a un tercero y <c>cae_app_soporte</c> no tiene concesión sobre la tabla. Se decide aquí, sin tocarla:
/// mejor un null que un 500 por un 42501.
/// </para>
///
/// <para>
/// El acceso se decide con las anclas que el hilo tiene en la base, no con la conversación que el circuito ya rastree, y en la
/// misma instantánea en la que se lee la sugerencia (<see cref="LecturaConVisibilidad"/>).
/// </para>
/// </summary>
public class ObtenerRespuestaSugeridaQueryHandler(
    IComunicacionesQueryContext comunicaciones,
    IAlcanceDatosService alcanceDatos,
    IPoliticaNotaInterna politicaNotaInterna,
    ISesionPrivilegiadaActual sesionPrivilegiadaActual,
    LecturaConVisibilidad lecturaConVisibilidad)
    : IRequestHandler<ObtenerRespuestaSugeridaQuery, RespuestaSugeridaDto?>
{
    public Task<RespuestaSugeridaDto?> Handle(ObtenerRespuestaSugeridaQuery request, CancellationToken cancellationToken) =>
        lecturaConVisibilidad.EjecutarAsync(dentro => LeerAsync(request.ConversacionId, dentro), sinAcceso: null, cancellationToken);

    private async Task<RespuestaSugeridaDto?> LeerAsync(Guid conversacionId, CancellationToken cancellationToken)
    {
        if (await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is not null)
            return null;

        if (!await politicaNotaInterna.PuedeLeerAsync(cancellationToken))
            return null;

        if (!await RepartoAdjuntos.ConversacionVisibleAsync(comunicaciones, alcanceDatos, conversacionId, cancellationToken))
            return null;

        return await comunicaciones.RespuestasSugeridas
            .Where(r => r.ConversacionId == conversacionId &&
                        (r.Estado == EstadoRespuestaSugerida.Propuesta || r.Estado == EstadoRespuestaSugerida.SinRevisar))
            .Select(r => new RespuestaSugeridaDto(
                r.Id, r.ConversacionId, r.MensajeOrigenId, r.Origen, r.MacroId, r.Texto, r.Estado, r.GeneradaPorUsuarioId, r.GeneradaEnUtc))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
