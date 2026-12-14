using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;

/// <summary>
/// El bloqueo del atajo «vincular como en el contrato» (DECISION_LOG 2026-12-06, «Solo vigentes»): ejecuta la operación en
/// una transacción (o en la ya abierta) con la fila de la Empresa contratista bloqueada con FOR SHARE hasta el COMMIT. Es el
/// mismo patrón que <see cref="Empresas.IUsoCifEmpresaContratista.EjecutarConContratosBloqueadosAsync"/>, del lado de lectura:
/// el cambio de CIF toma esa fila con FOR UPDATE, así que
/// <list type="bullet">
/// <item>un atajo que llega durante un cambio de CIF espera a su COMMIT y, al releer la referencia después del bloqueo, ve el
/// estado que dejó (en READ COMMITTED, cada sentencia toma una instantánea nueva);</item>
/// <item>un cambio de CIF que llega durante un atajo espera a su COMMIT y entonces ve el contrato recién vinculado, que
/// bloquea el CIF.</item>
/// </list>
/// Bajo el bloqueo, la operación debe recalcular el ámbito efectivo sin reutilizar el valor anterior a la espera,
/// releer el contrato y la referencia y guardar los cambios. Puede repetirse si la estrategia de ejecución reintenta.
/// Solo bloquea una fila del Tenant activo, bajo su RLS, sin otra identidad ni función de la base.
/// </summary>
public interface IBloqueoEmpresaContratistaDelAtajo
{
    /// <summary>Compara el CIF confirmado con el de la Empresa contratista local dentro de la operación bajo bloqueo.</summary>
    Task<bool> CoincideCifAsync(Guid empresaContratistaId, string cifConfirmado, CancellationToken cancellationToken);

    Task<Result> EjecutarConEmpresaBloqueadaAsync(
        Guid empresaContratistaId, Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default);
}
