using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="IDecisorAsignacionTrabajadorTce" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tce_decidir_asignacion(uuid, uuid, boolean, boolean)</c> y no por EF:
/// la asignación es del Tenant TEC y la RLS la oculta a la conexión del Tenant TCE. Los cuatro parámetros van interpolados
/// como parámetros de la consulta, no como texto. Corre en la conexión y la transacción del contexto, así que entra en la
/// transacción de quien llama, que escribe la auditoría en ella. Mismo patrón que <see cref="DecisorContratoAccesoTecEnBase"/>:
/// traduce 42501 a <see cref="RespuestaDecisionAsignacion.Denegado"/> (la transacción queda abortada en PostgreSQL; quien
/// llama devuelve un fallo y <c>ITransaccionDeComando</c> la deshace) y cualquier otro error se propaga.
/// </remarks>
public class DecisorAsignacionTrabajadorTceEnBase(CaeManagerDbContext dbContext) : IDecisorAsignacionTrabajadorTce
{
    public async Task BloquearCarteraAsync(Guid usuarioId, CancellationToken cancellationToken = default)
    {
        // En el Tenant de origen el Coordinador CAE puede decidir por la cartera de su equipo
        // (AlcanceDatosService.ObtenerCarteraParaCoordinadorAsync). Se ordenan juntas las claves conocidas.
        // EditarUsuarioCommand bloquea solo la cuenta editada. Si se incorpora después de esta
        // consulta, su clave falta aquí y puede aportar cartera en la relectura del ámbito efectivo.
        // Repetir la consulta no estabiliza el equipo y añadir claves menores con las mayores ya
        // tomadas puede provocar un interbloqueo.
        var equipo = await dbContext.Users
            .Where(u => u.CoordinadorUsuarioId == usuarioId)
            .Select(u => u.Id)
            .ToListAsync(cancellationToken);
        await new BloqueoCarteraUsuario(dbContext).BloquearCompartidoAsync([usuarioId, .. equipo], cancellationToken);
    }

    public async Task<RespuestaDecisionAsignacion> DecidirAsync(
        Guid contratoAccesoId, Guid asignacionId, bool confirmar, bool superarCupo, CancellationToken cancellationToken = default)
    {
        string respuesta;
        try
        {
            var filas = await dbContext.Database.SqlQuery<string>($"SELECT app_inbound_tce_decidir_asignacion({contratoAccesoId}, {asignacionId}, {confirmar}, {superarCupo}) AS \"Value\"").ToListAsync(cancellationToken);
            respuesta = filas.Single();
        }
        catch (PostgresException excepcion) when (excepcion.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return RespuestaDecisionAsignacion.Denegado;
        }

        return Enum.TryParse<RespuestaDecisionAsignacion>(respuesta, out var leida) && leida != RespuestaDecisionAsignacion.Denegado
            ? leida
            : throw new InvalidOperationException($"app_inbound_tce_decidir_asignacion devolvió una respuesta inesperada: {respuesta}.");
    }
}
