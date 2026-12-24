using CaeManager.Domain.Common;

namespace CaeManager.Application.Empresas;

/// <summary>
/// Puerto del Núcleo para la guarda del CIF (DECISION_LOG 2026-12-05): ningún comando cambia el CIF de una Empresa que es la
/// Empresa contratista de un contrato de acceso vinculado y no finalizado. El vínculo con el Tenant de la Empresa
/// contratista se hizo por ese CIF y no se deshace: se finaliza el contrato y se da de alta otro. Lo implementa Inbound, así
/// que Empresas no conoce ningún tipo de Inbound.
///
/// <para>
/// Lo consultan, por <see cref="DuplicadosEmpresa.EscribirConGuardaDeCifAsync"/>, los tres comandos que escriben el CIF de una
/// Empresa existente: <c>EditarEmpresaCommand</c>, <c>EditarClienteCommand</c> y <c>EditarSubcontrataCommand</c>. Las dos
/// importaciones que actualizan Empresas existentes (la combinada y la maestra) las encuentran por su CIF y reescriben el
/// suyo, así que nunca lo cambian. <c>CifEmpresaContratistaPorPuertoTests</c> fija esa lista de escritores en el IL.
/// </para>
///
/// <para>
/// La carrera con un vínculo que se escriba entre la comprobación y el guardado la cierra
/// <see cref="EjecutarConContratosBloqueadosAsync"/>: comprueba y guarda en una sola transacción, con la Empresa y sus
/// contratos de acceso bloqueados, así que un vínculo por CIF concurrente espera a que el cambio de CIF confirme (y entonces
/// exige confirmar de nuevo si el CIF cambió) o el cambio espera al vínculo (y entonces lo ve y se rechaza). El atajo
/// (<c>VincularComoEnContratoCommand</c>) también comprueba el CIF confirmado antes de copiar el Tenant de un contrato de
/// referencia. Por eso solo admite referencias vinculadas y no finalizadas, con el mismo estado que esta guarda y solo la
/// rama del contrato, sin la de participación, que daría el Tenant TEC de otra Empresa contratista
/// (<c>ContratoVinculadoSinFinalizar.ReferenciaDelAtajo</c>; DECISION_LOG 2026-12-06, «Solo vigentes»), y las relee con la Empresa bloqueada con FOR SHARE, que espera al FOR UPDATE
/// de este cambio y lo hace esperar a él.
/// </para>
///
/// <para>
/// El CIF decide también contra qué límite de Trabajadores cuentan los de esa Empresa en un contrato de acceso. Si con el
/// nuevo se supera alguno, el cambio se rechaza (<see cref="DuplicadosEmpresa.ErrorCifSuperaLimite"/>). En el Tenant
/// propietario del contrato, que no ve esos Trabajadores, no se cambia el de una subcontratista activa mientras el contrato
/// esté vinculado, sin finalizar y con algún límite (<see cref="DuplicadosEmpresa.ErrorCifDeSubcontratistaConLimite"/>).
/// </para>
///
/// <para>
/// Si el CIF está bloqueado se responde solo con lo que ve el Tenant activo (filtro global y RLS), sin abrir otra identidad;
/// los límites, con las funciones firmadas que ya usa la asignación, que no dicen más que si se superan. El
/// registro en DI es obligatorio; sin él, el handler falla cerrado al cambiar un CIF.
/// </para>
/// </summary>
public interface IUsoCifEmpresaContratista
{
    /// <summary>
    /// Si <paramref name="empresaId"/> es la Empresa contratista de algún contrato de acceso de este Tenant que no está en un
    /// estado final (Finalizado, Cancelado o Rechazado, según su estado efectivo) y que está vinculado con el Tenant de la
    /// Empresa contratista: en el propio contrato, o en una participación activa suya de esa Empresa. Lectura sin bloqueo: no
    /// sirve para decidir un cambio de CIF, que pasa por <see cref="EjecutarConContratosBloqueadosAsync"/>.
    /// </summary>
    Task<bool> CifBloqueadoPorContratoVinculadoAsync(Guid empresaId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ejecuta <paramref name="operacion"/> en una transacción (o en la ya abierta) con la Empresa <paramref name="empresaId"/>
    /// y los contratos de acceso en que es Empresa contratista o tiene una participación bloqueados hasta el COMMIT, y le pasa
    /// el criterio de <see cref="CifBloqueadoPorContratoVinculadoAsync"/> leído después de tomar los bloqueos. La operación
    /// guarda dentro: un vínculo que llegue después espera a que confirme. No la ejecuta si la Empresa es subcontratista activa
    /// de un contrato vinculado, sin finalizar y con algún límite. Al acabar bien se vuelven a contar los límites de
    /// Trabajadores de los contratos de acceso en que están los de la Empresa y, si se supera alguno, falla. Llega con el alcance de datos sin memoizar
    /// (<see cref="Common.IInvalidadorAlcance"/>), así que vuelve a comprobar la Asignación de Cartera después de la espera
    /// (issue #2118). Un fallo de la operación deshace y vacía el contexto. No se reintenta: quien llama trae la Empresa
    /// leída de antes y un intento fallido la descarta.
    /// </summary>
    Task<Result> EjecutarConContratosBloqueadosAsync(
        Guid empresaId, Func<bool, CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default);
}
