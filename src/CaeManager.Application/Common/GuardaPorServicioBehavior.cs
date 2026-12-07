using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Common;

/// <summary>
/// Guarda por servicio del pipeline (DN-21, punto 3, del mapa de flujos de Inbound; B-02b): impide escribir en el Tenant
/// equivocado cuando una misma persona tiene a la vez papel Outbound e Inbound. El papel es el <c>Servicio</c> de la
/// Asignación de Operación seleccionada (<see cref="ICurrentUserService.ObtenerPapelActivoAsync"/>), no un interruptor
/// aparte. Falla cerrado en los dos sentidos:
///
/// <list type="bullet">
/// <item>Un <see cref="IComandoInbound"/> solo pasa en el Tenant de origen o con papel <see cref="PapelActivo.Inbound"/>.
/// Con papel Outbound, por la vía heredada (DelegacionTenant solo es de Outbound) o sin papel, no.</item>
/// <item>Con una operación seleccionada que ya no autoriza (<see cref="PapelActivo.OperacionQueYaNoAutoriza"/>), no pasa
/// ningún comando salvo los de autoservicio, aunque el rol se resolviera un instante antes con la operación vigente.</item>
/// <item>Con papel <see cref="PapelActivo.Inbound"/>, un comando de escritura solo pasa si es <see cref="IComandoInbound"/>
/// o <see cref="IComandoDeAutoservicio"/> (lo que escribe es del propio usuario). Los comandos del Núcleo y de Outbound
/// no llevan marcador de servicio, así que en un contexto Inbound se niegan todos: el incremento que necesite uno lo
/// marca con su motivo.</item>
/// <item>Con el papel de Tenant de origen en un Tenant cuyo Producto Contratado es solo Inbound
/// (<see cref="ICriterioDeOutbound.CierraPorSoloInboundAsync"/>; decisión del 2026-11-18, «Inbound sin Outbound»), un
/// comando del módulo Outbound (<see cref="PeticionDeOutbound"/>) no pasa salvo que sea de autoservicio. Los del Núcleo,
/// de Facturación y de Inbound siguen pasando: ese Tenant administra sus usuarios y opera Inbound.</item>
/// <item>En ese mismo caso, las peticiones (comandos y consultas) de Comunicaciones que no se cierran
/// (<see cref="PeticionDeOutbound.AcotadaAlSoloInbound"/>, D6=a del 2026-11-19) corren con
/// <see cref="AmbitoComunicacionesSoloInbound"/> activo: solo alcanzan los hilos anclados a una Empresa.</item>
/// </list>
///
/// <para>
/// Solo mira comandos (<see cref="ICommandBase"/>): las lecturas las acotan la RLS, el filtro de Tenant y el alcance. No
/// sustituye a <see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/> ni al alcance: responde a «¿es este el
/// papel de esta acción?», no a «¿puede escribir?» ni a «¿ve esta fila?». Una coordenada de contexto no es autoridad: el
/// papel sale de la operación revalidada en la base, nunca del request.
/// </para>
/// </summary>
public sealed class GuardaPorServicioBehavior<TRequest, TResponse>(
    ICurrentUserService currentUserService, ICriterioDeOutbound criterioDeOutbound)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    private static readonly bool EsDeOutbound = PeticionDeOutbound.CerradaAlSoloInbound(typeof(TRequest));
    private static readonly bool EsAcotada = PeticionDeOutbound.AcotadaAlSoloInbound(typeof(TRequest));

    public async Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not ICommandBase)
            return EsAcotada
                ? await SiguienteAcotadaAsync(await currentUserService.ObtenerPapelActivoAsync(), next, cancellationToken)
                : await next(cancellationToken);

        var papel = await currentUserService.ObtenerPapelActivoAsync();
        var esInbound = request is IComandoInbound;
        var esAutoservicio = request is IComandoDeAutoservicio;

        if (CriterioDePapel.ObtenerRechazoDeComando(papel, esInbound, esAutoservicio) is { } rechazo)
            return AutorizacionEscrituraBehavior<TRequest, TResponse>.CrearRespuestaFallo<TResponse>(rechazo);

        if (esInbound)
            return await next(cancellationToken);

        if (EsDeOutbound && !esAutoservicio
            && await criterioDeOutbound.CierraPorSoloInboundAsync(papel, cancellationToken))
            return AutorizacionEscrituraBehavior<TRequest, TResponse>.CrearRespuestaFallo<TResponse>(Error.Crear(
                "Autorizacion.ComandoDeOutboundSinLineaOutbound",
                "Tu organización tiene contratado Valida y no Acredita: esta acción es de Acredita."));

        return EsAcotada ? await SiguienteAcotadaAsync(papel, next, cancellationToken) : await next(cancellationToken);
    }

    /// <summary>
    /// Una petición de Outbound abierta, acotada, al Tenant solo Inbound (<see cref="PeticionDeOutbound.AcotadaAlSoloInbound"/>,
    /// D6=a): corre con <see cref="AmbitoComunicacionesSoloInbound"/> activo si el criterio cierra Outbound a este papel, y
    /// con él inactivo si no, también para no heredar el de una petición que la envía.
    /// </summary>
    private async Task<TResponse> SiguienteAcotadaAsync(
        PapelActivo papel, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        using (AmbitoComunicacionesSoloInbound.Fijar(await criterioDeOutbound.CierraPorSoloInboundAsync(papel, cancellationToken)))
            return await next(cancellationToken);
    }
}
