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
    /// <summary>
    /// Para cambiar la vigencia del contrato o de una Participación. Las entradas bloquean el mismo Centro en
    /// modo compartido antes de evaluar la aptitud. Durante la espera pueden cambiar la cartera y el contrato.
    /// </summary>
    internal static async Task<ContratoAcceso?> ReleerParaTransicionAsync(Guid id, IContratoAccesoRepository repositorio,
        IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, CancellationToken ct, bool conParticipaciones = false,
        bool bloquearCierre = false)
    {
        invalidador.Invalidar();
        var previo = await repositorio.ReleerPorIdAsync(id, ct);
        if (previo is null || !await PermitidoAsync(previo))
            return null;

        await repositorio.BloquearVigenciaDelCentroAsync(previo.CentroId, ct);
        var actual = (conParticipaciones, bloquearCierre) switch
        {
            (true, false) => await repositorio.ReleerConParticipacionesPorIdAsync(id, ct),
            (false, true) => await repositorio.ObtenerBloqueandoCierreAsync(id, ct),
            (false, false) => await repositorio.ReleerPorIdAsync(id, ct),
            _ => throw new ArgumentException("La lectura con bloqueo de cierre no incluye participaciones.")
        };
        invalidador.Invalidar();
        return actual is not null && actual.CentroId == previo.CentroId && await PermitidoAsync(actual) ? actual : null;

        async Task<bool> PermitidoAsync(ContratoAcceso contrato) =>
            await GestionableAsync(contrato.ClienteEmpresarialId, alcance, ct)
            && await alcance.CentroVisibleAsync(contrato.CentroId, ct);
    }

    public static async Task<bool> VisibleAsync(
        Guid clienteEmpresarialId, IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken,
        EquipoBloqueado? equipo = null)
    {
        var clienteIdsVisibles = equipo is null
            ? await CarteraAsync(alcanceDatos, cancellationToken)
            : await alcanceDatos.ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(equipo, cancellationToken);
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
    /// La cartera de Clientes empresariales con la que se decide <see cref="VisibleAsync"/>, para acotar una lista de
    /// elección (el selector de Centros del alta) al mismo universo que acepta el alta.
    /// </summary>
    public static Task<IReadOnlyList<Guid>?> CarteraDeClientesEmpresarialesAsync(
        IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken) =>
        CarteraAsync(alcanceDatos, cancellationToken);

    /// <summary>
    /// Los Clientes empresariales de la cartera del actor, o <c>null</c> si no tiene recorte. Un solo sitio para las dos
    /// formas de la regla (y para la lista congelada de nombres legacy, que solo puede decrecer).
    /// </summary>
    private static Task<IReadOnlyList<Guid>?> CarteraAsync(IAlcanceDatosService alcanceDatos, CancellationToken cancellationToken) =>
        alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
}
