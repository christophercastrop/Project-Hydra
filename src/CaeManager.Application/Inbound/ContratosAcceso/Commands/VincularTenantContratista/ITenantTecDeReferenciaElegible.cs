namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;

/// <summary>
/// Si el Tenant TEC del contrato de referencia del atajo «como en el contrato más reciente» sigue siendo elegible, con la
/// misma regla que el vínculo por CIF (participante, activo, no suspendido, no de plataforma, distinto del Tenant TCE y con
/// una sola Empresa propia), por la función <c>app_inbound_tenant_tec_elegible_para_contrato</c> de la migración
/// <c>AnadeVinculoContratoPorCifInbound</c>, redefinida por <c>AcotaLecturasYReferenciaInbound</c>. Solo responde sí o no: ni el identificador del Tenant TEC ni el motivo. No busca
/// por CIF ni cuenta para los límites del cotejo (maqueta de Vincular aprobada, n.º 3).
/// <para>
/// No comprueba la capacidad ni la cartera del Gestor CAE: eso lo hace el único consumidor,
/// <see cref="VincularComoEnContratoCommandHandler"/>, antes de llamar.
/// </para>
/// </summary>
public interface ITenantTecDeReferenciaElegible
{
    /// <returns>
    /// <c>false</c> también si el contrato de referencia no es del Tenant del contexto, está eliminado, tiene un estado
    /// final según <see cref="ContratoVinculadoSinFinalizar.SinEstadoFinal"/> o no está vinculado, y si
    /// la función lo niega (42501: sin contexto firmado o sin la línea Inbound vigente): en ningún caso se vincula. Si al
    /// runtime le falta el permiso de ejecutar la función, no es <c>false</c>: el error se propaga.
    /// </returns>
    Task<bool> EsElegibleAsync(Guid contratoReferenciaId, CancellationToken cancellationToken = default);
}
