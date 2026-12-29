using System.Globalization;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Documentos;
using CaeManager.Web.Features.HerramientasPdf.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.HerramientasPdf.Pages;

/// <summary>
/// Dividir un PDF con varios documentos: elegir el PDF, marcar los cortes y elegir la salida. «Guardar en TALVEG» sigue
/// con un paso por documento, revisar y crear; «Descargar» entrega cada tramo como un PDF aparte (con
/// <see cref="ExtraerTramoPdfQuery"/>) y no guarda nada. La detección es local y solo sugiere; cada alta pasa por
/// <see cref="CrearDocumentosDesdeDivisionCommand"/>, que delega en el alta normal. La Empresa gestionada sale del selector de la barra lateral, y sin selección no se puede subir nada;
/// solo si de ahí no se deduce una sola y hay varias Empresas propias se elige aquí.
///
/// El original vive en el almacén temporal del circuito, no en memoria, y desaparece al crear o al salir: no se conserva.
/// </summary>
public partial class DividirPdf : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    /// <summary>Ancho con el que se rasteriza: el de «Grandes», que las otras dos escalan.</summary>
    private const int AnchoMiniaturaPixeles = 168;
    private const int AnchoVistaGrandePixeles = 720;

    /// <summary>Tope de vistas previas en un circuito; más allá, la página sale en blanco pero se puede cortar igual.</summary>
    private const int MaximoMiniaturas = 120;

    private const int MiniaturasPorVuelta = 12;

    /// <summary>
    /// Lo que las miniaturas de una pantalla pueden ocupar del presupuesto común: caben las <see cref="MaximoMiniaturas"/> de
    /// un A4 escaneado a color, y una sola pestaña abierta no deja sin memoria a las demás. Más allá, en blanco.
    /// </summary>
    private const long MaximoBytesMiniaturas = 64L * 1024 * 1024;

    private const string PrefijoUrlVista = "data:image/png;base64,";

    /// <summary>
    /// Por cada carácter de la dirección de una vista previa: dos de la cadena, que se queda mientras se vea, y uno de su copia
    /// en el lote que viaja al navegador.
    /// </summary>
    private const int BytesReservadosPorCaracter = 3;

    /// <summary>
    /// Una vista previa con la reserva que cubre su dirección. Sin <see cref="Url"/>, la página se convirtió y no cupo: se
    /// anota para no convertirla otra vez en cada repintado.
    /// </summary>
    private sealed record VistaPrevia(string? Url, ReservaMemoriaDocumentos? Reserva);

    private const string ClaveDividir = "dividir";
    private const string ClaveAsignar = "asignar";
    private const string ClaveRevisar = "revisar";

    private enum PasoAsistente { Subir, Dividir, Asignar, Revisar, Resultado }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private ICurrentUserService CurrentUserService { get; set; } = default!;
    [Inject] private PuertaAccesoDatos PuertaAccesoDatos { get; set; } = default!;
    [Inject] private CuotaSubidaMasiva CuotaSubidaMasiva { get; set; } = default!;
    [Inject] private IPresupuestoMemoriaDocumentos PresupuestoMemoria { get; set; } = default!;
    [Inject] private CaeManager.Application.DocumentosIa.Common.IRasterizadorPaginasPdfService Rasterizador { get; set; } = default!;
    [Inject] private IDisponibilidadHerramientasPdf Disponibilidad { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TimeProvider Reloj { get; set; } = default!;
    [Inject] private ILogger<DividirPdf> Logger { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosHerramientasPdf> Textos { get; set; } = default!;

    private readonly CancellationTokenSource _ciclo = new();
    private readonly Dictionary<int, VistaPrevia> _miniaturas = [];
    private readonly Dictionary<int, VistaPrevia> _grandes = [];
    private readonly HashSet<int> _grandesPedidas = [];

    private bool _inicializando = true;
    private bool _disponible;
    private bool _soloLectura;
    private bool _sinEmpresa;
    private bool _elegirEmpresaAqui;
    private bool _selectorVisible;
    private bool _cargando;
    private bool _creando;
    private bool _descargando;
    private int? _descargados;
    private IJSObjectReference? _modulo;
    private bool _firmado;
    private bool _textoLegible = true;
    private bool _desechado;
    private string? _error;
    private string _nombreOriginal = string.Empty;
    private string _horaCreacion = string.Empty;
    private int _tamanoPaginas = 112;
    private int _indiceTramo;
    private int? _paginaAmpliada;
    private Guid? _empresaId;
    private Guid? _tenantEsperadoId;
    private IReadOnlyList<EmpresaSelectorDto> _empresas = [];
    private PasoAsistente _paso = PasoAsistente.Subir;
    private EstadoDivisionPdf? _division;
    private AlmacenTemporalSubidaMasiva? _almacen;
    private ArchivoTemporal? _original;
    private CancellationTokenSource? _vistas;
    private List<(AsignacionTramo Asignacion, ResultadoTramoCreado Resultado)> _resultados = [];

    private bool PuedeSubir => !_sinEmpresa && !_soloLectura && _empresaId is not null && _tenantEsperadoId is not null;

    private static long LimiteDocumentoMb => LimitesArchivoSubido.TamanoMaximoBytes / (1024 * 1024);

    private string ClavePasoActual => _paso switch
    {
        PasoAsistente.Asignar => ClaveAsignar,
        PasoAsistente.Revisar => ClaveRevisar,
        _ => ClaveDividir,
    };

    private IReadOnlySet<string> PasosCompletados => _paso switch
    {
        PasoAsistente.Asignar => new HashSet<string> { ClaveDividir },
        PasoAsistente.Revisar => new HashSet<string> { ClaveDividir, ClaveAsignar },
        _ => new HashSet<string>(),
    };

    private IReadOnlyList<PasoDefinicion> Pasos(EstadoDivisionPdf division) =>
    [
        new(ClaveDividir, Textos["PasoDividir"]),
        new(ClaveAsignar, Textos[division.Rangos.Count == 1 ? "PasoAsignarUno" : "PasoAsignarVarios", division.Rangos.Count]),
        new(ClaveRevisar, Textos["PasoRevisar"]),
    ];

    protected override async Task OnInitializedAsync()
    {
        _disponible = await Disponibilidad.EstaDisponibleAsync(_ciclo.Token);
        if (!_disponible)
        {
            _inicializando = false;
            return;
        }

        // Por la puerta: la página se inicializa a la vez que el layout, que comparte el DbContext.
        _soloLectura = await PuertaAccesoDatos.EjecutarAsync(() => CurrentUserService.ObtenerRolEfectivoAsync()) == Roles.Consulta;
        var tenantOrigenId = await PuertaAccesoDatos.EjecutarAsync(() => CurrentUserService.ObtenerTenantOrigenIdAsync());
        if (!_desechado)
            _almacen = CuotaSubidaMasiva.CrearAlmacen(tenantOrigenId);

        var contexto = await PuertaAccesoDatos.EjecutarAsync(
            () => ContextoEmpresaActiva.ResolverAsync(Mediator, TenantActual, _ciclo.Token));
        _sinEmpresa = contexto.SinSeleccion;
        _selectorVisible = contexto.Activa is not null;
        _tenantEsperadoId = TenantActual.TenantId;

        // La Empresa gestionada sale del selector de la barra lateral o de la unica Empresa del Tenant. Ese selector
        // elige un Tenant, no una fila Empresa: el cruce es por nombre, y si no da una sola Empresa se elige aqui.
        if (!_sinEmpresa)
        {
            _empresas = await PuertaAccesoDatos.EjecutarAsync(
                () => Mediator.Send(new ObtenerEmpresasParaSelectorQuery(), _ciclo.Token));
            var coincidentes = contexto.Activa is { } activa
                ? _empresas.Where(e => string.Equals(e.RazonSocial, activa.Nombre, StringComparison.OrdinalIgnoreCase)).ToList()
                : [];
            if (coincidentes.Count == 1)
                _empresaId = coincidentes[0].Id;
            else if (_empresas.Count == 1)
                _empresaId = _empresas[0].Id;
            else if (_empresas.Count > 1)
                _elegirEmpresaAqui = true;
        }

        _inicializando = false;
    }

    private string? NombreEmpresaActiva => _empresas.FirstOrDefault(e => e.Id == _empresaId)?.RazonSocial;

    protected override async Task OnAfterRenderAsync(bool primeraVez)
    {
        await base.OnAfterRenderAsync(primeraVez);
        if (_division is not { } division || _desechado)
            return;

        var enPantalla = PaginasGrandesEnPantalla();
        foreach (var pagina in _grandes.Keys.Except(enPantalla).ToList())
        {
            if (_grandes.Remove(pagina, out var vista))
                vista.Reserva?.Dispose();
            _grandesPedidas.Remove(pagina);
        }

        foreach (var pagina in enPantalla)
            _ = CargarVistaGrandeAsync(pagina);
    }

    /// <summary>Las únicas que se conservan a tamaño de lectura: la del tramo abierto y la ampliada.</summary>
    private List<int> PaginasGrandesEnPantalla()
    {
        var paginas = new List<int>(2);
        if (_paso == PasoAsistente.Asignar && _division is { Rangos.Count: > 0 } division)
            paginas.Add(division.Rangos[Math.Clamp(_indiceTramo, 0, division.Rangos.Count - 1)].Inicial);
        if (_paginaAmpliada is { } ampliada)
            paginas.Add(ampliada);
        return paginas;
    }

    /// <summary>Vista de una sola pagina a tamano de lectura, bajo demanda: solo la del tramo abierto o ampliada.</summary>
    private async Task CargarVistaGrandeAsync(int pagina)
    {
        if (_almacen is not { } almacen || _original is not { } original || _vistas is not { } vistas || !_grandesPedidas.Add(pagina))
            return;

        var token = vistas.Token;
        ReservaMemoriaDocumentos? reserva = null;
        try
        {
            reserva = await PresupuestoMemoria.ReservarAsync(original.TamanoBytes, token);
            var contenido = await almacen.LeerAsync(original, token);
            var vista = (await Rasterizador.RasterizarAsync(contenido, [pagina - 1], AnchoVistaGrandePixeles, token))[0];
            if (token.IsCancellationRequested || vista.EsFallido)
                return;

            // Se pasó de página mientras se convertía: al volver se pedirá otra vez.
            if (!PaginasGrandesEnPantalla().Contains(pagina))
            {
                _grandesPedidas.Remove(pagina);
                return;
            }

            _grandes[pagina] = CrearVista(vista.Valor, long.MaxValue);
            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException or IOException)
        {
            RetenerSiSigueVivo(ex, ref reserva);
            if (token.IsCancellationRequested)
                return;
            _grandesPedidas.Remove(pagina);
            Logger.LogInformation("Dividir PDF sigue sin vista grande {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
        finally
        {
            reserva?.Dispose();
        }
    }

    /// <summary>Si el proceso que convertía el PDF puede seguir con él, su reserva no se devuelve hasta que conste que terminó.</summary>
    private static void RetenerSiSigueVivo(Exception ex, ref ReservaMemoriaDocumentos? reserva)
    {
        if (ex is not EntradaPdfRetenidaException retenida)
            return;
        retenida.RetenerHastaQueTermine(reserva);
        reserva = null;
    }

    private string? Grande(int pagina) => _grandes.GetValueOrDefault(pagina)?.Url;

    /// <summary>
    /// Reserva antes de crear la dirección, y no espera: sin hueco, o si pasa de <paramref name="disponible"/>, la página se
    /// queda en blanco. Quien la guarda la suelta al dejar de verla (<see cref="SoltarVistas"/>).
    /// </summary>
    private VistaPrevia CrearVista(byte[] png, long disponible)
    {
        var caracteres = PrefijoUrlVista.Length + (png.Length + 2) / 3 * 4;
        var bytes = (long)caracteres * BytesReservadosPorCaracter;
        if (bytes > disponible || !PresupuestoMemoria.TryReservar(bytes, out var reserva))
            return new VistaPrevia(null, null);

        var url = string.Create(caracteres, png, static (destino, origen) =>
        {
            PrefijoUrlVista.CopyTo(destino);
            Convert.TryToBase64Chars(origen, destino[PrefijoUrlVista.Length..], out _);
        });
        return new VistaPrevia(url, reserva);
    }

    private void SoltarVistas()
    {
        foreach (var vista in _miniaturas.Values.Concat(_grandes.Values))
            vista.Reserva?.Dispose();
        _miniaturas.Clear();
        _grandes.Clear();
        _grandesPedidas.Clear();
    }

    private void ElegirTamano(string valor) =>
        _tamanoPaginas = int.TryParse(valor, CultureInfo.InvariantCulture, out var tamano) ? tamano : _tamanoPaginas;

    private async Task CargarArchivoAsync(InputFileChangeEventArgs evento)
    {
        if (_cargando || _almacen is null || _empresaId is not { } empresaId || _tenantEsperadoId is null)
            return;

        var archivo = evento.File;
        _error = null;

        if (archivo.Size > LimitesDivisionPdf.TamanoMaximoOriginalBytes)
        {
            _error = Textos["ErrorDemasiadoGrande", LimitesDivisionPdf.TamanoMaximoOriginalMb];
            return;
        }

        _cargando = true;
        await InvokeAsync(StateHasChanged);
        ArchivoTemporal? guardado = null;
        try
        {
            guardado = await _almacen.GuardarAsync(
                () => archivo.OpenReadStream(LimitesDivisionPdf.TamanoMaximoOriginalBytes, _ciclo.Token),
                archivo.Size, LimitesDivisionPdf.TamanoMaximoOriginalBytes, cancellationToken: _ciclo.Token);

            Result<PreparacionDivisionPdf> preparacion;
            ReservaMemoriaDocumentos? reserva = await PresupuestoMemoria.ReservarAsync(guardado.TamanoBytes, _ciclo.Token);
            try
            {
                var contenido = await _almacen.LeerAsync(guardado, _ciclo.Token);
                preparacion = await Mediator.Send(new PrepararDivisionPdfQuery(contenido, empresaId), _ciclo.Token);
            }
            catch (EntradaPdfRetenidaException retenida)
            {
                // El proceso aparte que recibió el PDF no consta terminado y puede seguir referenciándolo: no se devuelve.
                retenida.RetenerHastaQueTermine(reserva);
                reserva = null;
                throw;
            }
            finally
            {
                reserva?.Dispose();
            }

            // Las propuestas, el catálogo y los avisos solo corresponden a la Empresa elegida al subir el PDF.
            if (_empresaId != empresaId)
            {
                _almacen.Eliminar(guardado);
                return;
            }

            if (preparacion.EsFallido)
            {
                _almacen.Eliminar(guardado);
                _error = MensajeDeLectura(preparacion.Error);
                return;
            }

            var preparado = preparacion.Valor;
            _original = guardado;
            _nombreOriginal = archivo.Name;
            _firmado = preparado.EstaFirmado;
            _textoLegible = preparado.TextoLegible;
            _division = new EstadoDivisionPdf(preparado.NumeroPaginas, preparado.Tramos, preparado.Catalogo);
            _paso = PasoAsistente.Dividir;
            _ = GenerarVistasAsync(guardado);
        }
        catch (Exception ex) when (ex is ArchivoTemporalDemasiadoGrandeException or CuotaSubidaMasivaSuperadaException
            or PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException or IOException)
        {
            if (guardado is not null)
                _almacen.Eliminar(guardado);
            if (_empresaId != empresaId)
                return;

            _error = ex switch
            {
                ArchivoTemporalDemasiadoGrandeException => Textos["ErrorDemasiadoGrande", LimitesDivisionPdf.TamanoMaximoOriginalMb],
                IOException => Textos["ErrorIlegible"],
                _ => Textos["ErrorSinEspacio"]
            };
        }
        finally
        {
            _cargando = false;
        }
    }

    private string MensajeDeLectura(Error error) => error.Codigo switch
    {
        ErroresDivisorPdf.ConContrasena => Textos["ErrorContrasena"],
        ErroresDivisorPdf.DemasiadoGrande => Textos["ErrorDemasiadoGrande", LimitesDivisionPdf.TamanoMaximoOriginalMb],
        ErroresDivisorPdf.DemasiadoComplejo => Textos["ErrorDemasiadoComplejo"],
        ErroresDivisorPdf.FaltanPaginas => Textos["ErrorFaltanPaginas"],
        ErroresDivisorPdf.Ilegible or ErroresDivisorPdf.DemasiadasPaginas => Textos["ErrorIlegible"],
        _ => error.Mensaje,
    };

    /// <summary>
    /// Mejor esfuerzo y local: una página sin vista previa se puede cortar igual. Se reparte el trabajo para que el
    /// circuito siga respondiendo mientras se generan.
    /// </summary>
    private async Task GenerarVistasAsync(ArchivoTemporal original)
    {
        var division = _division;
        if (_almacen is not { } almacen || division is null)
            return;

        _vistas?.Cancel();
        _vistas = CancellationTokenSource.CreateLinkedTokenSource(_ciclo.Token);
        var token = _vistas.Token;
        ReservaMemoriaDocumentos? reserva = null;
        try
        {
            reserva = await PresupuestoMemoria.ReservarAsync(original.TamanoBytes, token);
            var contenido = await almacen.LeerAsync(original, token);
            var total = Math.Min(division.NumeroPaginas, MaximoMiniaturas);
            var pendientesDeRepintar = 0;

            // Cada vuelta trae varias páginas: así el turno se suelta entre medias y la primera se ve cuanto antes.
            for (var hechas = 0; hechas < total;)
            {
                var pedidas = Enumerable.Range(hechas, Math.Min(MiniaturasPorVuelta, total - hechas)).ToList();
                var vistas = await Rasterizador.RasterizarAsync(contenido, pedidas, AnchoMiniaturaPixeles, token);
                token.ThrowIfCancellationRequested();
                var sinSitio = false;
                foreach (var vista in vistas)
                {
                    var pagina = ++hechas;
                    // El PDF agotó el proceso: las demás páginas lo volverían a agotar.
                    if (vista.EsFallido && vista.Error.Codigo == ErroresLecturaPdf.LimiteSuperado)
                        return;
                    if (vista.EsFallido)
                        continue;

                    var miniatura = CrearVista(vista.Valor, MaximoBytesMiniaturas - _miniaturas.Values.Sum(m => m.Reserva?.Bytes ?? 0));
                    if (miniatura.Url is null)
                    {
                        sinSitio = true;
                        continue;
                    }

                    _miniaturas[pagina] = miniatura;
                    pendientesDeRepintar++;
                }

                // Ninguna de esta vuelta cupo: convertir las demás ocuparía el turno para tirarlas.
                if (sinSitio && pendientesDeRepintar == 0)
                    return;

                if (pendientesDeRepintar > 0)
                {
                    pendientesDeRepintar = 0;
                    await InvokeAsync(StateHasChanged);
                }
            }

        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Se cambió de PDF o se retiró la página.
        }
        catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException or IOException)
        {
            RetenerSiSigueVivo(ex, ref reserva);
            Logger.LogInformation("Dividir PDF sigue sin vistas previas {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        }
        finally
        {
            reserva?.Dispose();
        }
    }

    private string? Miniatura(int pagina) => _miniaturas.GetValueOrDefault(pagina)?.Url;

    private void MoverPaginaAmpliada(int salto)
    {
        if (_paginaAmpliada is { } pagina && _division is { } division)
            _paginaAmpliada = Math.Clamp(pagina + salto, 1, division.NumeroPaginas);
    }

    private static Action<ChangeEventArgs> AlMarcarOmitido(AsignacionTramo asignacion) =>
        e => asignacion.Omitido = e.Value is true;

    private static Action<ChangeEventArgs> AlMarcarSinCaducidad(AsignacionTramo asignacion) =>
        e => asignacion.SinCaducidad = e.Value is true;

    // Durante una descarga no se tocan los cortes: la serie entrega los rangos con los que empezó.
    private void AlternarCorte(int pagina)
    {
        if (_descargando)
            return;
        _division?.AlternarCorte(pagina);
        _descargados = null;
    }

    private void ConfirmarPropuestas()
    {
        if (_descargando)
            return;
        _division?.ConfirmarPropuestas();
        _descargados = null;
    }

    private void IrAAsignar()
    {
        if (_descargando)
            return;
        _indiceTramo = 0;
        _error = null;
        _paso = PasoAsistente.Asignar;
    }

    private Task IrAlPasoAsync(string clave)
    {
        _error = null;
        _paso = clave switch
        {
            ClaveDividir => PasoAsistente.Dividir,
            ClaveAsignar => PasoAsistente.Asignar,
            _ => _paso,
        };
        return Task.CompletedTask;
    }

    private void AnteriorTramo()
    {
        if (_indiceTramo == 0)
            _paso = PasoAsistente.Dividir;
        else
            _indiceTramo--;
    }

    private void SiguienteTramo()
    {
        if (_division is null)
            return;

        if (_indiceTramo >= _division.Rangos.Count - 1)
            _paso = PasoAsistente.Revisar;
        else
            _indiceTramo++;
    }

    private void Corregir(int indice)
    {
        _indiceTramo = indice;
        _paso = PasoAsistente.Asignar;
    }

    private async Task CrearAsync()
    {
        if (_creando || _division is not { } division || _almacen is null || _original is null
            || _empresaId is not { } empresaId || _tenantEsperadoId is not { } tenantId)
            return;

        var tramos = division.TramosACrear();
        if (tramos.Count == 0)
            return;

        // El almacenamiento pide su propia reserva, con espera, para cifrar cada tramo mientras esta sigue retenida. No
        // puede esperarse a sí misma: las dos juntas caben en el presupuesto entero, o no se empieza. Lo que espere por las
        // reservas de otros vence en EsperaMaxima y corta el lote sin perder lo ya creado.
        if (!CabeEnElPresupuesto(LimitesDivisionPdf.MemoriaGuardarTramos(_original.TamanoBytes)))
            return;

        // Se toma con la pantalla viva: tras Dispose, _ciclo.Token lanza.
        var token = _ciclo.Token;
        _creando = true;
        _error = null;
        try
        {
            Result<IReadOnlyList<ResultadoTramoCreado>> creacion;
            // La copia del original y lo que se recibe del proceso aparte por cada tramo, de uno en uno.
            ReservaMemoriaDocumentos? reserva = await PresupuestoMemoria.ReservarAsync(
                LimitesDivisionPdf.MemoriaCreacionTramos(_original.TamanoBytes), token);
            try
            {
                var contenido = await _almacen.LeerAsync(_original, token);
                // El lote no se ata a la pantalla: salir de ella a mitad no lo corta, porque el resultado parcial solo
                // viviría en esta pantalla y la persona, sin verlo, duplicaría al repetir lo ya creado. Cada espera del
                // lote tiene su propio tope (el proceso aparte, las reservas), como en DividirAdjuntoPdfCommand. Sí se
                // corta al cerrarse el circuito, antes de que su DbContext se disponga. Un Command por tramo, cada uno por
                // la puerta de datos: entre un tramo y el siguiente la puerta queda libre, y la revalidación del circuito
                // entra y puede cortar el lote; la puerta solo se retiene lo que dura un tramo.
                creacion = await CreacionDivisionPdfPorTramos.CrearAsync(
                    Mediator, contenido, _nombreOriginal, tenantId, empresaId, tramos, Logger, PuertaAccesoDatos.AlCerrarse);
                if (creacion.EsExitoso && creacion.Valor.Any(r => r.EntradaRetenida))
                {
                    // Lote cortado con Documentos ya creados por un proceso aparte que no consta terminado: el resultado
                    // se muestra, pero la reserva del original tampoco se devuelve.
                    EntradaPdfRetenidaException.Retener(reserva);
                    reserva = null;
                }
            }
            catch (EntradaPdfRetenidaException retenida)
            {
                // Sin ningún Documento creado: el proceso aparte no consta terminado y la reserva no se devuelve.
                retenida.RetenerHastaQueTermine(reserva);
                reserva = null;
                throw;
            }
            finally
            {
                reserva?.Dispose();
            }

            if (SinNadieQueLoVea)
            {
                // Nadie va a mostrar el resultado: lo creado se ve en Documentos. El registro guarda el desenlace de cada
                // tramo, para poder reconstruir qué se creó y qué no: páginas, estado, Documento y código, sin nombres ni
                // contenido. Si la pantalla ya soltó sus recursos, no se toca su estado (RetirarOriginal cancelaría un _vistas
                // ya dispuesto); si solo se está cerrando el circuito, sigue como siempre y la soltará al desecharse.
                RegistrarResultadoSinPantalla(tramos, creacion);
                if (_desechado)
                    return;
            }

            if (creacion.EsFallido)
            {
                _error = creacion.Error.Codigo == CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado
                    ? Textos["ErrorTenantCambiado"]
                    : creacion.Error.Mensaje;
                return;
            }

            _resultados = creacion.Valor
                .Select(r => (division.Asignacion(new RangoPaginas(r.PaginaInicial, r.PaginaFinal)), r))
                .ToList();
            _horaCreacion = DiaDeNegocio.AhoraEnHoraPeninsular().ToString("HH:mm", CultureInfo.InvariantCulture);
            _paso = PasoAsistente.Resultado;
            RetirarOriginal();
        }
        catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException)
        {
            if (SinNadieQueLoVea)
                RegistrarCorteSinPantalla(tramos, CrearDocumentosDesdeDivisionCommandHandler.ErrorSinTurno, ex);
            _error = Textos["ErrorSinEspacio"];
        }
        catch (Exception ex) when (SinNadieQueLoVea && ex is not OutOfMemoryException)
        {
            // Lo que sale de aquí sale sin ningún Documento creado (con Documentos, CreacionDivisionPdfPorTramos corta el lote
            // y lo devuelve): el cierre del circuito, la salida de la pantalla durante la reserva o un fallo antes del primer
            // tramo. Nadie lo verá, así que el registro dice que ninguno se intentó; la excepción sigue su curso de siempre.
            RegistrarCorteSinPantalla(tramos, ex is OperationCanceledException
                ? CrearDocumentosDesdeDivisionCommandHandler.ErrorLoteCancelado
                : CrearDocumentosDesdeDivisionCommandHandler.ErrorFalloInterno, ex);
            throw;
        }
        finally
        {
            _creando = false;
        }
    }

    /// <summary>
    /// Nadie verá el resultado de Guardar: la pantalla ya se desechó, o el circuito se está cerrando, que corta el lote
    /// (<c>PuertaAccesoDatos.AlCerrarse</c>) antes de desechar la pantalla.
    /// </summary>
    private bool SinNadieQueLoVea => _desechado || PuertaAccesoDatos.Cerrada;

    /// <summary>
    /// El lote de Guardar se cortó sin crear nada con la pantalla ya cerrada: una línea por tramo con sus páginas, «no
    /// intentado» y el código de la causa (<see cref="CrearDocumentosDesdeDivisionCommandHandler.PrefijoNoIntentado"/>, como
    /// los que deja el corte del lote), y el tipo de la excepción. Nada del PDF ni del titular.
    /// </summary>
    private void RegistrarCorteSinPantalla(IReadOnlyList<TramoACrear> tramos, string causa, Exception? excepcion)
    {
        if (excepcion is not null)
            Logger.LogWarning("Dividir PDF cortó el lote con la pantalla ya cerrada sin crear ningún documento. {Diagnostico}",
                DiagnosticoExcepcion.Describir(excepcion));
        var codigo = CrearDocumentosDesdeDivisionCommandHandler.PrefijoNoIntentado + causa;
        foreach (var tramo in tramos)
            Logger.LogWarning("Dividir PDF, con la pantalla ya cerrada: páginas {PaginaInicial}-{PaginaFinal}, no intentado ({Codigo}).",
                tramo.PaginaInicial, tramo.PaginaFinal, codigo);
    }

    /// <summary>
    /// El resultado de Guardar cuando la pantalla ya se cerró: una línea por tramo con sus páginas, su estado (creado con su
    /// Documento, rechazado o demasiado grande con su código, sin confirmar) y, si el lote entero falló antes de crear nada, su
    /// código y cada tramo como no intentado. Nunca el detalle en texto, el nombre del PDF ni el titular: el registro no lleva
    /// datos personales ni contenido.
    /// </summary>
    private void RegistrarResultadoSinPantalla(IReadOnlyList<TramoACrear> tramos, Result<IReadOnlyList<ResultadoTramoCreado>> creacion)
    {
        if (creacion.EsFallido)
        {
            Logger.LogWarning("Dividir PDF terminó el lote con la pantalla ya cerrada sin crear ningún documento ({Codigo}).",
                creacion.Error.Codigo);
            RegistrarCorteSinPantalla(tramos, creacion.Error.Codigo, excepcion: null);
            return;
        }

        foreach (var tramo in creacion.Valor)
        {
            if (tramo.Estado == EstadoTramoCreado.Creado)
                Logger.LogInformation(
                    "Dividir PDF, con la pantalla ya cerrada: páginas {PaginaInicial}-{PaginaFinal}, {Estado}, Documento {DocumentoId}.",
                    tramo.PaginaInicial, tramo.PaginaFinal, tramo.Estado, tramo.DocumentoId);
            else
                Logger.LogWarning(
                    "Dividir PDF, con la pantalla ya cerrada: páginas {PaginaInicial}-{PaginaFinal}, {Estado} ({Codigo}).",
                    tramo.PaginaInicial, tramo.PaginaFinal, tramo.Estado, tramo.CodigoError ?? "sin código");
        }
    }

    /// <summary>
    /// Lo que se espera a que el navegador lea cada tramo. Como en Unir PDF: pasar un token propio anula el plazo por
    /// defecto de JS, y sin él un navegador que no tira del flujo retendría la reserva mientras viva el circuito.
    /// </summary>
    private static readonly TimeSpan PlazoDescarga = TimeSpan.FromMinutes(1);

    /// <summary>
    /// La salida «Descargar»: cada tramo, en orden, como un PDF aparte, sin crear ningún Documento. Por tramo hay una sola
    /// reserva: mientras se lee y se extrae cubre todo lo que coexiste (<see cref="LimitesDivisionPdf.MemoriaExtraccionTramo"/>),
    /// y en cuanto el tramo existe se reduce a él, sin soltarse nunca mientras el tramo sigue vivo, así que la espera del
    /// navegador no retiene el original pero el tramo nunca queda fuera del presupuesto. Un tramo que falla, por el
    /// motivo que sea, corta la serie y se dice cuál, para no dejar a medias una descarga que parezca completa.
    /// </summary>
    private async Task DescargarTramosAsync()
    {
        if (_descargando || _creando || _division is not { } division || _almacen is not { } almacen
            || _original is not { } original || _empresaId is not { } empresaId || _tenantEsperadoId is not { } tenantId)
            return;

        // Cada tramo reserva su pico entero; si pasa del presupuesto, la reserva se recortaría y no lo cubriría.
        if (!CabeEnElPresupuesto(LimitesDivisionPdf.MemoriaExtraccionTramo(original.TamanoBytes)))
            return;

        var rangos = division.Rangos;
        var nombre = _nombreOriginal;
        var token = _ciclo.Token;
        var entregados = 0;
        RangoPaginas? enCurso = null;
        var tenantCambiado = false;
        var tramoDemasiadoGrande = false;
        var tramoDemasiadoComplejo = false;
        var falloInterno = false;
        var empresaFuera = false;
        _descargando = true;
        _descargados = null;
        _error = null;
        try
        {
            foreach (var rango in rangos)
            {
                enCurso = rango;
                // Antes de extraer: así, entre la última comprobación de acceso de la extracción y la entrega del tramo no
                // queda ninguna espera (ni la del módulo, que solo se importa la primera vez).
                if (!await ImportarModuloDescargaAsync(token))
                    break;

                var entregado = await ExtraerYEntregarAsync(almacen, original, nombre, tenantId, empresaId, rango, token);
                if (entregado.Fallo is { } codigo)
                {
                    tenantCambiado = codigo == CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado;
                    tramoDemasiadoGrande = codigo == ErroresDivisorPdf.DemasiadoGrande;
                    tramoDemasiadoComplejo = codigo == ErroresDivisorPdf.DemasiadoComplejo;
                    falloInterno = codigo == ErroresDivisorPdf.FalloInterno;
                    empresaFuera = codigo == ObtenerCatalogoDivisionPdfQueryHandler.ErrorEmpresaNoGestionable;
                    break;
                }

                if (!entregado.Recibido)
                    break;

                entregados++;
                enCurso = null;
            }

            // Con otro Tenant en el selector o la Empresa fuera de alcance, reintentar no sirve, y lo ya descargado no se
            // puede deshacer: se dice cuánto salió. Un tramo demasiado grande tampoco cabe al reintentarlo igual.
            var descargado = entregados == 0 ? Textos["DescargaNinguna"].Value : Textos["DescargaParcial", entregados, rangos.Count].Value;
            if (tenantCambiado)
                _error = Textos["ErrorTenantCambiadoDescarga", descargado];
            else if (empresaFuera)
                _error = Textos["ErrorEmpresaFueraDescarga", descargado];
            else if (enCurso is { } fallido)
                _error = tramoDemasiadoGrande
                    ? Textos["ErrorTramoDemasiadoGrande", fallido.Inicial, fallido.Final, LimitesArchivoSubido.TamanoMaximoMb]
                    // El proceso aparte se quedó sin memoria, sin tiempo o murió: reintentar ocuparía otra vez el único turno.
                    : tramoDemasiadoComplejo
                        ? Textos["ErrorTramoDemasiadoComplejo", fallido.Inicial, fallido.Final]
                        // No se pudo usar el proceso aparte: el PDF no se llegó a juzgar, y no se dice que esté dañado.
                        : falloInterno
                            ? Textos["ErrorTramoFalloInterno", fallido.Inicial, fallido.Final]
                            : Textos["ErrorDescargaTramo", fallido.Inicial, fallido.Final];
        }
        catch (Exception ex) when (ex is PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException)
        {
            // Solo lanzan la reserva, su ampliación y el proceso aparte (sin turno, o sin constar terminado), dentro del
            // bucle y con el tramo ya en curso; el aviso genérico es solo por si eso cambiara.
            _error = enCurso is { } sinEspacio
                ? Textos["ErrorSinEspacioTramo", sinEspacio.Inicial, sinEspacio.Final]
                : Textos["ErrorSinEspacio"];
        }
        catch (IOException ex)
        {
            // El temporal del original ha desaparecido o el disco ha fallado: se dice qué tramo no salió.
            Logger.LogWarning("Dividir PDF no pudo leer el original para descargar un tramo {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            if (enCurso is { } fallido)
                _error = Textos["ErrorDescargaTramo", fallido.Inicial, fallido.Final];
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // La pantalla se ha desechado: no queda nadie a quien avisar.
        }
        finally
        {
            _descargando = false;
            // Si a mitad se cambió de PDF, el recuento ya no describe lo que hay en pantalla.
            _descargados = entregados > 0 && ReferenceEquals(_division, division) ? entregados : null;
        }
    }

    /// <summary>
    /// Un tramo: lo extrae con su reserva, y si sale, lo entrega. <c>Fallo</c> es el código por el que no se entregó sin
    /// llegar al navegador; <c>Recibido</c>, si el navegador lo leyó.
    /// </summary>
    private async Task<(string? Fallo, bool Recibido)> ExtraerYEntregarAsync(AlmacenTemporalSubidaMasiva almacen,
        ArchivoTemporal original, string nombre, Guid tenantId, Guid empresaId, RangoPaginas rango, CancellationToken token)
    {
        ReservaMemoriaDocumentos? reserva = await PresupuestoMemoria.ReservarAsync(LimitesDivisionPdf.MemoriaExtraccionTramo(original.TamanoBytes), token);
        try
        {
            Result<TramoPdfExtraido> tramo;
            try
            {
                tramo = await ExtraerTramoAsync(almacen, original, nombre, tenantId, empresaId, rango, token);
            }
            catch (EntradaPdfRetenidaException retenida)
            {
                // El proceso aparte que recibió el original no consta terminado y puede seguir referenciándolo.
                retenida.RetenerHastaQueTermine(reserva);
                reserva = null;
                throw;
            }

            if (tramo.EsFallido)
                return (tramo.Error.Codigo, false);

            // Lo último antes de entregar, sin ninguna espera detrás hasta el navegador: si el Tenant activo ya no es el
            // del inicio, el tramo no sale de TALVEG. La Empresa la acaba de comprobar la extracción, en su última espera.
            if (TenantActual.TenantId != tenantId)
                return (CrearDocumentosDesdeDivisionCommandHandler.ErrorTenantCruzado, false);

            using var exceso = CubrirSoloElTramo(reserva, tramo.Valor.Contenido.Length);
            return (null, await EntregarTramoAsync(tramo.Valor, token));
        }
        finally
        {
            reserva?.Dispose();
        }
    }

    /// <summary>
    /// <see cref="IPresupuestoMemoriaDocumentos.ReservarAsync"/> recorta al presupuesto entero lo que pase de él: una
    /// operación cuyo pico no cabe entero no se empieza, porque la reserva no lo cubriría. Se avisa en vez de esperar, porque
    /// reintentar no lo cambia.
    /// </summary>
    private bool CabeEnElPresupuesto(long bytes)
    {
        if (bytes <= PresupuestoMemoria.Maximo)
            return true;

        Logger.LogWarning("Dividir PDF no empieza: necesita {Bytes} bytes y el presupuesto de memoria es de {Maximo}.", bytes, PresupuestoMemoria.Maximo);
        _descargados = null;
        _error = Textos["ErrorPdfExcedePresupuesto"];
        return false;
    }

    /// <summary>Importa el módulo de descarga la primera vez; <c>false</c> si el navegador no lo carga en el plazo.</summary>
    private async Task<bool> ImportarModuloDescargaAsync(CancellationToken token)
    {
        if (_modulo is not null)
            return true;

        using var vencimiento = new CancellationTokenSource(PlazoDescarga, Reloj);
        using var plazo = CancellationTokenSource.CreateLinkedTokenSource(token, vencimiento.Token);
        try
        {
            _modulo = await JS.InvokeAsync<IJSObjectReference>("import", plazo.Token, "./js/descarga-pdf-unido.js");
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && vencimiento.IsCancellationRequested)
        {
            Logger.LogWarning("Dividir PDF: el navegador no cargó el módulo de descarga en {Plazo}.", PlazoDescarga);
            return false;
        }
        catch (JSException ex)
        {
            Logger.LogWarning("Dividir PDF no pudo cargar el módulo de descarga {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }

    /// <summary>Lee el original y extrae un tramo; la copia del original no sobrevive a este método.</summary>
    private async Task<Result<TramoPdfExtraido>> ExtraerTramoAsync(AlmacenTemporalSubidaMasiva almacen, ArchivoTemporal original,
        string nombre, Guid tenantId, Guid empresaId, RangoPaginas rango, CancellationToken token)
    {
        var contenido = await almacen.LeerAsync(original, token);
        return await Mediator.Send(
            new ExtraerTramoPdfQuery(contenido, nombre, tenantId, empresaId, rango.Inicial, rango.Final), token);
    }

    /// <summary>
    /// Deja la reserva de la extracción en lo que ocupa el tramo, que sigue vivo hasta que el navegador lo recibe. El tramo
    /// no puede pasar de <see cref="LimitesDivisionPdf.TamanoMaximoTramo"/>, que la reserva cubre dos veces; si aun así
    /// ocupara más, amplía sin esperar (esperar reteniendo una reserva puede esperar a sí misma) o falla cerrado.
    /// </summary>
    /// <returns>La ampliación, si hizo falta; quien llama la suelta junto con la reserva.</returns>
    /// <exception cref="PresupuestoMemoriaAgotadoException">El tramo no cabe ahora junto a lo ya reservado.</exception>
    private ReservaMemoriaDocumentos? CubrirSoloElTramo(ReservaMemoriaDocumentos reserva, long bytesTramo)
    {
        if (bytesTramo <= reserva.Bytes)
        {
            reserva.ReducirA(bytesTramo);
            return null;
        }

        return PresupuestoMemoria.TryReservar(bytesTramo - reserva.Bytes, out var exceso)
            ? exceso
            : throw new PresupuestoMemoriaAgotadoException();
    }

    /// <summary>
    /// Entrega un tramo al navegador como flujo; vuelve cuando lo ha leído, ha fallado o vence el plazo. El módulo ya está
    /// importado (<see cref="ImportarModuloDescargaAsync"/>): la primera espera de aquí es ya la entrega.
    /// </summary>
    private async Task<bool> EntregarTramoAsync(TramoPdfExtraido tramo, CancellationToken token)
    {
        using var vencimiento = new CancellationTokenSource(PlazoDescarga, Reloj);
        using var plazo = CancellationTokenSource.CreateLinkedTokenSource(token, vencimiento.Token);
        try
        {
            using var referencia = new DotNetStreamReference(new MemoryStream(tramo.Contenido, writable: false));
            await _modulo!.InvokeVoidAsync("descargarPdf", plazo.Token, tramo.NombreArchivo, referencia);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && vencimiento.IsCancellationRequested)
        {
            Logger.LogWarning("Dividir PDF: el navegador no leyó un tramo en {Plazo}; se suelta.", PlazoDescarga);
            return false;
        }
        catch (JSException ex)
        {
            Logger.LogWarning("Dividir PDF no pudo iniciar la descarga de un tramo {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            return false;
        }
    }

    private void RetirarOriginal()
    {
        _vistas?.Cancel();
        if (_original is not null)
            _almacen?.Eliminar(_original);
        _original = null;
        SoltarVistas();
    }

    private Task ReiniciarAsync()
    {
        if (_descargando)
            return Task.CompletedTask;
        RetirarOriginal();
        _division = null;
        _resultados = [];
        _error = null;
        _descargados = null;
        _firmado = false;
        _textoLegible = true;
        _indiceTramo = 0;
        _paso = PasoAsistente.Subir;
        return Task.CompletedTask;
    }

    private string TextoPaginas(RangoPaginas rango) =>
        rango.Paginas == 1 ? Textos["Pagina", rango.Inicial] : Textos["Paginas", rango.Inicial, rango.Final];

    /// <summary>Motivo legible, sin porcentajes: el usuario tiene que poder comprobarlo en la página citada.</summary>
    private string TextoMotivo(TramoDetectado tramo) => tramo.PaginaMotivo is { } pagina
        ? Textos[$"Motivo{tramo.Motivo}", pagina]
        : Textos[$"Motivo{tramo.Motivo}"];

    private string TextoCaducidad(EstadoDivisionPdf division, AsignacionTramo asignacion)
    {
        if (division.Tipo(asignacion.TipoDocumentoId) is { VencimientoAutomatico: true })
            return Textos["CaducidadAutomaticaCorta"];
        if (asignacion.SinCaducidad)
            return Textos["SinCaducidad"];
        return asignacion.FechaCaducidad?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? Textos["SinFecha"];
    }

    private string TextoPendientes(IReadOnlyList<DatoPendiente> pendientes) =>
        Textos["FaltaParaCrear", string.Join(", ", pendientes.Select(p => Textos[$"Falta{p}"].Value))];

    private static string Texto(Guid? id) => id?.ToString() ?? string.Empty;

    private static Guid? Identificador(string valor) => Guid.TryParse(valor, out var id) ? id : null;

    public void Dispose()
    {
        _desechado = true;
        _ciclo.Cancel();
        _vistas?.Dispose();
        SoltarVistas();
        _almacen?.Dispose();
        _ciclo.Dispose();
        if (_modulo is not null)
            _ = _modulo.DisposeAsync().AsTask().ContinueWith(_ => { }, TaskScheduler.Default);
    }
}
