using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// Autoridad de lectura y escritura sobre un contrato de acceso: el mismo criterio que
/// <see cref="Proyectos.ProyectoAutorizacion"/>, por el <c>ClienteEmpresarialId</c> del contrato (el Cliente empresarial titular
/// del Centro). Lecturas y comandos lo comparten para que un contrato que no se ve tampoco se pueda modificar,
/// cerrar, reabrir ni eliminar (IDOR de escritura).
///
/// <para>
/// <b>La Empresa contratista no entra en la autoridad.</b> <see cref="IAlcanceDatosService.ObtenerEmpresaIdsVisiblesAsync"/>
/// y su gemelo «ParaGestion» describen la cartera Outbound: con una Asignación de Cartera acotada, las Empresas propias
/// del Tenant y las proveedoras propias relacionadas con un Cliente empresarial visible. La Empresa contraparte local
/// con la que el Tenant del Cliente empresarial representa a una contratista Inbound no está en esas listas, así que
/// usarlas dejaría sin contratos a todo Gestor CAE con cartera acotada. La elección de la Empresa contratista se acota aparte,
/// con <see cref="AlcanceEmpresasContratistas"/> (B-06). El selector, el alta del contrato de acceso y el alta adicional
/// de participaciones comparten <see cref="AlcanceEmpresasContratistas.Elegibles"/>. El alta mínima de Empresa contratista
/// aplica <see cref="AlcanceEmpresasContratistas.EsElegibleAsync"/> con sus propias comprobaciones de baja y de Empresa propia.
/// La retirada y la anulación cambian el estado de una participación ya identificada.
/// </para>
/// </summary>
public static class ContratoAccesoAutorizacion
{
    public static async Task<bool> VisibleAsync(
        Guid clienteEmpresarialId, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        var clienteIdsVisibles = await CarteraAsync(alcanceDatos, cancellationToken);
        return clienteIdsVisibles is null || clienteIdsVisibles.Contains(clienteEmpresarialId);
    }

    /// <summary>
    /// Autoridad para cambiar lo que el contrato pide o en qué se trabaja (sus ajustes de requisito y sus Actividades, B15b-5):
    /// <see cref="VisibleAsync"/> y, además, operar desde el lado de gestión del Tenant TCE, como las exigencias de un Cliente
    /// empresarial en <see cref="CaeManager.Application.Inbound.Requisitos.PlantillaRequisitosAutorizacion"/>. Un usuario de portal no cambia los requisitos
    /// de un contrato aunque lo vea.
    /// </summary>
    public static async Task<bool> GestionableAsync(
        Guid clienteEmpresarialId, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken) =>
        await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken)
        && await VisibleAsync(clienteEmpresarialId, alcanceDatos, cancellationToken);

    /// <summary>
    /// La misma regla que <see cref="VisibleAsync"/> para una lista de contratos, en la consulta y no contrato a contrato
    /// (H-5): con la cartera del actor sin recorte, todos; si no, los de sus Clientes empresariales visibles. Quien cambie una
    /// tiene que cambiar la otra.
    /// </summary>
    public static async Task<IQueryable<ContratoAcceso>> VisiblesAsync(
        IQueryable<ContratoAcceso> contratos, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        var cartera = await CarteraAsync(alcanceDatos, cancellationToken);
        return cartera is null ? contratos : contratos.Where(c => cartera.Contains(c.ClienteEmpresarialId));
    }

    /// <summary>
    /// Si la cartera del actor recorta los contratos visibles: lo contrario de «ve todos los contratos», con la misma cartera que
    /// <see cref="VisibleAsync"/> y <see cref="VisiblesAsync"/>. La usa la Información del Centro (R1-06) para no nombrar al
    /// firmante de un acuse cuyo contrato no puede juzgar.
    /// </summary>
    public static async Task<bool> TieneRecorteAsync(IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken) =>
        await CarteraAsync(alcanceDatos, cancellationToken) is not null;

    /// <summary>
    /// Los Clientes empresariales de la cartera del actor, o <c>null</c> si no tiene recorte. Un solo sitio para las dos
    /// formas de la regla (y para la lista congelada de nombres legacy, que solo puede decrecer).
    /// </summary>
    private static Task<IReadOnlyList<Guid>?> CarteraAsync(IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken) =>
        alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
}
