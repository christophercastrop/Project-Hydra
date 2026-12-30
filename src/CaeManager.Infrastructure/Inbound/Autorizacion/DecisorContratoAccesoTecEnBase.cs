using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="IDecisorContratoAccesoTec" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tec_decidir_contrato(uuid, boolean)</c> y no por EF: el contrato
/// de acceso es del Tenant TCE y RLS lo oculta a la conexión del Tenant TEC. Los dos parámetros van interpolados como
/// parámetros de la consulta, no como texto. Corre en la conexión y la transacción del contexto, así que entra en la
/// transacción de quien llama. Mismo patrón que <see cref="LectorContratosVinculadosTecEnBase"/>.
/// </remarks>
public class DecisorContratoAccesoTecEnBase(CaeManagerDbContext dbContext) : IDecisorContratoAccesoTec
{
    public async Task<ResultadoDecisionContratoTec> DecidirAsync(Guid contratoAccesoId, bool aceptar, CancellationToken cancellationToken = default)
    {
        string? estado;
        try
        {
            var filas = await dbContext.Database.SqlQuery<string?>($"SELECT app_inbound_tec_decidir_contrato({contratoAccesoId}, {aceptar}) AS \"Value\"").ToListAsync(cancellationToken);
            estado = filas.Single();
        }
        catch (PostgresException excepcion) when (excepcion.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // La función exige Administrador con cuenta del propio Tenant TEC: quien lo administra por encargo o un
            // Operador CAE externo no decide (falla cerrado, decisión fijada). La transacción queda abortada en PostgreSQL;
            // quien llama devuelve un fallo y ITransaccionDeComando la deshace.
            return ResultadoDecisionContratoTec.DenegadoPorLaBase;
        }

        return estado switch
        {
            "PropiaActividadPendiente" => ResultadoDecisionContratoTec.PropiaActividadPendiente,
            "Activo" => ResultadoDecisionContratoTec.Aceptado,
            "Rechazado" => ResultadoDecisionContratoTec.Rechazado,
            null => ResultadoDecisionContratoTec.NadaQueDecidir,
            _ => throw new InvalidOperationException($"app_inbound_tec_decidir_contrato devolvió un estado inesperado: {estado}."),
        };
    }
}
