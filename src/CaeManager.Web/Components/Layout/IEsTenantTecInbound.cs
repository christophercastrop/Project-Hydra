namespace CaeManager.Web.Components.Layout;

/// <summary>
/// ¿Tiene el Tenant TEC contratos visibles por Participación o puede gestionar la lectura de sus documentos?
/// Es la condición del grupo «Mis Clientes»
/// del menú lateral (<c>ContextoMenuLateral.EsTenantTecInbound</c>), independiente del de la línea Inbound
/// (<see cref="ILineaInboundVigente"/>): el Tenant TEC no tiene Producto Contratado de Inbound y no necesita tenerlo.
///
/// <para>
/// Puerto del Núcleo, como <see cref="ILineaInboundVigente"/>: el menú lateral no conoce a Inbound (ADR-013 § 4.1, regla 3), así
/// que la interfaz vive aquí y Inbound registra su implementación
/// (<c>Features.Inbound.EsTenantTecPorContratoVinculado</c>, que despacha <c>TieneContratoAccesoVinculadoQuery</c>).
/// Es presentación, no autoridad: las páginas del grupo se autorizan por su cuenta. Falla cerrado: ante un error, no.
/// </para>
/// </summary>
public interface IEsTenantTecInbound
{
    /// <summary>
    /// Como <see cref="EsAsync"/>, pero <c>null</c> cuando no se ha podido saber. Para quien no puede leer un fallo como un «no».
    /// </summary>
    async Task<bool?> ComprobarAsync(CancellationToken cancellationToken = default) => await EsAsync(cancellationToken);

    Task<bool> EsAsync(CancellationToken cancellationToken = default);
}
