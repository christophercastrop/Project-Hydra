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
/// con <see cref="AlcanceEmpresasContratistas"/> (B-06), la misma regla en los tres caminos: el selector y el alta del contrato
/// de acceso con <see cref="AlcanceEmpresasContratistas.Elegibles"/>, y el alta mínima de Empresa contratista con
/// <see cref="AlcanceEmpresasContratistas.EsElegibleAsync"/> más sus propias comprobaciones de baja y de Empresa propia (quien
/// cambie una tiene que cambiar las dos). Una vez creado el contrato, su Empresa contratista no cambia: ningún comando la
/// reescribe.
/// </para>
/// </summary>
public static class ContratoAccesoAutorizacion
{
    public static async Task<bool> VisibleAsync(
        Guid clienteEmpresarialId, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        return clienteIdsVisibles is null || clienteIdsVisibles.Contains(clienteEmpresarialId);
    }

    /// <summary>
    /// La misma regla que <see cref="VisibleAsync"/> para una lista de contratos, en la consulta y no contrato a contrato
    /// (H-5): con la cartera del actor sin recorte, todos; si no, los de sus Clientes empresariales visibles. Quien cambie una
    /// tiene que cambiar la otra.
    /// </summary>
    public static async Task<IQueryable<ContratoAcceso>> VisiblesAsync(
        IQueryable<ContratoAcceso> contratos, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken)
    {
        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        return clienteIdsVisibles is null ? contratos : contratos.Where(c => clienteIdsVisibles.Contains(c.ClienteEmpresarialId));
    }
}
