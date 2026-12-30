using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Inbound.Comercial;

/// <summary>
/// Puerta por producto del pipeline (ADR-013 § 4.5, M-10 y N-5; ratificada el 2026-12-10 para R2-02): un
/// <see cref="IComandoInbound"/> (los comandos de escritura del lado del Tenant TCE) solo pasa si el Tenant activo, como
/// Tenant beneficiario, tiene un Producto Contratado de la línea Inbound vigente, con el criterio de
/// <see cref="LineaInboundVigenteQuery"/> (<see cref="LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync"/>). Responde a
/// «¿tiene este Tenant contratado lo que se pide?», no a «¿es este el papel?»
/// (<see cref="GuardaPorServicioBehavior{TRequest,TResponse}"/>) ni a «¿tiene esta capacidad?» (la autoridad de cada
/// handler, que sigue siendo la suya).
///
/// <para>
/// Solo mira el marcador: los comandos del lado del Tenant TEC, los del plano de Plataforma (la línea Inbound misma, bajo
/// Sesión Privilegiada de Aprovisionamiento) y las Queries no lo llevan y pasan sin leer la base. Las páginas de Inbound
/// siguen abriéndose por URL directa (DECISION_LOG del 2026-11-24): lo que se cierra es la escritura. No mira al actor:
/// vale igual para el Tenant de origen, para un Operador CAE externo con papel Inbound y para un Encargo de
/// administración, porque el Tenant activo es el Tenant beneficiario de la petición.
/// </para>
///
/// <para>
/// Falla cerrado: sin Tenant activo, se deniega; una excepción al leer se propaga. Sus dependencias de lectura se
/// resuelven solo cuando llega un <see cref="IComandoInbound"/>, como en <see cref="LimiteTenantTecBehavior{TRequest,TResponse}"/>:
/// el behavior se construye para cada petición de cada contenedor que llama a <c>AddApplication()</c>. Corre antes de
/// <see cref="ElevacionEscrituraAprovisionamientoBehavior{TRequest,TResponse}"/>, así que lee la línea con el rol de la
/// petición, bajo la política <c>aislamiento_tenant</c> de <c>ProductosContratados</c>. No toca la RLS.
/// </para>
///
/// <para>
/// <b>La salida de portería no pasa por la puerta</b> (<see cref="RegistrarSalidaCommand"/> y <see cref="RegistrarSalidaManualCommand"/>, O0-3, DECISION_LOG del
/// 2026-11-25: «Sí, siempre puede salir»). Con una entrada abierta, la salida se registra siempre, también después de la
/// baja de la línea; si la puerta la negara, la bitácora de quién está dentro quedaría con la entrada abierta para siempre.
/// Su handler conserva sus guardas y solo registra una salida, así que no abre ningún acceso nuevo: exige la capacidad, un
/// Centro autorizado y una entrada abierta. La vía manual exige la entrada exacta seleccionada en portería.
/// La vía con QR exige una credencial verificable del mismo Trabajador y Tenant TEC y, si solo vale para salir,
/// que esa entrada abierta sea de esa misma credencial.
/// </para>
///
/// <para>
/// El error es una denegación del pipeline (<c>Autorizacion.…</c>, 403 en los endpoints que lo distinguen) con el texto de
/// usuario ya existente de <see cref="CriterioDePapel.MensajeContextoNoEsDeValida"/>, sin jerga interna (D2 del
/// 2026-11-19).
/// </para>
/// </summary>
public sealed class PuertaLineaInboundBehavior<TRequest, TResponse>(IServiceProvider servicios)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not IComandoInbound || request is RegistrarSalidaCommand or RegistrarSalidaManualCommand { RectificarEntradaErronea: false })
            return await next(cancellationToken);

        if (servicios.GetRequiredService<ITenantActual>().TenantId is not { } tenantId)
            return Denegar();

        var ahora = servicios.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        if (!await LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(
                servicios.GetRequiredService<ILineaInboundQueryContext>(), tenantId, ahora, cancellationToken))
            return Denegar();

        // residual: la puerta garantiza que la línea Inbound esté vigente al admitir el comando, como cualquier guarda de
        // autorización del pipeline; no la vuelve a mirar en el handler ni la bloquea. Un comando admitido justo antes de que se
        // confirme la baja de la línea puede terminar, salvo que su handler vuelva a comprobar la línea; la baja rige para todo
        // comando que se admita después (ronda 1 de Codex, #487).
        return await next(cancellationToken);
    }

    private static TResponse Denegar() =>
        AutorizacionEscrituraBehavior<TRequest, TResponse>.CrearRespuestaFallo<TResponse>(ErroresPuertaLineaInbound.SinLineaInbound);
}

/// <summary>El rechazo de <see cref="PuertaLineaInboundBehavior{TRequest,TResponse}"/>.</summary>
public static class ErroresPuertaLineaInbound
{
    public static readonly Error SinLineaInbound = Error.Crear(
        "Autorizacion.ComandoInboundSinLineaInbound", CriterioDePapel.MensajeContextoNoEsDeValida);
}
