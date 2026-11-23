using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Exportacion;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using MediatR;
using Microsoft.AspNetCore.Components;


namespace CaeManager.Web.Features.Inbound.AccesoFisico.Pages;

/// <summary>
/// Bitácora de ingresos del control de acceso físico (AF-08b, tarjeta 43): una fila por entrada de portería, con su salida si la
/// hay o «Sin salida». La lectura es <see cref="ObtenerBitacoraIngresosQuery"/>, paginada en el servidor; la pantalla no filtra ni
/// pagina en cliente, y la autoridad es la de la consulta (LeerInbound y Asignación de Cartera). Los filtros se guardan como el
/// texto con el que viajan a la exportación y se convierten con <see cref="BitacoraIngresosEndpoints.Consulta"/>: la tabla y el
/// fichero parten de la misma consulta, así que la cifra de la pantalla es la del fichero.
/// </summary>
public partial class BitacoraIngresos
{
    private const string SinDato = "—";

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ResolutorContratosAcceso Resolutor { get; set; } = default!;

    private IReadOnlyList<IngresoBitacoraDto> _ingresos = [];
    private IReadOnlyList<OpcionEstado> _opcionesCentro = [];
    private IReadOnlyList<OpcionEstado> _opcionesEmpresa = [];

    private bool _cargando = true;
    private bool _errorCarga;
    private int _total;
    private int _totalPaginas = 1;
    private int _sinSalida;
    private int _pagina = 1;
    private int _tamanoPagina = 20;
    private int _solicitud;

    private string _trabajador = string.Empty;
    private string _centro = string.Empty;
    private string _empresa = string.Empty;
    private string _desde = string.Empty;
    private string _hasta = string.Empty;
    private bool _desdeNoValido;
    private bool _hastaNoValido;
    private int _generacionFiltros;

    private DateOnly? DiaDesde => BitacoraIngresosUi.LeerDia(_desde);

    private DateOnly? DiaHasta => BitacoraIngresosUi.LeerDia(_hasta);

    // «Desde» posterior a «Hasta» no es una consulta: la consulta devolvería siempre cero filas sin decir por qué.
    private bool RangoInvalido => DiaDesde is { } desde && DiaHasta is { } hasta && desde > hasta;

    // Un texto a medias en un campo de fecha llega aquí como «» y se confundiría con «sin filtro»: no se consulta ni se exporta.
    private bool FechaIncompleta => _desdeNoValido || _hastaNoValido;

    private bool SinConsulta => FechaIncompleta || RangoInvalido;

    // Con la carga fallida no hay tabla: exportar daría un fichero que la pantalla no enseña. Reintentar vuelve a ofrecerlo.
    private bool SinExportar => SinConsulta || _errorCarga;

    private bool HayFiltrosActivos =>
        (!EsResumen && !string.IsNullOrWhiteSpace(_trabajador)) || _centro.Length > 0 || _empresa.Length > 0 || _desde.Length > 0 || _hasta.Length > 0;

    // Los criterios de la exportación son los de la tabla, sin página ni tamaño de página. Viajan como el texto de los filtros, sin
    // normalizar: la tabla y el endpoint los convierten con la misma BitacoraIngresosEndpoints.Consulta, que es el único sitio que
    // recorta el texto del Trabajador. Recortarlo aquí también abriría una segunda regla que podría divergir de la de la tabla.
    private IReadOnlyDictionary<string, string?> CriteriosExportar => new Dictionary<string, string?>
    {
        ["centro"] = _centro,
        ["empresa"] = _empresa,
        ["trabajador"] = _trabajador,
        ["desde"] = _desde,
        ["hasta"] = _hasta,
    };

    private string EnlaceCsv => EnlaceDeExportacion.ConCriterios(BitacoraIngresosEndpoints.RutaCsv, CriteriosExportar);

    // Vista de resumen (AF-11b, informe de permanencia): las dos agrupaciones y el PDF salen de ObtenerInformePermanenciaQuery,
    // que ya trae las tres; cambiar de agrupación no vuelve a consultar. Sin las dos fechas no hay informe (_informe nulo).
    private static readonly (BitacoraIngresosUi.Agrupacion Valor, string Clave)[] Agrupaciones =
    [
        (BitacoraIngresosUi.Agrupacion.Trabajador, "ColTrabajador"),
        (BitacoraIngresosUi.Agrupacion.Empresa, "ColEmpresa"),
        (BitacoraIngresosUi.Agrupacion.Centro, "ColCentro"),
    ];

    private InformePermanenciaDto? _informe;
    private bool EsResumen { get; set; }
    private BitacoraIngresosUi.Agrupacion _agrupar = BitacoraIngresosUi.Agrupacion.Trabajador;

    // El PDF se descarga con lo que la tabla enseña: sin informe (faltan fechas o falló la carga) no hay nada que descargar.
    private string? RutaDescarga => SinExportar ? null : EsResumen ? (_informe is null ? null : BitacoraIngresosEndpoints.RutaResumenPdf) : BitacoraIngresosEndpoints.RutaExcel;

    private IReadOnlyDictionary<string, string?> CriteriosDescarga => EsResumen
        ? new Dictionary<string, string?>(CriteriosExportar.Where(c => c.Key != "trabajador")) { ["agrupar"] = _agrupar.ToString().ToLowerInvariant() }
        : CriteriosExportar;

    private string NombreNoDisponible => _agrupar switch
    {
        BitacoraIngresosUi.Agrupacion.Empresa => Textos["EmpresaNoDisponible"].Value,
        BitacoraIngresosUi.Agrupacion.Centro => Textos["CentroNoDisponible"].Value,
        _ => SinDato,
    };

    private Task CambiarVistaAsync(bool resumen)
    {
        if (resumen == EsResumen)
            return Task.CompletedTask;
        EsResumen = resumen;
        _informe = null;
        _pagina = 1;
        return CargarAsync();
    }

    private void CambiarAgrupacion(BitacoraIngresosUi.Agrupacion agrupacion) => _agrupar = agrupacion;

    protected override async Task OnInitializedAsync()
    {
        await CargarOpcionesAsync();
        await CargarAsync();
    }

    // shortcut: las opciones de Centro y de Empresa contratista salen de los contratos de acceso que el usuario ve, no de los
    // ingresos; un Centro o una Empresa sin contrato de acceso no se puede filtrar. Mejorar con una lectura propia de la bitácora.
    // Si la lectura falla, los filtros de Centro y Empresa quedan vacíos y el resto de la pantalla sigue funcionando.
    private async Task CargarOpcionesAsync()
    {
        try
        {
            var contratos = await Mediator.Send(new ObtenerContratosAccesoQuery());
            var filas = await Resolutor.ResolverAsync(contratos);
            _opcionesCentro = Opciones(filas.Where(f => f.CentroNombre is not null).Select(f => (f.Contrato.CentroId, f.CentroNombre!)));
            _opcionesEmpresa = Opciones(filas.Where(f => f.EmpresaNombre is not null).Select(f => (f.Contrato.EmpresaContratistaId, f.EmpresaNombre!)));
        }
        catch (Exception)
        {
            _opcionesCentro = [];
            _opcionesEmpresa = [];
        }
    }

    private static IReadOnlyList<OpcionEstado> Opciones(IEnumerable<(Guid Id, string Nombre)> origen) =>
        origen.GroupBy(o => o.Id)
            .Select(g => new OpcionEstado(g.Key.ToString(), g.First().Nombre))
            .OrderBy(o => o.Texto, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private static string NombreDe(IReadOnlyList<OpcionEstado> opciones, string valor) =>
        opciones.FirstOrDefault(o => o.Valor == valor)?.Texto ?? valor;

    private async Task CargarAsync()
    {
        var solicitud = ++_solicitud;
        _cargando = true;
        _errorCarga = false;
        if (SinConsulta)
        {
            // Sin consulta: el mensaje de la fecha o del rango ocupa su lugar.
            _ingresos = [];
            _informe = null;
            _total = _sinSalida = 0;
            _cargando = false;
            return;
        }

        try
        {
            if (EsResumen)
            {
                // Sin las dos fechas no hay informe: la pantalla pide el rango (el finally apaga la carga).
                var consultaInforme = BitacoraIngresosEndpoints.ConsultaInforme(_centro, _empresa, _desde, _hasta);
                var informe = consultaInforme is null ? null : await Mediator.Send(consultaInforme);
                if (solicitud == _solicitud)
                    _informe = informe;
                return;
            }

            var consulta = BitacoraIngresosEndpoints.Consulta(_centro, _empresa, _trabajador, _desde, _hasta)
                with
            { Pagina = _pagina, TamanoPagina = _tamanoPagina, ConRecuentos = true };
            var resultado = await Mediator.Send(consulta);
            // Una respuesta de un filtro anterior que llega tarde no pisa la del filtro actual.
            if (solicitud != _solicitud)
                return;

            _ingresos = resultado.Ingresos.Elementos;
            _total = resultado.Ingresos.TotalElementos;
            _totalPaginas = Math.Max(1, resultado.Ingresos.TotalPaginas);
            _pagina = resultado.Ingresos.Pagina;
            _sinSalida = resultado.EntradasSinSalida;

            // Una página que ya no existe (el total bajó entre dos lecturas) no deja la pantalla en «sin registros» sin paginador:
            // se vuelve a pedir la última.
            if (_ingresos.Count == 0 && _total > 0 && _pagina > _totalPaginas)
            {
                _pagina = _totalPaginas;
                await CargarAsync();
            }
        }
        catch (Exception)
        {
            if (solicitud == _solicitud)
                _errorCarga = true;
        }
        finally
        {
            if (solicitud == _solicitud)
                _cargando = false;
        }
    }

    private Task CambiarTrabajadorAsync(string valor) => CambiarFiltroAsync(() => _trabajador = valor ?? string.Empty);

    private Task CambiarCentroAsync(string valor) => CambiarFiltroAsync(() => _centro = valor ?? string.Empty);

    private Task CambiarEmpresaAsync(string valor) => CambiarFiltroAsync(() => _empresa = valor ?? string.Empty);

    private Task CambiarDesdeAsync(string valor) => CambiarFiltroAsync(() => _desde = valor ?? string.Empty);

    private Task CambiarHastaAsync(string valor) => CambiarFiltroAsync(() => _hasta = valor ?? string.Empty);

    private Task CambiarDesdeNoValidoAsync(bool noValido) => CambiarFiltroAsync(() => _desdeNoValido = noValido);

    private Task CambiarHastaNoValidoAsync(bool noValido) => CambiarFiltroAsync(() => _hastaNoValido = noValido);

    private Task LimpiarFiltrosAsync() =>
        CambiarFiltroAsync(() =>
        {
            // El Trabajador es del listado: en el resumen no se ve ni tiene chip, y «Limpiar todo» no lo borra a escondidas.
            if (!EsResumen)
                _trabajador = string.Empty;
            _centro = _empresa = _desde = _hasta = string.Empty;
            _desdeNoValido = _hastaNoValido = false;
            _generacionFiltros++;
        });

    // «Quitar los filtros» del resumen vacío: solo los que vacían el resultado. Las fechas son el rango del informe (sin ellas ya no
    // hay informe) y el Trabajador es del listado, oculto aquí: borrarlos cambiaría la consulta del listado al volver a Registros.
    private Task QuitarFiltrosResumenAsync() => CambiarFiltroAsync(() => _centro = _empresa = string.Empty);

    private Task CambiarFiltroAsync(Action cambio)
    {
        cambio();
        _pagina = 1;
        return CargarAsync();
    }

    private Task CambiarPaginaAsync(int pagina)
    {
        _pagina = Math.Max(1, pagina);
        return CargarAsync();
    }

    private Task CambiarTamanoAsync(int tamano)
    {
        _tamanoPagina = tamano;
        _pagina = 1;
        return CargarAsync();
    }
}
