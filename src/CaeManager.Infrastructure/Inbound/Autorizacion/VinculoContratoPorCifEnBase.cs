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
/// <see cref="CotejoCifInboundEnBase"/>: solo pasa el contrato y su Version; el Tenant TCE, el Usuario y el CIF los toma la
/// función. Se llama fuera de toda transacción (la traza y el contador del cotejo no pueden deshacerse con el llamante) y
/// traduce 54000 a <see cref="ResultadoVinculoPorCif.LimiteSuperado"/> y 42501 a <see cref="ResultadoVinculoPorCif.Denegado"/>;
/// cualquier otro error se propaga.
/// <para>
/// La escritura de la función no pasa por <c>AuditoriaInterceptor</c>: con <see cref="ResultadoVinculoPorCif.Vinculado"/> se
/// escribe aquí la fila «Modificado» del contrato con el mismo actor, sin el identificador del Tenant TEC. Va en un guardado
/// posterior: si fallara, el vínculo queda hecho sin esa fila. <c>ConsultasCifInbound</c> no la sustituye: guarda el
/// Usuario, el CIF, el Tenant TCE y la hora, pero no el contrato, así que atribuir el vínculo exige cruzar por CIF y hora.
/// Ese guardado no usa el token de la petición: el vínculo ya está escrito cuando empieza, y una cancelación del cliente en
/// ese instante no puede dejarlo sin su fila de auditoría.
/// </para>
/// <para>
/// La estrategia de reintentos del contexto (<c>EnableRetryOnFailure</c>) puede repetir la llamada si la conexión cae después
/// del commit implícito de la sentencia y antes de que llegue la respuesta. El reintento encuentra el contrato ya vinculado y
/// responde <see cref="ResultadoVinculoPorCif.YaVinculado"/> antes de contar ni trazar, así que el cotejo cuenta una sola
/// vez; pero quien vinculó ve «ya vinculado» en vez de «vinculado» y la fila «Modificado» de auditoría no se escribe, con
/// el mismo hueco de atribución de arriba. Se acepta como riesgo residual porque no vincula nada distinto ni revela nada.
/// </para>
/// </remarks>
public class VinculoContratoPorCifEnBase(CaeManagerDbContext dbContext, IActorAuditoria actorAuditoria) : IVinculoContratoPorCif
{
    private const string LimiteSuperado = "54000";
    private const string SinPermiso = "42501";

    public async Task<ResultadoVinculoPorCif> VincularAsync(Guid contratoAccesoId, Guid version, CancellationToken cancellationToken = default)
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "El vínculo por CIF deja la traza y el contador del cotejo en ConsultasCifInbound y no puede ir dentro de una " +
                "transacción: un rollback del llamante borraría la traza. Llámalo fuera de la transacción.");

        string respuesta;
        try
        {
            respuesta = await dbContext.Database
                .SqlQuery<string>($"SELECT app_inbound_vincular_contrato_por_cif({contratoAccesoId}, {version}) AS \"Value\"")
                .SingleAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == LimiteSuperado)
        {
            return ResultadoVinculoPorCif.LimiteSuperado;
        }
        catch (PostgresException ex) when (ex.SqlState == SinPermiso)
        {
            return ResultadoVinculoPorCif.Denegado;
        }

        var resultado = Enum.Parse<ResultadoVinculoPorCif>(respuesta);
        if (resultado == ResultadoVinculoPorCif.Vinculado)
            await AuditarAsync(contratoAccesoId);
        return resultado;
    }

    private async Task AuditarAsync(Guid contratoAccesoId)
    {
        // Sin el token de la petición a propósito: el vínculo ya está escrito y su fila de auditoría no puede perderse
        // porque el cliente cancele ahora.
        var actor = await actorAuditoria.ObtenerAsync();
        dbContext.RegistrosAuditoria.Add(new RegistroAuditoria(
            nameof(ContratoAcceso), contratoAccesoId, "Modificado",
            datosAntes: JsonSerializer.Serialize(new Dictionary<string, object?> { ["Vinculado"] = false }),
            datosDespues: JsonSerializer.Serialize(new Dictionary<string, object?> { ["Vinculado"] = true, ["VinculadoPor"] = "CifEmpresaContratista" }),
            usuarioId: actor.UsuarioSimuladoId ?? actor.ActorRealUsuarioId,
            tipoActor: (TipoActorAuditoria)actor.ResolverTipoActor(),
            actorRealUsuarioId: actor.ActorRealUsuarioId,
            viaAcceso: (TipoViaAccesoAuditoria)actor.Via,
            viaAccesoId: actor.ViaAccesoId));
        await dbContext.SaveChangesAsync(CancellationToken.None);
    }
}
