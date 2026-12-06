namespace CaeManager.Application.Empresas;

/// <summary>
/// Puerto del Núcleo para la guarda del CIF (DECISION_LOG 2026-12-05): ningún comando cambia el CIF de una Empresa que es la
/// Empresa contratista de un contrato de acceso vinculado y no finalizado. El vínculo con el Tenant de la Empresa
/// contratista se hizo por ese CIF y no se deshace: se finaliza el contrato y se da de alta otro. Lo implementa Inbound, así
/// que Empresas no conoce ningún tipo de Inbound.
///
/// <para>
/// Lo consultan, por <see cref="DuplicadosEmpresa.ComprobarCambioDeCifAsync"/>, los tres comandos que escriben el CIF de una
/// Empresa existente: <c>EditarEmpresaCommand</c>, <c>EditarClienteCommand</c> y <c>EditarSubcontrataCommand</c>. Las dos
/// importaciones que actualizan Empresas existentes (la combinada y la maestra) las encuentran por su CIF y reescriben el
/// suyo, así que nunca lo cambian. <c>CifEmpresaContratistaPorPuertoTests</c> fija esa lista de escritores en el IL.
/// Límite conocido: no cierra la carrera con un vínculo que se escriba entre la comprobación y el guardado; eso exige una
/// guarda en la base.
/// </para>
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
