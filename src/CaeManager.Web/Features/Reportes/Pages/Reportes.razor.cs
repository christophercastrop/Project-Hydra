using CaeManager.Domain.Common;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Reportes.Commands.RegistrarHistorialInforme;
using CaeManager.Application.Reportes.Queries;
using CaeManager.Application.Reportes.Queries.ObtenerHistorialInformes;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Reportes;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Reportes.Pages;

public partial class Reportes : CaeManager.Web.Components.PaginaInteractiva
{
    // El título y la descripción visibles salen de TextosReportes
    // (TituloInforme/DescripcionInforme): aquí solo queda el orden de la
    // biblioteca, que las flechas y las referencias de foco necesitan fijo.
    private sealed record DefinicionInforme(string Id);

    /// <summary>
    /// Lo que pedía «Generar vista previa» en el momento de pulsarlo. La vista
    /// previa, las descargas y el adjunto de «Enviar por Comunicaciones» salen
    /// de aquí y no de los filtros vigentes: antes, generar para un cliente
    /// empresarial y cambiar después de cliente dejaba en pantalla las filas
    /// del primero mientras «Descargar PDF» bajaba las del segundo.
    /// </summary>
    private sealed record InformeGenerado(string Tipo, Guid? ClienteId, Guid? CentroId, bool IncluirVigentes, DateTime GeneradoEn);

    internal const string TipoVigencia = "vigencia";
    internal const string TipoIncidencias = "incidencias";
    internal const string TipoAsignaciones = "asignaciones";

    /// <summary>
    /// "Incidencias" del mockup describe "vencidos, rechazos de portal y
    /// bloqueos del periodo" — ni rechazo de portal ni bloqueo de periodo
    /// existen como concepto de dominio en ningún sitio de la app, así que
    /// la descripción real solo promete lo que GenerarInformeVigenciaQuery
    /// puede entregar de verdad: vencidos y urgentes. Por el mismo motivo
    /// "Vigencia documental" no dice "documentos exigidos": la consulta lista
    /// los documentos que existen, no los que un requisito exige (un
    /// documento que falta no sale en el informe).
    /// </summary>
    private static readonly IReadOnlyList<DefinicionInforme> Informes =
    [
        new(TipoVigencia),
        new(TipoIncidencias),
        new(TipoAsignaciones)
    ];

    private string TituloInforme(string tipo) => tipo switch
    {
        TipoVigencia => Textos["InformeVigenciaTitulo"].Value,
        TipoIncidencias => Textos["InformeIncidenciasTitulo"].Value,
        TipoAsignaciones => Textos["InformeAsignacionesTitulo"].Value,
        _ => throw new ArgumentOutOfRangeException(nameof(tipo), tipo, null)
    };

    private string DescripcionInforme(string tipo) => tipo switch
    {
        TipoVigencia => Textos["InformeVigenciaDescripcion"].Value,
        TipoIncidencias => Textos["InformeIncidenciasDescripcion"].Value,
        TipoAsignaciones => Textos["InformeAsignacionesDescripcion"].Value,
        _ => throw new ArgumentOutOfRangeException(nameof(tipo), tipo, null)
    };

    // Se construye una sola vez: ProgresoConMensajes reinicia la rotación
    // cuando recibe otra lista.
    private IReadOnlyList<string>? _mensajesGenerando;

    private IReadOnlyList<string> MensajesGenerando => _mensajesGenerando ??=
        [Textos["ProgresoReuniendo"].Value, Textos["ProgresoCalculando"].Value, Textos["ProgresoComponiendo"].Value];

    /// <summary>
    /// Espera mínima deliberada (mismo orden que el mockup): la consulta es
    /// casi instantánea y sin ella la barra de progreso sería un parpadeo.
    /// </summary>
    private static readonly TimeSpan EsperaMinima = TimeSpan.FromMilliseconds(1400);

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private PuertaAccesoDatos PuertaAccesoDatos { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;

    // Deep-link desde Centro 360 ("Generar informe del centro") y, por
    // simetría, desde donde haga falta preseleccionar cliente/centro sin
    // reconstruir la pantalla — mismo patrón que /visitas?centroId=.
    // Cambiar el filtro en pantalla reescribe estos parámetros en la URL
    // (ver SincronizarUrl): recargar o compartir el enlace reproduce lo que
    // se ve, y «Quitar el filtro» no deja un clienteId viejo esperando al F5.
    [SupplyParameterFromQuery(Name = "clienteId")]
    public string? ClienteIdQuery { get; set; }

    [SupplyParameterFromQuery(Name = "centroId")]
    public string? CentroIdQuery { get; set; }

    private string _tipoInforme = TipoVigencia;
    private IReadOnlyList<ClienteSelectorDto> _clientesDisponibles = [];
    private IReadOnlyList<CentroSelectorDto> _centrosDisponibles = [];
    private bool _cargandoCentros;
    private string _clienteId = string.Empty;
    private string _centroId = string.Empty;
    private bool _incluirVigentes = true;

    private bool _generando;
    private bool _errorGeneracion;
    private bool _sinInforme;
    private bool _errorRegistroHistorial;
    private InformeGenerado? _generado;
    private InformeVigenciaDto? _informeVigencia;
    private InformeAsignacionesDto? _informeAsignaciones;

    private bool _cargandoHistorial = true;
    private bool _errorHistorial;
    private IReadOnlyList<HistorialInformeDto> _historial = [];
    private readonly Dictionary<Guid, string> _usuariosPorId = [];

    // Cada carga que escribe estado tras un await lleva su número de
    // solicitud; si al volver ya no es la última, la respuesta se descarta.
    // Sin esto, los centros de un cliente elegido antes y resuelto después
    // se ofrecían bajo el cliente elegido ahora, y una vista previa pedida
    // con los filtros anteriores se pintaba bajo los nuevos.
    private int _solicitudCentros;
    private int _solicitudInforme;
    private int _solicitudHistorial;

    private DefinicionInforme InformeActual => Informes.First(i => i.Id == _tipoInforme);
    private bool SinCliente => string.IsNullOrEmpty(_clienteId);
    private bool EsVigencia => _tipoInforme == TipoVigencia;

    private IReadOnlyList<OpcionBuscable> OpcionesCliente =>
        _clientesDisponibles.Select(c => new OpcionBuscable(c.Id.ToString(), c.RazonSocial)).ToList();

    private bool _cargandoClientes;
    private bool _falloClientes;
    private bool ClientePendiente => _falloClientes
        || ClienteIdActual is { } id && !_clientesDisponibles.Any(c => c.Id == id);
    private bool CentroPendiente => CentroIdActual is { } id && !_centrosDisponibles.Any(c => c.Id == id);

    protected override async Task OnInitializedAsync()
    {
        // El enlace fija el destino antes del primer await. Un selector que falla
        // no equivale a haber elegido toda la cartera o todos los Centros.
        AplicarEnlace();

        await CargarFiltrosAsync();
        await CargarHistorialAsync();
    }

    private static string IdDelEnlace(string? valor) =>
        Guid.TryParse(valor, out var id) ? id.ToString() : string.Empty;

    private bool SeleccionarClienteEmpresarial(string valor)
    {
        if (valor == _clienteId) return false;
        _clienteId = valor;
        return true;
    }

    private bool AplicarEnlace()
    {
        var cambio = SeleccionarClienteEmpresarial(IdDelEnlace(ClienteIdQuery));
        var centro = IdDelEnlace(CentroIdQuery);
        if (!cambio && centro == _centroId) return false;
        _centroId = centro;
        return true;
    }

    protected override async Task OnParametersSetAsync()
    {
        // Blazor puede mantener esta instancia al navegar a otro informe.
        // La navegación que genera SincronizarUrl ya tiene estos criterios.
        if (!AplicarEnlace()) return;
        _solicitudCentros++;
        _cargandoCentros = false;
        _centrosDisponibles = [];
        InvalidarVistaPrevia();

        // La lectura en curso validará el último enlace al terminar.
        if (_cargandoClientes) return;
        if (ClientePendiente)
            await CargarFiltrosAsync();
        else
            await CargarCentrosAsync();
    }

    private async Task CargarFiltrosAsync()
    {
        _cargandoClientes = true;
        try
        {
            _clientesDisponibles = await Mediator.Send(new ObtenerClientesParaSelectorQuery());
            _falloClientes = false;
        }
        catch (Exception)
        {
            _falloClientes = true;
        }
        finally
        {
            _cargandoClientes = false;
        }

        if (ClientePendiente)
        {
            _errorGeneracion = true;
            return;
        }
        await CargarCentrosAsync();
    }

    private async Task CargarHistorialAsync()
    {
        var solicitud = ++_solicitudHistorial;
        _cargandoHistorial = true;
        _errorHistorial = false;
        StateHasChanged();

        try
        {
            var historial = await Mediator.Send(new ObtenerHistorialInformesQuery());
            if (solicitud != _solicitudHistorial) return;

            var idsFaltantes = historial.Select(h => h.GeneradoPorUsuarioId).Distinct()
                .Where(id => !_usuariosPorId.ContainsKey(id)).ToList();

            await PuertaAccesoDatos.EjecutarAsync(async () =>
            {
                foreach (var id in idsFaltantes)
                {
                    var usuario = await Mediator.Send(new ObtenerNombreCuentaQuery(id));
                    _usuariosPorId[id] = usuario?.NombreCompleto ?? usuario?.Email ?? Textos["UsuarioEliminado"].Value;
                }
            });
            if (solicitud != _solicitudHistorial) return;

            _historial = historial;
        }
        catch (Exception)
        {
            // Antes un fallo aquí se tragaba y el panel decía «Todavía no se ha
            // generado ningún informe», que es otra cosa.
            if (solicitud != _solicitudHistorial) return;
            _historial = [];
            _errorHistorial = true;
        }
        finally
        {
            if (solicitud == _solicitudHistorial)
                _cargandoHistorial = false;
        }
    }

    private string NombreUsuario(Guid id) => _usuariosPorId.GetValueOrDefault(id, "—");

    private void SeleccionarInforme(string tipo)
    {
        if (tipo == _tipoInforme) return;

        _tipoInforme = tipo;
        if (tipo == TipoIncidencias) _incluirVigentes = false;
        else if (tipo == TipoVigencia) _incluirVigentes = true;
        InvalidarVistaPrevia();
    }

    // --- Biblioteca como radiogroup de WAI-ARIA ---

    private readonly ElementReference[] _referenciasInformes = new ElementReference[Informes.Count];

    // La opción que una flecha acaba de marcar y que aún no tiene el foco. El
    // foco se da DESPUÉS del render, cuando ya lleva tabindex="0": darlo antes
    // lo pondría en un botón que el propio render está a punto de cambiar.
    private int? _informePorEnfocar;

    /// <summary>
    /// Flechas circulares en el orden visual de la biblioteca: abajo/derecha
    /// a la siguiente, arriba/izquierda a la anterior. Marcar pasa por
    /// <see cref="SeleccionarInforme"/>, así que invalida la vista previa
    /// igual que el clic.
    /// </summary>
    private void ManejarTeclaInforme(KeyboardEventArgs e, int indiceActual)
    {
        var destino = e.Key switch
        {
            "ArrowDown" or "ArrowRight" => (indiceActual + 1) % Informes.Count,
            "ArrowUp" or "ArrowLeft" => (indiceActual - 1 + Informes.Count) % Informes.Count,
            _ => -1
        };

        if (destino < 0) return;

        SeleccionarInforme(Informes[destino].Id);
        _informePorEnfocar = destino;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_informePorEnfocar is { } indice)
        {
            _informePorEnfocar = null;
            await _referenciasInformes[indice].FocusAsync();
        }

        await SincronizarObservadorVistaPreviaAsync();
    }

    // --- Vista previa acotada al viewport: desbordamiento y botones de desplazamiento ---
    //
    // El panel de la hoja tiene altura máxima y desplaza por dentro. Un informe
    // largo (131 documentos de vigencia) desborda; uno corto, no. Los botones
    // «Ir al principio» e «Ir al final» solo se activan cuando desborda. Lo mide
    // el navegador (vista-previa-informe.js, ResizeObserver) y avisa por
    // CambiarDesbordamientoVistaPrevia: ni la ventana redimensionada ni el cambio
    // de zoom repintan la página, así que no se puede deducir desde C#.

    private const string ModuloVistaPrevia = "./js/vista-previa-informe.js";
    internal const string DestinoInicio = "inicio";
    internal const string DestinoFinal = "final";

    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;

    private ElementReference _mesaVistaPrevia;
    private IJSObjectReference? _moduloVistaPrevia;
    private DotNetObjectReference<Reportes>? _referenciaDotNet;
    private bool _observandoVistaPrevia;
    private bool _vistaPreviaDesborda;
    private bool _desechado;

    private async Task SincronizarObservadorVistaPreviaAsync()
    {
        if (_desechado) return;

        try
        {
            if (TienePlan && !_observandoVistaPrevia)
            {
                _observandoVistaPrevia = true;
                var modulo = _moduloVistaPrevia ??= await JsRuntime.InvokeAsync<IJSObjectReference>("import", ModuloVistaPrevia);

                // Se salió de la página mientras llegaba el módulo: DisposeAsync ya pasó sin
                // nada que retirar y lo que se cree ahora no lo libraría nadie.
                if (_desechado)
                {
                    _moduloVistaPrevia = null;
                    await modulo.DisposeAsync();
                    return;
                }

                _referenciaDotNet ??= DotNetObjectReference.Create(this);
                await modulo.InvokeVoidAsync("observarDesbordamiento", _mesaVistaPrevia, _referenciaDotNet);
            }
            else if (!TienePlan && _observandoVistaPrevia)
            {
                // La mesa ya no está en el DOM: su observador sobra y el estado
                // «desborda» de la hoja anterior no vale para la siguiente.
                _observandoVistaPrevia = false;
                _vistaPreviaDesborda = false;
                if (_moduloVistaPrevia is not null)
                    await _moduloVistaPrevia.InvokeVoidAsync("desconectar");
            }
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
    }

    [JSInvokable]
    public async Task CambiarDesbordamientoVistaPrevia(bool desborda)
    {
        if (_desechado || desborda == _vistaPreviaDesborda) return;

        await InvokeAsync(() =>
        {
            _vistaPreviaDesborda = desborda;
            StateHasChanged();
        });
    }

    private async Task DesplazarVistaPreviaAsync(string destino)
    {
        if (!_vistaPreviaDesborda || _desechado) return;

        try
        {
            _moduloVistaPrevia ??= await JsRuntime.InvokeAsync<IJSObjectReference>("import", ModuloVistaPrevia);
            await _moduloVistaPrevia.InvokeVoidAsync("desplazar", _mesaVistaPrevia, destino);
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _desechado = true;

        // En una navegación el circuito puede estar ya desconectado: no es un error real.
        try
        {
            if (_moduloVistaPrevia is { } modulo)
            {
                _moduloVistaPrevia = null;
                if (_observandoVistaPrevia) await modulo.InvokeVoidAsync("desconectar");
                await modulo.DisposeAsync();
            }
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
        finally
        {
            _referenciaDotNet?.Dispose();
        }
    }

    private async Task CambiarClienteAsync(string clienteId)
    {
        if (!SeleccionarClienteEmpresarial(clienteId)) return;
        _centroId = string.Empty;
        InvalidarVistaPrevia();
        SincronizarUrl();
        await CargarCentrosAsync();
    }

    private Task QuitarFiltroClienteAsync() => CambiarClienteAsync(string.Empty);

    private void CambiarCentro(string centroId)
    {
        if (centroId == _centroId) return;

        _centroId = centroId;
        InvalidarVistaPrevia();
        SincronizarUrl();
    }

    private void CambiarIncluirVigentes() => InvalidarVistaPrevia();

    private async Task CargarCentrosAsync()
    {
        var solicitud = ++_solicitudCentros;
        _centrosDisponibles = [];

        if (ClienteIdActual is not { } clienteId)
        {
            _cargandoCentros = false;
            return;
        }

        _cargandoCentros = true;
        try
        {
            var centros = await Mediator.Send(new ObtenerCentrosParaSelectorQuery(clienteId));
            if (solicitud != _solicitudCentros) return;

            _centrosDisponibles = centros;
        }
        catch (Exception)
        {
            if (solicitud != _solicitudCentros) return;
            _centrosDisponibles = [];
        }
        finally
        {
            if (solicitud == _solicitudCentros)
            {
                _cargandoCentros = false;
                _errorGeneracion = CentroPendiente;
            }
        }
    }

    /// <summary>
    /// Cualquier cambio de filtro deja sin valor la vista previa que hubiera
    /// —y la que estuviera en camino—: lo que se ve y lo que se descarga tiene
    /// que corresponder a los filtros que el usuario tiene delante.
    /// </summary>
    private void InvalidarVistaPrevia()
    {
        _solicitudInforme++;
        _generando = false;
        _errorGeneracion = ClientePendiente || CentroPendiente;
        _sinInforme = false;
        _errorRegistroHistorial = false;
        _generado = null;
        _informeVigencia = null;
        _informeAsignaciones = null;
    }

    private void SincronizarUrl()
    {
        var (cliente, centro) = FiltrosActuales;
        var destino = Navegacion.GetUriWithQueryParameters(new Dictionary<string, object?>
        {
            ["clienteId"] = cliente?.ToString(),
            ["centroId"] = centro?.ToString()
        });

        if (destino != Navegacion.Uri)
            Navegacion.NavigateTo(destino, replace: true);
    }

    private Guid? ClienteIdActual => Guid.TryParse(_clienteId, out var id) ? id : null;
    private Guid? CentroIdActual => Guid.TryParse(_centroId, out var id) ? id : null;
    private (Guid? ClienteEmpresarial, Guid? Centro) FiltrosActuales => (ClienteIdActual, CentroIdActual);

    private bool TienePlan => _generado is not null && (_informeVigencia is not null || _informeAsignaciones is not null);

    private string EnlaceExportar(string extension)
    {
        var generado = _generado!;
        var baseRuta = generado.Tipo == TipoAsignaciones ? "/reportes/asignaciones" : "/reportes/vigencia";

        // Guid? no admite bindear una query string vacía ("clienteId=") —
        // el parámetro tiene que faltar del todo para que el minimal API lo
        // trate como null (bug real encontrado al verificar en navegador:
        // "clienteId=&centroId=" devolvía 400 Bad Request).
        var parametros = new List<string>();
        if (generado.ClienteId is { } clienteId) parametros.Add($"clienteId={clienteId}");
        if (generado.CentroId is { } centroId) parametros.Add($"centroId={centroId}");
        if (generado.Tipo != TipoAsignaciones) parametros.Add($"incluirVigentes={generado.IncluirVigentes.ToString().ToLowerInvariant()}");

        return parametros.Count == 0 ? $"{baseRuta}.{extension}" : $"{baseRuta}.{extension}?{string.Join('&', parametros)}";
    }

    private async Task GenerarVistaPreviaAsync()
    {
        if (_cargandoClientes || _cargandoCentros) return;

        InvalidarVistaPrevia();
        var solicitud = _solicitudInforme;
        var tipo = _tipoInforme;
        var (clienteId, centroId) = FiltrosActuales;
        var incluirVigentes = tipo != TipoAsignaciones && _incluirVigentes;

        _generando = true;
        StateHasChanged();

        try
        {
            if (ClientePendiente)
                await CargarFiltrosAsync();
            else if (CentroPendiente)
                await CargarCentrosAsync();

            if (solicitud != _solicitudInforme || ClientePendiente || CentroPendiente) return;
            _errorGeneracion = false;

            var vigencia = tipo == TipoAsignaciones
                ? Task.FromResult<InformeVigenciaDto?>(null)
                : Mediator.Send(new GenerarInformeVigenciaQuery(clienteId, centroId, incluirVigentes));
            var asignaciones = tipo == TipoAsignaciones
                ? Mediator.Send(new GenerarInformeAsignacionesQuery(clienteId, centroId))
                : Task.FromResult<InformeAsignacionesDto?>(null);

            await Task.WhenAll(vigencia, asignaciones, Task.Delay(EsperaMinima));
            if (solicitud != _solicitudInforme) return;

            _informeVigencia = await vigencia;
            _informeAsignaciones = await asignaciones;
            _generando = false;

            // Null = el cliente empresarial o el centro pedido cae fuera de la
            // cartera del usuario (ver GenerarInformeVigenciaQuery). El
            // selector ya viene acotado, así que solo pasa si la cartera
            // cambió desde que se cargó la página: no hay informe que enseñar
            // ni nada que registrar.
            if (_informeVigencia is null && _informeAsignaciones is null)
            {
                _sinInforme = true;
                return;
            }

            _generado = new InformeGenerado(tipo, clienteId, centroId, incluirVigentes, DiaDeNegocio.AhoraEnHoraPeninsular());
        }
        catch (Exception)
        {
            if (solicitud != _solicitudInforme) return;
            _informeVigencia = null;
            _informeAsignaciones = null;
            _generado = null;
            _errorGeneracion = true;
            return;
        }
        finally
        {
            if (solicitud == _solicitudInforme)
                _generando = false;
        }

        await RegistrarEnHistorialAsync(solicitud, tipo, clienteId);
    }

    /// <summary>
    /// Anotar en el historial es posterior a tener la vista previa: si falla,
    /// el informe sigue siendo válido y se dice aparte, en el propio panel.
    /// </summary>
    private async Task RegistrarEnHistorialAsync(int solicitud, string tipo, Guid? clienteId)
    {
        StateHasChanged();

        var nombreCliente = clienteId is not null
            ? _clientesDisponibles.FirstOrDefault(c => c.Id == clienteId)?.RazonSocial
            : null;

        try
        {
            // El historial persiste el título tal como se ve, en la cultura
            // del usuario que genera: hoy es-ES y ca-ES dicen lo mismo, pero
            // cuando el catalán se traduzca el historial mezclará idiomas.
            await Mediator.Send(new RegistrarHistorialInformeCommand(TituloInforme(tipo), clienteId, nombreCliente));
        }
        catch (Exception)
        {
            if (solicitud == _solicitudInforme)
                _errorRegistroHistorial = true;
        }

        await CargarHistorialAsync();
    }

    private string TituloGenerado => _generado switch
    {
        { Tipo: TipoAsignaciones } => Textos["HojaTituloAsignaciones"].Value,
        { IncluirVigentes: true } => Textos["HojaTituloVigencia"].Value,
        _ => Textos["HojaTituloIncidencias"].Value
    };

    private string? NombreClienteGenerado => _generado?.ClienteId is { } id
        ? _clientesDisponibles.FirstOrDefault(c => c.Id == id)?.RazonSocial
        : null;

    // El singular solo se usa con exactamente 1; el plural lleva separador de
    // miles (N0) en la cultura actual, igual que antes de migrar.
    private string ContarDocumentos(int cantidad) =>
        cantidad == 1 ? Textos["ConteoDocumentosUno", 1].Value : Textos["ConteoDocumentosVarios", cantidad.ToString("N0")].Value;

    private string ContarAsignacionesActivas(int cantidad) =>
        cantidad == 1 ? Textos["ConteoAsignacionesActivasUno", 1].Value : Textos["ConteoAsignacionesActivasVarios", cantidad.ToString("N0")].Value;

    // --- Enviar por Comunicaciones — adjunta a un mensaje nuevo un PDF
    // construido con las filas de la vista previa (no vuelve a consultar, a
    // diferencia de "Descargar PDF", que ejecuta su consulta al descargar),
    // reutilizando RedactarMensajeDrawer (extraído de Bandeja.razor) en vez de
    // construir un compositor propio para esta pantalla. ---

    private bool _composerVisible;
    private AdjuntoParaEnviarDto? _adjuntoInforme;

    private void AbrirEnviarPorComunicaciones()
    {
        if (!TienePlan) return;

        var bytes = _informeVigencia is { } iv
            ? ConstructorInformeArchivos.PdfVigencia(iv, _generado!.IncluirVigentes)
            : ConstructorInformeArchivos.PdfAsignaciones(_informeAsignaciones!);

        _adjuntoInforme = new AdjuntoParaEnviarDto($"{TituloGenerado}.pdf", "application/pdf", bytes);
        _composerVisible = true;
    }
}
