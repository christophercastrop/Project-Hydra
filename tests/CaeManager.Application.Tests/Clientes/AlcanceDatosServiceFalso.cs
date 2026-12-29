using CaeManager.Application.Common;

namespace CaeManager.Application.Tests.Clientes;

public class AlcanceDatosServiceFalso(
    bool tieneAccesoTotal = true, IReadOnlyList<Guid>? clienteIdsVisibles = null, IReadOnlyList<Guid>? trabajadorIdsVisibles = null,
    bool conexionIntegracionVisible = true, IReadOnlyList<Guid>? empresaIdsVisibles = null, IReadOnlyList<Guid>? centroIdsVisibles = null,
    IReadOnlyList<Guid>? subcontrataIdsVisibles = null, IReadOnlyList<Guid>? conexionesIntegracionAjenas = null,
    IReadOnlyList<Guid>? empresaIdsParaGestion = null, IReadOnlyList<Guid>? subcontrataIdsParaGestion = null,
    IReadOnlyList<Guid>? centroIdsParaGestion = null, bool ladoDeGestion = true, IReadOnlyList<Guid>? vehiculoIdsVisibles = null,
    bool? triajeVisible = null, IReadOnlyList<Guid>? buzonesPersonalesPropios = null,
    IReadOnlyList<Guid>? subcontrataIdsEliminadasParaGestion = null, bool? alcanzaElTenantEntero = null)
    : IAlcanceDatosService
{
    /// <summary>Por defecto vacío, como la implementación por defecto de la interfaz (falla cerrado).</summary>
    public Task<IReadOnlyList<Guid>> BuzonesPersonalesPropiosAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(buzonesPersonalesPropios ?? []);

    public Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) => Task.FromResult(tieneAccesoTotal);

    /// <summary>
    /// Por defecto igual que el acceso total, como la implementación por defecto de la interfaz. El test que simule un
    /// alcance del Tenant entero sin acceso total pasa <c>alcanzaElTenantEntero: true</c>.
    /// </summary>
    Task<bool> IAlcanceDatosService.AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken) =>
        Task.FromResult(alcanzaElTenantEntero ?? tieneAccesoTotal);

    /// <summary>
    /// Por defecto igual que el acceso total, como la implementación por defecto de la interfaz (falla cerrado): una
    /// cartera acotada no ve la cola de triaje. El test que simule un ámbito del Tenant entero sin acceso total (Gestor CAE
    /// con cartera universal) pasa <c>triajeVisible: true</c>.
    /// </summary>
    public Task<bool> TriajeVisibleAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(triajeVisible ?? tieneAccesoTotal);

    public virtual Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(tieneAccesoTotal ? null : clienteIdsVisibles ?? []);

    public virtual Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
        EquipoBloqueado equipo, CancellationToken cancellationToken = default) =>
        ObtenerClienteIdsVisiblesAsync(cancellationToken);

    /// <summary>Por defecto true; <c>ladoDeGestion: false</c> simula a un usuario de portal (rol Cliente).</summary>
    public Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) => Task.FromResult(ladoDeGestion);

    public IReadOnlyCollection<Guid> DocumentosHechosParaOtroCliente { get; init; } = [];

    public Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<Guid>>(DocumentosHechosParaOtroCliente);

    /// <summary>Por defecto null (sin restricción), igual que antes de que este parámetro existiera — solo lo controla el test que lo pase explícitamente.</summary>
    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(tieneAccesoTotal ? null : centroIdsVisibles ?? []);

    /// <summary>Por defecto igual que el alcance de lectura: solo el test que simule a un usuario de portal pasa <c>centroIdsParaGestion</c> vacío.</summary>
    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(centroIdsParaGestion ?? (tieneAccesoTotal ? null : centroIdsVisibles ?? []));

    /// <summary>Por defecto null (sin restricción), igual que antes de que este parámetro existiera — solo lo controla el test que lo pase explícitamente.</summary>
    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(tieneAccesoTotal ? null : empresaIdsVisibles ?? []);

    /// <summary>
    /// Por defecto igual que el alcance de lectura: solo el test que quiera
    /// simular a un usuario de portal pasa <c>empresaIdsParaGestion</c> vacío.
    /// </summary>
    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(empresaIdsParaGestion ?? (tieneAccesoTotal ? null : empresaIdsVisibles ?? []));

    /// <summary>Por defecto null (sin restriccion), como los demas agregados.</summary>
    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(tieneAccesoTotal ? null : subcontrataIdsVisibles ?? []);

    /// <summary>
    /// Por defecto igual que el alcance de lectura: solo el test que quiera
    /// simular a un usuario de portal pasa <c>subcontrataIdsParaGestion</c>
    /// vacío (REC-159, mismo criterio que <c>empresaIdsParaGestion</c>).
    /// </summary>
    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(subcontrataIdsParaGestion ?? (tieneAccesoTotal ? null : subcontrataIdsVisibles ?? []));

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

    /// <summary>Por defecto null (sin restricción), igual que antes de que este parámetro existiera — solo lo controla el test que lo pase explícitamente.</summary>
    public Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(trabajadorIdsVisibles);

    /// <summary>Por defecto null (sin restricción), como antes de que este parámetro existiera — solo lo controla el test que lo pase explícitamente.</summary>
    public Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default) => Task.FromResult(vehiculoIdsVisibles);

    /// <summary>Si el test pasa <c>conexionesIntegracionAjenas</c>, decide por Id (una conexión ajena, el resto visibles); si no, aplica el flag global de siempre.</summary>
    public Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(conexionesIntegracionAjenas is not null
            ? !conexionesIntegracionAjenas.Contains(conexionIntegracionId)
            : conexionIntegracionVisible);
}
