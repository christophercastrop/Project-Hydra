using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// Alcance memoizado como el del circuito en Blazor Server: la primera pregunta fija la respuesta hasta que alguien llama
/// a <see cref="Invalidar"/>. <see cref="Revocar"/> simula que otra operación cierra la Asignación de Cartera mientras
/// el comando espera el candado de la regla A-1: solo lo ve quien descarta la memoización y vuelve a preguntar.
/// Mismo doble que <c>AlcanceMemoizadoFalso</c> de la PR #2104, con otro nombre para no pisar sus ficheros mientras está
/// abierta (issue #2118): cuando las dos estén en main se unifican en uno.
/// </summary>
public sealed class AlcanceMemoizadoRevocableFalso(IAlcanceDatosService inicial, IAlcanceDatosService? revocado = null)
    : IAlcanceDatosService, IInvalidadorAlcance
{
    private IAlcanceDatosService enLaBase = inicial;
    private IAlcanceDatosService? memoizado;

    public int Invalidaciones { get; private set; }

    /// <summary>
    /// A partir de aquí la base da <paramref name="revocado"/> (por defecto, sin cartera); la memoización, si la hay, sigue
    /// con la de antes.
    /// </summary>
    public void Revocar() => enLaBase = revocado ?? new AlcanceDatosServiceFalso(tieneAccesoTotal: false);

    public void Invalidar()
    {
        Invalidaciones++;
        memoizado = null;
    }

    private IAlcanceDatosService Actual => memoizado ??= enLaBase;

    public Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) =>
        Actual.TieneAccesoTotalAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerClienteIdsVisiblesAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
        EquipoBloqueado equipo, CancellationToken cancellationToken = default) =>
        Actual.ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(equipo, cancellationToken);

    public Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) =>
        Actual.OperaDesdeElLadoDeGestionAsync(cancellationToken);

    public Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerDocumentoIdsHechosParaOtroClienteAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerCentroIdsVisiblesAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerCentroIdsParaGestionAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerEmpresaIdsParaGestionAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerSubcontrataIdsVisiblesAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerSubcontrataIdsParaGestionAsync(cancellationToken);

    public Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default) =>
        Actual.SubcontrataEliminadaParaGestionVisibleAsync(subcontrataId, cancellationToken);

    public Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default) =>
        Actual.VehiculoEliminadoVisibleAsync(empresaId, empresaSubcontratistaId, cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerVehiculoIdsVisiblesAsync(cancellationToken);

    public Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        Actual.ConexionIntegracionVisibleAsync(conexionIntegracionId, cancellationToken);
}
