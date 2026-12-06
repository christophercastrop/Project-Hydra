namespace CaeManager.Application.Empresas;

/// <summary>
/// Puerto del Núcleo para la guarda del CIF de <c>EditarEmpresaCommand</c> (DECISION_LOG 2026-12-05): el CIF de una Empresa
/// que es la Empresa contratista de un contrato de acceso vinculado y no finalizado no se cambia. El vínculo con el Tenant de
/// la Empresa contratista se hizo por ese CIF y no se deshace: se finaliza el contrato y se da de alta otro. Lo implementa
/// Inbound, así que Empresas no conoce ningún tipo de Inbound.
///
/// <para>
/// Responde solo con lo que ve el Tenant activo (filtro global y RLS): no lee otro Tenant ni abre otra identidad. El
/// registro en DI es obligatorio; sin él, el handler falla cerrado al cambiar un CIF.
/// </para>
/// </summary>
public interface IUsoCifEmpresaContratista
{
    /// <summary>
    /// Si <paramref name="empresaId"/> es la Empresa contratista de algún contrato de acceso de este Tenant que no está en un
    /// estado final (Finalizado, Cancelado o Rechazado, según su estado efectivo) y que está vinculado con el Tenant de la
    /// Empresa contratista: en el propio contrato, o en una participación activa suya de esa Empresa.
    /// </summary>
    Task<bool> CifBloqueadoPorContratoVinculadoAsync(Guid empresaId, CancellationToken cancellationToken = default);
}
