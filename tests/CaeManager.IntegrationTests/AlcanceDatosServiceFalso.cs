using CaeManager.Application.Common;

namespace CaeManager.IntegrationTests;

/// <summary>
/// Fake in-memory de <see cref="IAlcanceDatosService"/> para tests —
/// respeta el mismo contrato que la implementación real
/// (<c>null</c> = sin restricción, lista = cartera, incluida vacía =
/// cartera sin asignar todavía), configurable directamente por el test que
/// lo use en vez de tener que simular un rol/usuario real.
/// </summary>
public class AlcanceDatosServiceFalso(
    IReadOnlyList<Guid>? clienteIds = null,
    IReadOnlyList<Guid>? centroIds = null,
    IReadOnlyList<Guid>? empresaIds = null,
    IReadOnlyList<Guid>? subcontrataIds = null,
    IReadOnlyList<Guid>? trabajadorIds = null,
    IReadOnlyList<Guid>? vehiculoIds = null,
    IReadOnlyList<Guid>? conexionesIntegracionAjenas = null,
    IReadOnlyList<Guid>? empresaIdsParaGestion = null,
    IReadOnlyList<Guid>? subcontrataIdsParaGestion = null,
    IReadOnlyList<Guid>? centroIdsParaGestion = null,
    bool ladoDeGestion = true,
    bool? triajeVisible = null,
    IReadOnlyList<Guid>? buzonesPersonalesPropios = null,
    IReadOnlyList<Guid>? subcontrataIdsEliminadasParaGestion = null) : IAlcanceDatosService
{
    /// <summary>Por defecto vacío, como la implementación por defecto de la interfaz (falla cerrado).</summary>
    public Task<IReadOnlyList<Guid>> BuzonesPersonalesPropiosAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(buzonesPersonalesPropios ?? []);

    public Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) => Task.FromResult(
        clienteIds is null && centroIds is null && empresaIds is null &&
        subcontrataIds is null && trabajadorIds is null && vehiculoIds is null);

    /// <summary>
    /// Por defecto igual que el acceso total (falla cerrado, como la implementación por defecto de la interfaz): con una
    /// cartera de lista, sin cola de triaje. El test que simule un ámbito del Tenant entero sin acceso total pasa
    /// <paramref name="triajeVisible"/> en true.
    /// </summary>
    public async Task<bool> TriajeVisibleAsync(CancellationToken cancellationToken = default) =>
        triajeVisible ?? await TieneAccesoTotalAsync(cancellationToken);

    public Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(clienteIds);

    public Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
        EquipoBloqueado equipo, CancellationToken cancellationToken = default) =>
        ObtenerClienteIdsVisiblesAsync(cancellationToken);

    /// <summary>Por defecto true — solo el test que simule a un usuario de portal (rol Cliente) pasa <paramref name="ladoDeGestion"/> en false.</summary>
    public Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) => Task.FromResult(ladoDeGestion);

    public IReadOnlyCollection<Guid> DocumentosHechosParaOtroCliente { get; init; } = [];

    public Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<Guid>>(DocumentosHechosParaOtroCliente);

    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(centroIds);

    /// <summary>Por defecto igual que el alcance de lectura — solo el test que simule a un usuario de portal pasa <paramref name="centroIdsParaGestion"/> vacío.</summary>
    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(centroIdsParaGestion ?? centroIds);

    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(empresaIds);

    /// <summary>
    /// Por defecto igual que el alcance de lectura — solo el test que simule a
    /// un usuario de portal (rol Cliente) pasa <paramref name="empresaIdsParaGestion"/>
    /// vacío, que es lo que hace la implementación real para ese rol.
    /// </summary>
    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(empresaIdsParaGestion ?? empresaIds);

    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(subcontrataIds);

    /// <summary>
    /// Por defecto igual que el alcance de lectura — solo el test que simule a
    /// un usuario de portal (rol Cliente) pasa <paramref name="subcontrataIdsParaGestion"/>
    /// vacío, que es lo que hace la implementación real para ese rol (REC-159).
    /// </summary>
    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(subcontrataIdsParaGestion ?? subcontrataIds);

    /// <summary>La lista de bajas simula las relaciones vigentes que la lista de Empresas activas omite.</summary>
    public async Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default) =>
        subcontrataIdsEliminadasParaGestion is { } bajas
            ? ladoDeGestion && bajas.Contains(subcontrataId)
            : await ObtenerSubcontrataIdsParaGestionAsync(cancellationToken) is not { } ids || ids.Contains(subcontrataId);

    public async Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default)
    {
        var empresas = await ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        return empresas is null
            || (empresaId is { } empresa && empresas.Contains(empresa))
            || (empresaSubcontratistaId is { } subcontratista
                && (await ObtenerSubcontrataIdsVisiblesAsync(cancellationToken))?.Contains(subcontratista) == true);
    }

    public Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(trabajadorIds);

    public Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(vehiculoIds);

    /// <summary>Por defecto visible (ninguna conexión marcada como ajena) — solo lo controla el test que pase <c>conexionesIntegracionAjenas</c>.</summary>
    public Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(conexionesIntegracionAjenas is null || !conexionesIntegracionAjenas.Contains(conexionIntegracionId));
}
