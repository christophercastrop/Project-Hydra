using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="IVinculoContratoPorCif" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> de la migración <c>AnadeVinculoContratoPorCifInbound</c> y no por EF, con el patrón de
/// <see cref="CotejoCifInboundEnBase"/>. El adaptador compara el CIF confirmado con el de la Empresa contratista local
/// bloqueada bajo RLS. Solo si coincide llama a la función, que sigue resolviendo el CIF por el contrato y su Version.
/// Se rechazan las transacciones del llamante para que no pueda deshacer la traza ni el contador. Una
/// transacción propia conserva el bloqueo hasta revalidar la visibilidad del contrato y confirma también los cotejos sin
/// coincidencia. Si el contrato dejó de ser visible, se deshace todo sin revelar el resultado del cotejo. El adaptador
/// traduce solo los errores de la consulta de vínculo, 54000 a <see cref="ResultadoVinculoPorCif.LimiteSuperado"/>
/// y 42501 a <see cref="ResultadoVinculoPorCif.Denegado"/>.
/// <para>
/// La escritura de la función no pasa por <c>AuditoriaInterceptor</c>: con <see cref="ResultadoVinculoPorCif.Vinculado"/> se
/// escribe aquí la fila «Modificado» del contrato con el mismo actor, sin el identificador del Tenant TEC. Se guarda
/// tras revalidar la visibilidad del contrato y en la misma transacción que el vínculo y las trazas del cotejo.
/// Si falla la auditoría se propaga el error y se deshace toda la operación.
/// </para>
/// <para>
/// La estrategia de reintentos del contexto (<c>EnableRetryOnFailure</c>) puede repetir la llamada si la conexión cae después
/// del commit de la transacción y antes de que llegue la respuesta. El reintento encuentra el contrato ya vinculado y
/// responde <see cref="ResultadoVinculoPorCif.YaVinculado"/> sin repetir el cotejo ni la auditoría ya confirmados.
/// </para>
/// </remarks>
public class VinculoContratoPorCifEnBase(CaeManagerDbContext dbContext, IActorAuditoria actorAuditoria) : IVinculoContratoPorCif
{
    private const string LimiteSuperado = "54000";
    private const string SinPermiso = "42501";

    public async Task<ResultadoVinculoPorCif> VincularAsync(Guid contratoAccesoId, Guid version, string cifConfirmado,
        Func<CancellationToken, Task<bool>> revalidarCartera, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "El vínculo por CIF deja la traza y el contador del cotejo en ConsultasCifInbound y no admite una " +
                "transacción del llamante: un rollback del llamante borraría la traza. Llámalo fuera de la transacción.");

        // La función cambia la versión y el disparador copia el vínculo a las participaciones fuera de EF.
        // Soltar antes del bloqueo: también si otra persona se adelantó, el siguiente comando debe releer.
        var contrato = dbContext.ChangeTracker.Entries<ContratoAcceso>().FirstOrDefault(e => e.Entity.Id == contratoAccesoId);
        var participaciones = dbContext.ChangeTracker.Entries<ParticipacionContratoAcceso>()
            .Where(e => e.Entity.ContratoAccesoId == contratoAccesoId).ToList();
        if (contrato is { State: not EntityState.Unchanged } || participaciones.Any(e => e.State != EntityState.Unchanged))
            throw new InvalidOperationException("El contrato de acceso o sus participaciones tienen cambios sin guardar y no se pueden releer.");

        foreach (var participacion in participaciones)
            participacion.State = EntityState.Detached;
        if (contrato is not null)
            contrato.State = EntityState.Detached;

        PostgresException? falloDeConsulta = null;
        try
        {
            // Igual que al editar el CIF, primero la Empresa y después el contrato (FOR UPDATE de la función).
            // En READ COMMITTED la subconsulta devuelve la fila tras la espera y la mantiene bloqueada hasta el COMMIT.
            var consulta = dbContext.Database
                .SqlQuery<string>($"""
                    SELECT COALESCE((
                        SELECT CASE WHEN bloqueada."Cif" = {cifConfirmado}
                                    THEN public.app_inbound_vincular_contrato_por_cif({contratoAccesoId}, {version})
                                    ELSE 'CifModificado' END
                          FROM (
                              SELECT e."Cif"
                                FROM public."ContratosAcceso" c
                                JOIN public."Empresas" e ON e."Id" = c."EmpresaContratistaId" AND e."TenantId" = c."TenantId"
                               WHERE c."Id" = {contratoAccesoId} AND NOT c."EstaEliminado" AND NOT e."EstaEliminado"
                                 FOR SHARE OF e
                          ) AS bloqueada
                    ), 'SinCoincidencia') AS "Value"
                    """)
                .TagWith("Vínculo por CIF bajo bloqueo del contrato");
            return await dbContext.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(
                async ct =>
                {
                    string valor;
                    try
                    {
                        valor = await consulta.SingleAsync(ct);
                    }
                    catch (PostgresException ex) when (ex.SqlState is LimiteSuperado or SinPermiso)
                    {
                        // Salir por excepción para deshacer la transacción antes de traducir el error.
                        falloDeConsulta = ex;
                        throw;
                    }

                    if (!await revalidarCartera(ct))
                        throw new CarteraPerdidaEnVinculoException();
                    var resultado = Enum.Parse<ResultadoVinculoPorCif>(valor);
                    if (resultado == ResultadoVinculoPorCif.Vinculado)
                        await AuditarAsync(contratoAccesoId, ct);
                    return resultado;
                },
                verifySucceeded: _ => Task.FromResult(false),
                cancellationToken: cancellationToken);
        }
        catch (CarteraPerdidaEnVinculoException)
        {
            return ResultadoVinculoPorCif.FueraDeCartera;
        }
        catch (PostgresException ex) when (ex == falloDeConsulta)
        {
            return ex.SqlState == LimiteSuperado ? ResultadoVinculoPorCif.LimiteSuperado : ResultadoVinculoPorCif.Denegado;
        }
    }

    private async Task AuditarAsync(Guid contratoAccesoId, CancellationToken cancellationToken)
    {
        var actor = await actorAuditoria.ObtenerAsync();
        var entrada = dbContext.RegistrosAuditoria.Add(new RegistroAuditoria(
            nameof(ContratoAcceso), contratoAccesoId, "Modificado",
            datosAntes: JsonSerializer.Serialize(new Dictionary<string, object?> { ["Vinculado"] = false }),
            datosDespues: JsonSerializer.Serialize(new Dictionary<string, object?> { ["Vinculado"] = true, ["VinculadoPor"] = "CifEmpresaContratista" }),
            usuarioId: actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId,
            tipoActor: (TipoActorAuditoria)actor.ResolverTipoActor(),
            actorRealUsuarioId: actor.ActorRealUsuarioId,
            viaAcceso: (TipoViaAccesoAuditoria)actor.Via,
            viaAccesoId: actor.ViaAccesoId));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            // Cada intento construye su propia fila. Un reintento o un guardado posterior no debe reutilizarla.
            entrada.State = EntityState.Detached;
        }
    }
}
