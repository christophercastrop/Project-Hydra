using CaeManager.Application.Notificaciones.Queries.ObtenerNotificacionesPendientes;
using CaeManager.Application.Operaciones.ApoyoCartera.Queries;
using CaeManager.Application.Operaciones.IncorporacionCartera.Queries;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios.Queries.ObtenerOperacionesSinPrincipal;
using CaeManager.Application.Common;
using CaeManager.Application.DerechosInteresado;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Notificaciones.Queries.ObtenerAvisosCampana;

/// <summary>
/// Las fuentes del Núcleo que lee la campana de avisos, en un solo despacho: notificaciones del usuario,
/// solicitudes de incorporación a cartera pendientes, propuestas de apoyo recibidas y la alerta de Asignaciones
/// de Operación sin principal. Añade los recuentos de plazos autorizados por D-3.
///
/// <para>
/// Envía por el mediador las mismas cuatro Queries que la campana enviaba una
/// a una, con los mismos argumentos y en el mismo orden, y devuelve sus respuestas sin ampliarlas (de las
/// solicitudes, solo las que la campana mostraba: ver <see cref="AvisosCampanaDto.Solicitudes"/>). Cada una
/// sigue pasando por su pipeline completo y decide su propio Tenant, alcance, cartera y autorización; aquí
/// no se amplía, se cruza ni se filtra nada. Lo que se gana es la operación de acceso a datos: los envíos
/// anidados reentran en la puerta que ya tiene este despacho (<see cref="Common.PuertaAccesoDatos"/>), así que
/// las cuatro comparten una sola espera de puerta y una sola conexión con su contexto RLS firmado, en vez de
/// cuatro. En la misma operación, IAlertasPlazoDerechos comprueba la autoridad del Tenant propietario
/// antes de consultar únicamente los vencimientos abiertos. No se envían datos de la ficha a la campana.
/// Si esta lectura falla, la campana indica que faltan los plazos y conserva los demás avisos.
/// </para>
///
/// <para>
/// Los avisos de revisión normativa no van aquí: son del módulo Outbound y un tipo del Núcleo no puede
/// referenciarlo (ADR-013, lista <c>Modulos-Nucleo-a-Outbound</c>). La campana los sigue pidiendo aparte.
/// </para>
/// </summary>
[AreaDelEncargo("Notificaciones")]
public record ObtenerAvisosCampanaQuery : IRequest<AvisosCampanaDto>;

/// <param name="Notificaciones">Respuesta de <see cref="ObtenerNotificacionesPendientesQuery"/>.</param>
/// <param name="Solicitudes">
/// De la respuesta de <see cref="ObtenerSolicitudesIncorporacionCarteraQuery"/> con <c>SoloPendientes</c>, las
/// pendientes que quien mira puede resolver, y solo si la respuesta es un éxito de Coordinador CAE; vacía en
/// cualquier otro caso. Es el mismo criterio que aplicaba la campana: aquí solo se queda con menos, nunca con más.
/// </param>
/// <param name="Propuestas">Respuesta de <see cref="ObtenerPropuestasApoyoPendientesQuery"/>.</param>
/// <param name="SinPrincipal">Respuesta de <see cref="ObtenerOperacionesSinPrincipalQuery"/>.</param>
public record AvisosCampanaDto(
    IReadOnlyList<NotificacionDto> Notificaciones,
    IReadOnlyList<SolicitudIncorporacionCarteraDto> Solicitudes,
    PropuestasApoyoPendientesDto Propuestas,
    AlertaDePrincipal SinPrincipal)
{
    public AvisosPlazoDerechos PlazosDerechos { get; init; }
    public bool PlazosDerechosNoDisponibles { get; init; }
}

public class ObtenerAvisosCampanaQueryHandler(
    ISender mediador,
    PuertaAccesoDatos puerta,
    IAlertasPlazoDerechos alertasDerechos,
    ILogger<ObtenerAvisosCampanaQueryHandler> logger)
    : IRequestHandler<ObtenerAvisosCampanaQuery, AvisosCampanaDto>
{
    public async Task<AvisosCampanaDto> Handle(ObtenerAvisosCampanaQuery request, CancellationToken cancellationToken)
    {
        // Uno detrás de otro: comparten DbContext y conexión, que no admiten dos operaciones a la vez.
        var notificaciones = await mediador.Send(new ObtenerNotificacionesPendientesQuery(), cancellationToken);
        SiLaPuertaSeCerroCancelar();
        var solicitudes = await mediador.Send(new ObtenerSolicitudesIncorporacionCarteraQuery(SoloPendientes: true), cancellationToken);
        SiLaPuertaSeCerroCancelar();
        var propuestas = await mediador.Send(new ObtenerPropuestasApoyoPendientesQuery(), cancellationToken);
        SiLaPuertaSeCerroCancelar();
        var sinPrincipal = await mediador.Send(new ObtenerOperacionesSinPrincipalQuery(), cancellationToken);

        IReadOnlyList<SolicitudIncorporacionCarteraDto> resolubles = solicitudes.EsExitoso && solicitudes.Valor.EsCoordinadorCae
            ? solicitudes.Valor.Pendientes.Where(s => s.PuedeResolver).ToList()
            : [];

        SiLaPuertaSeCerroCancelar();
        var avisos = new AvisosCampanaDto(notificaciones, resolubles, propuestas, sinPrincipal);
        try
        {
            return avisos with { PlazosDerechos = await alertasDerechos.LeerAsync(cancellationToken) };
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested && !puerta.Cerrada)
        {
            // Las demás fuentes ya comprobaron sus permisos. Nunca reutilizar plazos de una lectura previa.
            logger.LogError("No se pudieron consultar los plazos de derechos del interesado. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return avisos with { PlazosDerechosNoDisponibles = true };
        }
    }

    /// <summary>
    /// Un envío anidado reentra en la puerta sin mirar si se cerró. Despachadas una a una, las fuentes que quedaban
    /// tras cerrarse el circuito terminaban en <see cref="OperationCanceledException"/> sin tocar el DbContext que va
    /// a disponerse; esto lo conserva entre fuente y fuente.
    /// </summary>
    private void SiLaPuertaSeCerroCancelar()
    {
        if (puerta.Cerrada)
            throw new OperationCanceledException("La puerta de acceso a datos se cerró con la campana de avisos cargando.");
    }
}
