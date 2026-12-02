using Microsoft.AspNetCore.SignalR;

namespace CaeManager.Web.Services;

/// <summary>
/// Filtro del hub de Blazor (<c>ComponentHub</c>, en <c>/_blazor</c>) que rechaza un <c>ConnectCircuit</c> en una
/// conexión SignalR que ya tiene un circuito enlazado (OWASP API4:2023; decisión del 2026-12-01 tras la PR #36).
///
/// <para>
/// <b>El hueco.</b> <c>StartCircuit</c> y <c>ResumeCircuit</c> del framework ya rechazan una conexión con circuito y la
/// cortan; <c>ConnectCircuit</c> no lo comprueba: enlaza el circuito pedido y sobrescribe el anterior en los datos de la
/// conexión. El circuito sobrescrito queda marcado como conectado a esa conexión, pero al cerrarse ella el framework solo
/// desconecta el último, así que los anteriores nunca pasan a la caché de desconectados ni caducan. Con una sola conexión
/// —que es lo que cuenta <see cref="LimitadorConexionesBlazor"/>— un usuario autenticado podía retener circuitos en
/// memoria sin límite.
/// </para>
///
/// <para>
/// <b>Cómo.</b> Sin estado propio: la marca vive en <see cref="HubCallerContext.Items"/>, que es de la conexión y muere con
/// ella. Se marca cuando <c>StartCircuit</c>, <c>ConnectCircuit</c> o <c>ResumeCircuit</c> enlazan un circuito (devuelven un
/// identificador o <c>true</c>), no al intentarlo: si la reconexión devuelve <c>false</c>, el cliente puede reanudar en la
/// misma conexión. Comprobar y marcar no compite consigo mismo porque el hub ejecuta una invocación a la vez por conexión
/// (<see cref="OpcionesCircuitosBlazor.InvocacionesParalelasPorCliente"/>). El rechazo hace lo que el framework en
/// <c>StartCircuit</c>: corta la conexión; además devuelve <c>false</c> sin llegar al hub. Un cliente legítimo nunca lo
/// provoca.
/// </para>
/// </summary>
public sealed class FiltroUnCircuitoPorConexion : IHubFilter
{
    public const string IniciarCircuito = "StartCircuit";
    public const string ConectarCircuito = "ConnectCircuit";
    public const string ReanudarCircuito = "ResumeCircuit";

    private static readonly object ClaveCircuitoEnlazado = new();

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext contextoInvocacion,
        Func<HubInvocationContext, ValueTask<object?>> siguiente)
    {
        var metodo = contextoInvocacion.HubMethodName;
        var conexion = contextoInvocacion.Context;

        if (metodo == ConectarCircuito && conexion.Items.ContainsKey(ClaveCircuitoEnlazado))
        {
            contextoInvocacion.ServiceProvider.GetService<ILoggerFactory>()?
                .CreateLogger(typeof(FiltroUnCircuitoPorConexion).FullName!)
                .LogWarning(
                    "Rechazado un segundo enlace de circuito en la conexión {ConnectionId} de /_blazor; se corta la conexión",
                    conexion.ConnectionId);
            conexion.Abort();
            return false;
        }

        var resultado = await siguiente(contextoInvocacion);

        if (EnlazaCircuito(metodo, resultado))
            conexion.Items[ClaveCircuitoEnlazado] = true;

        return resultado;
    }

    private static bool EnlazaCircuito(string metodo, object? resultado) => metodo switch
    {
        ConectarCircuito => resultado is true,
        IniciarCircuito or ReanudarCircuito => resultado is string { Length: > 0 },
        _ => false,
    };
}
