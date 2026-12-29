using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;

namespace CaeManager.Application.Tests.Soporte;

/// <summary>
/// Alcance cuyos conjuntos de cartera se memorizan hasta <see cref="Invalidar"/>, como el servicio real de la petición, y
/// que anota si se cargaron fuera de la instantánea de <paramref name="comunicaciones"/>.
/// </summary>
internal sealed class AlcanceMemoizadoConRegistro(AlcanceDatosServiceFalso actual, ComunicacionesQueryContextFalso? comunicaciones = null)
    : IAlcanceDatosService, IInvalidadorAlcance
{
    private IReadOnlyList<Guid>? _clientes;
    private bool _clientesMemoizados;
    private IReadOnlyList<Guid>? _empresas;
    private bool _empresasMemoizadas;

    public AlcanceDatosServiceFalso Actual { get; set; } = actual;
    public int Invalidaciones { get; private set; }
    public int CargasDeCartera { get; private set; }
    public int CargasFueraDeInstantanea { get; private set; }

    public void Invalidar()
    {
        Invalidaciones++;
        _clientesMemoizados = false;
        _empresasMemoizadas = false;
    }

    private void Cargar()
    {
        CargasDeCartera++;
        if (comunicaciones is { DentroDeInstantanea: false })
            CargasFueraDeInstantanea++;
    }

    public async Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default)
    {
        if (!_clientesMemoizados)
        {
            Cargar();
            _clientes = await Actual.ObtenerClienteIdsVisiblesAsync(cancellationToken);
            _clientesMemoizados = true;
        }
        return _clientes;
    }

    public async Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default)
    {
        if (!_empresasMemoizadas)
        {
            Cargar();
            _empresas = await Actual.ObtenerEmpresaIdsParaGestionAsync(cancellationToken);
            _empresasMemoizadas = true;
        }
        return _empresas;
    }

    public Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) =>
        Actual.ConexionIntegracionVisibleAsync(conexionIntegracionId, cancellationToken);

    public Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) => Actual.TieneAccesoTotalAsync(cancellationToken);
    public Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) => Actual.OperaDesdeElLadoDeGestionAsync(cancellationToken);

    public Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) =>
        Actual.ObtenerDocumentoIdsHechosParaOtroClienteAsync(cancellationToken);
    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerCentroIdsVisiblesAsync(cancellationToken);
    public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default) => Actual.ObtenerCentroIdsParaGestionAsync(cancellationToken);
    public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerSubcontrataIdsVisiblesAsync(cancellationToken);
    public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default) => Actual.ObtenerSubcontrataIdsParaGestionAsync(cancellationToken);
    public Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default) => Actual.SubcontrataEliminadaParaGestionVisibleAsync(subcontrataId, cancellationToken);
    public Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default) => Actual.VehiculoEliminadoVisibleAsync(empresaId, empresaSubcontratistaId, cancellationToken);
    public Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
    public Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerVehiculoIdsVisiblesAsync(cancellationToken);
}
