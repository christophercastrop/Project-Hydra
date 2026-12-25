using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using System.Globalization;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Catalogo;
using CaeManager.Application.Dashboard.Commands;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Incidencias;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Visitas;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.DashboardEjecutivo.Pages;

/// <summary>
/// Dashboard Ejecutivo contra su mockup Gen 2 («Dashboard Ejecutivo TALVEG.dc.html»).
///
/// <para>
/// <b>Dos alcances distintos en la misma pantalla, y se dicen.</b>
/// <see cref="ObtenerDashboardEjecutivoQuery"/> hace fan-out por organización
/// autorizada (tenant de origen más los Delegated Workspaces activos) y fusiona
/// en memoria. La otra consulta —
/// <see cref="ObtenerEstadisticasAprobacionDocumentoQuery"/>— se pide SIN
/// <c>AmbitoTenantExplicito</c>, así que responde con el filtro global del
/// tenant activo: es de UNA organización, y solo alimenta la frase del pulso,
/// que lo dice («en la organización activa»).
/// </para>
///
/// <para>
/// <b>Cargas:</b> la vigente es la última (<see cref="_versionCarga"/>) y la
/// retirada cancela la que siga en vuelo (<see cref="_ciclo"/>); lo que vuelve
/// de una carga que ya no es la vigente no toca el estado, ni datos ni error.
/// </para>
/// </summary>
public partial class DashboardEjecutivo : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    /// <summary>
    /// El producto es monolingüe: el nombre del mes del rótulo de periodo no
    /// puede depender de la configuración regional del servidor. Program.cs ya
    /// fija es-ES por hilo, pero un rótulo que dijera «September» ante un
    /// default distinto sería un defecto silencioso.
    /// </summary>
    private static readonly CultureInfo Castellano = CultureInfo.GetCultureInfo("es-ES");

    // Geometría del donut, en unidades del viewBox y en ENTEROS: un decimal
    // interpolado saldría con la coma de es-ES y el navegador descartaría el
    // atributo (mismo motivo que AnilloCumplimiento.RadioSvg).
    private const int LadoDonut = 180;
    private const int CentroDonut = 90;
    private const int RadioDonut = 62;
    private const int GrosorDonut = 26;

    /// <summary>2π·62 = 389,56, redondeado a entero por lo dicho arriba; los arcos reparten exactamente esta longitud.</summary>
    private const int CircunferenciaDonut = 390;

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ILogger<DashboardEjecutivo> Logger { get; set; } = default!;

    private DashboardEjecutivoDto? _valores;

    /// <summary>
    /// Periodo elegido. Arranca en el mes en curso, que es exactamente lo que hacía el
    /// panel antes de que el periodo fuera elegible — cambiar el valor por defecto habría
    /// movido los números de todo el mundo sin avisar.
    /// </summary>
    private PresetPeriodoKpi _preset = PresetPeriodoKpi.MesActual;
    private string _desdePersonalizado = string.Empty;
    private string _hastaPersonalizado = string.Empty;
    private IReadOnlyList<string>? _seleccionGuardada;
    private HashSet<string> _seleccionEnEdicion = [];
    private bool _error;
    private bool _guardando;

    private EstadisticasAprobacionDocumentoDto? _estadisticasAprobacion;

    /// <summary>
    /// El rango que de verdad viajó en la petición cuya respuesta se está
    /// pintando. Es este el que se rotula, y no una reconstrucción al
    /// renderizar: el rótulo tiene que decir de qué son las cifras que hay
    /// debajo, no de qué serían si se consultara ahora.
    /// </summary>
    private PeriodoKpi? _periodoConsultado;

    /// <summary>
    /// Número de la carga vigente. Cada <see cref="CargarAsync"/> se queda con
    /// uno nuevo; lo que vuelve de una carga que ya no es la vigente no toca el
    /// estado.
    /// </summary>
    private int _versionCarga;

    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    protected override Task OnInitializedAsync()
    {
        var hoy = DiaDeNegocio.Hoy();
        _desdePersonalizado = new DateOnly(hoy.Year, hoy.Month, 1).ToString("yyyy-MM-dd");
        _hastaPersonalizado = hoy.ToString("yyyy-MM-dd");
        return CargarAsync();
    }

    /// <summary>
    /// Blazor llama a <c>Dispose</c> y no a <c>DisposeAsync</c> en un componente
    /// que solo implementa <see cref="IDisposable"/>: implementar los dos dejaría
    /// la mitad del cierre sin ejecutar.
    /// </summary>
    public void Dispose()
    {
        if (_desechado) return;

        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    private bool EsVigente(int version) => !_desechado && version == _versionCarga;

    /// <summary>Presets del selector — los rangos que alguien pide de verdad, más uno libre.</summary>
    private enum PresetPeriodoKpi { MesActual, MesAnterior, UltimosTresMeses, AnyoActual, Personalizado }

    private string EtiquetaPreset(PresetPeriodoKpi preset) => preset switch
    {
        PresetPeriodoKpi.MesAnterior => Textos["PresetMesAnterior"].Value,
        PresetPeriodoKpi.UltimosTresMeses => Textos["PresetUltimosTresMeses"].Value,
        PresetPeriodoKpi.AnyoActual => Textos["PresetAnyoActual"].Value,
        PresetPeriodoKpi.Personalizado => Textos["PresetLibre"].Value,
        _ => Textos["PresetMesActual"].Value
    };

    private PeriodoKpi PeriodoSeleccionado()
    {
        var ahora = DateTime.UtcNow;
        var (anyo, mes) = CorteDeMesDeNegocio.MesDe(ahora);
        var mesActual = new DateOnly(anyo, mes, 1);

        return _preset switch
        {
            PresetPeriodoKpi.MesAnterior => PeriodoKpi.DeMeses(mesActual.AddMonths(-1), mesActual.AddMonths(-1)),
            PresetPeriodoKpi.UltimosTresMeses => PeriodoKpi.DeMeses(mesActual.AddMonths(-2), mesActual),
            PresetPeriodoKpi.AnyoActual => PeriodoKpi.DeMeses(new DateOnly(anyo, 1, 1), mesActual),
            PresetPeriodoKpi.Personalizado when DateOnly.TryParse(_desdePersonalizado, out var desde) && DateOnly.TryParse(_hastaPersonalizado, out var hasta) && hasta >= desde
                => PeriodoKpi.DeFechas(desde, hasta),
            _ => PeriodoKpi.MesActual(ahora)
        };
    }

    private async Task CambiarPresetAsync(string valor)
    {
        if (!Enum.TryParse<PresetPeriodoKpi>(valor, out var preset)) return;

        _preset = preset;
        await CargarAsync();
    }

    /// <summary>Solo recarga si el rango personalizado está completo y es válido — no tiene sentido consultar mientras el usuario está a medio escribir una fecha.</summary>
    private async Task AplicarRangoPersonalizadoAsync()
    {
        if (_preset != PresetPeriodoKpi.Personalizado) return;
        if (!DateOnly.TryParse(_desdePersonalizado, out var desde) || !DateOnly.TryParse(_hastaPersonalizado, out var hasta)) return;
        if (hasta < desde) return;

        await CargarAsync();
    }

    private async Task CargarAsync()
    {
        if (_desechado) return;

        var version = ++_versionCarga;
        var token = _ciclo.Token;

        // El rango se congela aquí, ANTES de la petición, y es este el que se
        // pinta: recalcularlo al renderizar hace que una carga que cruce la
        // medianoche del último día del mes consulte septiembre y rotule
        // octubre. La bandera de guardado NO se toca: un guardado en vuelo
        // sigue siendo el único, cambie o no el periodo.
        var periodo = PeriodoSeleccionado();
        _error = false;
        _valores = null;
        _seleccionGuardada = null;
        StateHasChanged();

        IReadOnlyList<string> seleccion;
        DashboardEjecutivoDto valores;
        EstadisticasAprobacionDocumentoDto estadisticasAprobacion;
        try
        {
            seleccion = await Mediator.Send(new ObtenerPreferenciaDashboardQuery(), token);
            valores = await Mediator.Send(new ObtenerDashboardEjecutivoQuery(periodo), token);
            estadisticasAprobacion = await Mediator.Send(new ObtenerEstadisticasAprobacionDocumentoQuery(), token);
        }
        catch (Exception ex)
        {
            if (!EsVigente(version)) return;
            Logger.LogError("Error al cargar el Dashboard Ejecutivo. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _error = true;
            return;
        }

        if (!EsVigente(version)) return;

        _periodoConsultado = periodo;
        _seleccionGuardada = seleccion;
        _seleccionEnEdicion = [.. seleccion];
        _valores = valores;
        _estadisticasAprobacion = estadisticasAprobacion;
    }

    // ---------------------------------------------------------------- selección

    /// <summary>
    /// Los KPI que se pintan: los guardados que siguen existiendo en el catálogo,
    /// en el orden en que los devolvió la consulta. Un código que ya no existe
    /// (el catálogo cambió) se descarta aquí igual que lo descarta
    /// <see cref="ObtenerPreferenciaDashboardQueryHandler"/>.
    /// </summary>
    private IReadOnlyList<DefinicionKpi> Seleccionados => _seleccionGuardada is null
        ? []
        : _seleccionGuardada
            .Select(codigo => KpisVisibles.FirstOrDefault(k => k.Codigo == codigo))
            .Where(k => k is not null)
            .Select(k => k!)
            .ToList();

    private IReadOnlyList<DefinicionKpi> Tiles => Seleccionados
        .Where(k => k.TipoRender is TipoRenderKpi.TileNumerico or TipoRenderKpi.TilePorcentajeConTono)
        .ToList();

    /// <summary>
    /// Las tiles cuyo valor sí se calcula sobre el periodo elegido. Van bajo el
    /// rótulo del rango; las demás, no: con un rango histórico sin actividad, una
    /// foto de hoy debajo de «en el periodo» afirmaría algo que no es.
    /// </summary>
    private IReadOnlyList<DefinicionKpi> TilesDelPeriodo => Tiles
        .Where(k => k.AlcanceTemporal == AlcanceTemporalKpi.Periodo)
        .ToList();

    private IReadOnlyList<DefinicionKpi> TilesFueraDelPeriodo => Tiles
        .Where(k => k.AlcanceTemporal != AlcanceTemporalKpi.Periodo)
        .ToList();

    private IReadOnlyList<DefinicionKpi> Graficos => Seleccionados
        .Where(k => k.TipoRender is TipoRenderKpi.GraficoDonut or TipoRenderKpi.GraficoBarras
            or TipoRenderKpi.TablaRiesgo)
        .ToList();

    /// <summary>
    /// Cuenta los que se PINTAN sobre el catálogo entero, no la longitud de la
    /// lista guardada: un código huérfano no se muestra, así que tampoco cuenta
    /// como mostrado.
    /// </summary>
    private string ResumenSeleccion =>
        Textos["ResumenKpisMostrados", Seleccionados.Count, KpisVisibles.Count];

    /// <summary>
    /// «Indicadores de IA y BPO» (mockup «Indicadores IA BPO TALVEG.dc.html») conserva solo las categorías
    /// IA, Operativa (BPO) y Fricción (BPO) del catálogo. Lo documental y las incidencias viven en Inicio,
    /// Visión de cartera y el Cuadro de dirección; la facturación estimada solo aparece en el pulso del
    /// negocio (con importe para quien pasa AutorizacionTarifasCliente); el indicador de ocupación por Gestor CAE
    /// se retiró del catálogo (nunca se mide por persona). Un código guardado de otra categoría se
    /// descarta aquí igual que un código huérfano.
    /// </summary>
    private static readonly CategoriaKpi[] CategoriasVisibles = [CategoriaKpi.Ia, CategoriaKpi.Operativa, CategoriaKpi.Friccion];

    private static IReadOnlyList<DefinicionKpi> KpisVisibles { get; } =
        CatalogoKpis.Todos.Where(k => CategoriasVisibles.Contains(k.Categoria)).ToList();

    /// <summary>
    /// Marcar no aplica nada: hasta pulsar Guardar, lo marcado y lo guardado son
    /// listas distintas y el panel se puede cerrar perdiendo lo marcado. El
    /// mockup Gen 2 pide decirlo.
    /// </summary>
    private bool HayCambiosSinGuardar => _seleccionGuardada is not null
        && !_seleccionEnEdicion.SetEquals(_seleccionGuardada);

    private void AlternarSeleccion(string codigo, bool seleccionado)
    {
        if (seleccionado) _seleccionEnEdicion.Add(codigo);
        else _seleccionEnEdicion.Remove(codigo);
    }

    /// <summary>
    /// Guarda lo que estaba marcado AL PULSAR, y solo declara guardado eso: leer
    /// <c>_seleccionEnEdicion</c> después del await daría por guardado lo que el
    /// usuario marcase mientras el comando viajaba, que nunca se envió.
    ///
    /// <para>
    /// <b>Un solo guardado en vuelo por pantalla, y ninguna carga lo reinicia.</b>
    /// <see cref="GuardarPreferenciaDashboardCommandHandler"/> no lleva versión ni
    /// control de concurrencia: dos comandos simultáneos acaban en un
    /// último-en-escribir-gana sobre <c>PreferenciaDashboardUsuario</c>, y la
    /// pantalla confirmaría uno mientras la base guarda el otro. Por eso
    /// <c>_guardando</c> vive hasta que el comando vuelve —<see cref="CargarAsync"/>
    /// no lo apaga, aunque cambie el periodo—: es lo único que impide la carrera
    /// desde aquí. <b>Lo que esto NO cierra</b>: dos pestañas o dos circuitos del
    /// mismo usuario siguen pudiendo pisarse, porque cada uno tiene su propia
    /// bandera. Cerrar eso exige versión en el comando o en la entidad, y es un
    /// incremento de Application aparte.
    /// </para>
    /// </summary>
    private async Task GuardarSeleccionAsync()
    {
        // Guarda de reentrada al entrar: el botón deshabilitado no basta, porque
        // el clic ya viajaba cuando se deshabilitó.
        if (_guardando || _desechado) return;

        var version = _versionCarga;
        var token = _ciclo.Token;
        var enviada = _seleccionEnEdicion.ToList();
        _guardando = true;

        try
        {
            var resultado = await Mediator.Send(new GuardarPreferenciaDashboardCommand(enviada), token);

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            // El desenlace se dice siempre: el comando se ejecutó, y de qué
            // periodo esté el panel no cambia que la preferencia se guardó.
            ToastService.Mostrar(Textos["ToastGuardadoOk"], TonoToast.Exito);

            // Reflejarlo, en cambio, solo tiene sentido en la pantalla que lo
            // pidió: si entre medias hubo una carga nueva, esa ya releyó la
            // preferencia del servidor y pisarla sería pintar la de antes.
            if (EsVigente(version)) _seleccionGuardada = enviada;
        }
        catch (Exception ex)
        {
            // La cancelación al salir de la página no es un error que contar.
            if (_desechado) return;
            Logger.LogError("Error al guardar la selección de KPIs del Dashboard Ejecutivo. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(Textos["ToastGuardadoError"], TonoToast.Error);
        }
        finally
        {
            // Se apaga siempre, y no la apaga nadie más: mientras este guardado
            // siga en vuelo no puede salir un segundo, ni aunque cambie el periodo.
            _guardando = false;
        }
    }

    // ---------------------------------------------------------------- alcance y periodo

    private int Organizaciones => _valores?.TotalTenants ?? 0;

    private string TextoOrganizaciones => Organizaciones == 1
        ? Textos["OrganizacionesUna"].Value
        : Textos["OrganizacionesVarias", Organizaciones].Value;

    /// <summary>
    /// El rango del rótulo es el que viajó en la petición, y no
    /// <see cref="PeriodoSeleccionado"/> otra vez: recalcularlo al pintar hace
    /// que una carga que cruce la medianoche del último día del mes consulte
    /// septiembre y rotule octubre, y que un rango personalizado inválido —que
    /// no recarga— rotule el mes en curso sobre las cifras del rango anterior.
    /// </summary>
    private PeriodoKpi? PeriodoDelRotulo => _periodoConsultado;

    /// <summary>
    /// Rango que viajó en la petición cuya respuesta se pinta, con el día de fin
    /// inclusivo: <see cref="PeriodoKpi"/> es semiabierto y su FinUtc es exclusivo.
    /// </summary>
    private string PeriodoTexto
    {
        get
        {
            if (PeriodoDelRotulo is not { } periodo) return TextoOrganizaciones;

            var desde = CorteDeMesDeNegocio.DiaDe(periodo.InicioUtc);
            var hasta = CorteDeMesDeNegocio.DiaDe(periodo.FinUtc.AddTicks(-1));
            var rango = desde == hasta ? Fecha(desde) : Textos["RangoFechas", Fecha(desde), Fecha(hasta)].Value;
            return $"{rango} · {TextoOrganizaciones}";
        }
    }

    private static string Fecha(DateOnly fecha) => fecha.ToString("d 'de' MMMM 'de' yyyy", Castellano);

    private string DetalleOrganizaciones =>
        Textos["DetalleAlcanceOrganizaciones", TextoOrganizaciones, Organizaciones];


    /// <summary>
    /// Alcance temporal de un KPI, en una frase, cuando NO es el periodo elegido.
    /// La pantalla tiene un selector de periodo arriba, así que el silencio se
    /// lee como «del periodo»: solo la excepción necesita rótulo.
    /// </summary>
    private string? AvisoAlcanceTemporal(AlcanceTemporalKpi alcance) => alcance switch
    {
        AlcanceTemporalKpi.EstadoActual => Textos["AvisoTemporalEstadoActual"].Value,
        AlcanceTemporalKpi.Acumulado => Textos["AvisoTemporalAcumulado"].Value,
        _ => null
    };

    /// <summary>
    /// El alcance de una tarjeta, o nulo si no hay nada que advertir: una cifra
    /// presentada bajo un alcance que no es el suyo es un defecto.
    /// </summary>
    private string? AvisoAlcanceKpi(DefinicionKpi kpi) => AvisoAlcanceTemporal(kpi.AlcanceTemporal);

    /// <summary>
    /// Lo que los KPI de la sección de estado no comparten con el periodo. Nulo
    /// si ninguno de los mostrados es foto de hoy ni acumulado.
    /// </summary>
    private string TextoFueraDelPeriodo => TilesFueraDelPeriodo.All(k => k.AlcanceTemporal == AlcanceTemporalKpi.EstadoActual)
        ? Textos["FueraPeriodoSoloHoy"].Value
        : Textos["FueraPeriodoHoyYAcumulado"].Value;

    // ---------------------------------------------------------------- tiles

    private string ValorTile(string codigo) => codigo switch
    {
        CatalogoKpis.TrabajadoresActivos => _valores!.TrabajadoresActivos.ToString(),
        CatalogoKpis.Centros => _valores!.Centros.ToString(),
        CatalogoKpis.VisitasProgramadas => _valores!.VisitasProgramadas.ToString(),
        CatalogoKpis.VisitasUrgentes => _valores!.VisitasUrgentes.ToString(),
        CatalogoKpis.TasaCumplimiento => $"{_valores!.TasaCumplimiento}%",
        CatalogoKpis.PorcentajeCumplimientoDocumental => _valores!.PorcentajeCumplimientoDocumental is { } p ? $"{p:F0}%" : "—",
        CatalogoKpis.IncidenciasAbiertas => _valores!.IncidenciasAbiertas.ToString(),
        CatalogoKpis.TiempoMedioResolucionIncidencias => _valores!.TiempoMedioResolucionIncidenciasDias is { } d ? Textos["ValorDiasMedios", d].Value : "—",
        CatalogoKpis.ConfianzaMediaIa => _valores!.ConfianzaMediaIa is { } c ? $"{c:F0}%" : "—",
        CatalogoKpis.CosteMesActualIa => $"{_valores!.CosteIaMesActual:F2} USD",
        CatalogoKpis.TiempoMedioProcesamientoIa => _valores!.TiempoMedioProcesamientoIaMs is { } t ? $"{t:F0} ms" : "—",
        CatalogoKpis.FacturacionEstimadaMesActual => ValorFacturacion,
        CatalogoKpis.PalancaIa => PorcentajePalancaIa is { } pi ? $"{pi}%" : "—",
        CatalogoKpis.FalsosAvisos => PorcentajeFalsosAvisos is { } fa ? $"{fa}%" : "—",
        CatalogoKpis.TiempoBloqueadoCliente => HorasBloqueadasMedia is { } hb ? $"{hb:F1} h" : "—",
        _ => "—"
    };

    private TonoBadge TonoTile(string codigo) => codigo switch
    {
        CatalogoKpis.TasaCumplimiento => TonoPorcentaje(_valores!.TasaCumplimiento),
        CatalogoKpis.PorcentajeCumplimientoDocumental when _valores!.PorcentajeCumplimientoDocumental is { } p => TonoPorcentaje((int)p),
        CatalogoKpis.ConfianzaMediaIa when _valores!.ConfianzaMediaIa is { } c => TonoPorcentaje((int)c),
        CatalogoKpis.PalancaIa when PorcentajePalancaIa is { } pi => TonoPorcentaje(pi),
        // Invertido a propósito: aquí un porcentaje alto es un problema del
        // Cliente empresarial, no un logro. 30% de falsos avisos no puede
        // pintarse en verde — y la Pista lo dice, porque el color no puede ser
        // el único portador del significado (02 § 8).
        CatalogoKpis.FalsosAvisos when PorcentajeFalsosAvisos is { } fa => TonoPorcentaje(100 - fa),
        // Aviso al operador (Horizonte 2.7): límite blando de gasto en IA por
        // tenant, superado en algún mes natural — ver ParametroSistema.PresupuestoMensualIaUsd.
        // No bloquea nada, solo cambia el semáforo de la tile a rojo.
        CatalogoKpis.CosteMesActualIa when TenantsConPresupuestoIaExcedido.Count > 0 => TonoBadge.Peligro,
        _ => TonoBadge.Neutro
    };

    /// <summary>
    /// Tercera línea de la tile. Solo se rellena con un dato real o con una
    /// advertencia de método que el código cumple de verdad —la ponderación del
    /// merge, el tono invertido—: el mockup pinta ahí comparativas contra el
    /// periodo anterior y denominadores («12 altas este mes», «sobre 4.212
    /// obligatorios») que ninguna consulta devuelve hoy.
    /// </summary>
    private string? PistaTile(string codigo) => codigo switch
    {
        CatalogoKpis.TasaCumplimiento => Textos["PistaTasaPonderada"].Value,
        CatalogoKpis.PorcentajeCumplimientoDocumental => Textos["PistaCumplimientoPonderado"].Value,
        CatalogoKpis.ConfianzaMediaIa => Textos["PistaConfianzaPonderada"].Value,
        CatalogoKpis.TiempoMedioResolucionIncidencias => Textos["PistaResolucionPonderada"].Value,
        CatalogoKpis.FacturacionEstimadaMesActual => Textos["PistaFacturacionTarifas"].Value,
        CatalogoKpis.FalsosAvisos => Textos["PistaTonoInvertido"].Value,
        // Vacío no distingue «todas dentro de su presupuesto» de «ninguna tiene
        // presupuesto configurado», así que sin excedidos no se afirma nada.
        CatalogoKpis.CosteMesActualIa when TenantsConPresupuestoIaExcedido.Count > 0 => TenantsConPresupuestoIaExcedido.Count == 1
            ? Textos["PistaPresupuestoIaUna"].Value
            : Textos["PistaPresupuestoIaVarias", TenantsConPresupuestoIaExcedido.Count].Value,
        _ => null
    };

    /// <summary>
    /// El indicador no tiene todavía con qué medirse: ninguna lectura de IA en el periodo, ninguna sugerencia resuelta o
    /// ninguna visita con antelación medida. Es la misma condición que hoy pinta «—» en <see cref="ValorTile"/>; no se
    /// recalcula nada. «Coste IA del mes» queda fuera a propósito: 0,00 USD es una suma real (ningún gasto), no una ausencia.
    /// </summary>
    private bool TileSinMedir(string codigo) => codigo switch
    {
        CatalogoKpis.ConfianzaMediaIa => _valores!.ConfianzaMediaIa is null,
        CatalogoKpis.TiempoMedioProcesamientoIa => _valores!.TiempoMedioProcesamientoIaMs is null,
        CatalogoKpis.PalancaIa => PorcentajePalancaIa is null,
        CatalogoKpis.FalsosAvisos => PorcentajeFalsosAvisos is null,
        CatalogoKpis.TiempoBloqueadoCliente => HorasBloqueadasMedia is null,
        _ => false
    };

    private IReadOnlyList<DefinicionKpi> ConCifra(IReadOnlyList<DefinicionKpi> tiles) =>
        tiles.Where(k => !TileSinMedir(k.Codigo)).ToList();

    private IReadOnlyList<DefinicionKpi> SinCifra(IReadOnlyList<DefinicionKpi> tiles) =>
        tiles.Where(k => TileSinMedir(k.Codigo)).ToList();

    private static TonoBadge TonoPorcentaje(int valor) => valor switch
    {
        >= 90 => TonoBadge.Exito,
        >= 70 => TonoBadge.Advertencia,
        _ => TonoBadge.Peligro
    };

    /// <summary>Tenants (de entre los que este operador ve en el fan-out) cuyo gasto de IA supera su presupuesto mensual configurado en algún mes natural de los que toca el período — vacío si ninguno tiene presupuesto configurado o si todos están dentro.</summary>
    private IReadOnlyList<string> TenantsConPresupuestoIaExcedido => _valores?.TenantsConPresupuestoIaExcedido ?? [];

    /// <summary>
    /// Total de decisiones de verificación IA ya resueltas — 0 si todavía no se ha verificado ningún Documento.
    /// Suma también las aprobaciones automáticas históricas (anteriores a la regla de que ninguna IA aprueba sola):
    /// el pulso cuenta decisiones, no las reparte.
    /// </summary>
    private int TotalAprobaciones => (_estadisticasAprobacion?.Automaticas ?? 0) + (_estadisticasAprobacion?.Manuales ?? 0);

    /// <summary>Palanca IA: confirmadas de un clic sobre todas las resueltas. Sin resoluciones no hay porcentaje que enseñar, y un 0% mentiría.</summary>
    private int? PorcentajePalancaIa => _valores!.Bpo.TotalSugerenciasResueltas == 0
        ? null
        : (int)Math.Round(_valores.Bpo.SugerenciasConfirmadasSinEdicion * 100.0 / _valores.Bpo.TotalSugerenciasResueltas);

    private int? PorcentajeFalsosAvisos => _valores!.Bpo.TotalVisitasConAntelacionMedida == 0
        ? null
        : (int)Math.Round(_valores.Bpo.VisitasConFalsoAviso * 100.0 / _valores.Bpo.TotalVisitasConAntelacionMedida);

    private decimal? HorasBloqueadasMedia => _valores!.Bpo.TotalVisitasConAntelacionMedida == 0
        ? null
        : _valores.Bpo.HorasBloqueadasPorClienteTotal / _valores.Bpo.TotalVisitasConAntelacionMedida;

    // ---------------------------------------------------------------- donut

    private sealed record SegmentoDonut(string Etiqueta, int Valor, string Clase);

    /// <param name="Longitud">Trozo de la circunferencia que ocupa este arco.</param>
    /// <param name="Resto">Lo que queda hasta cerrar el círculo — la otra mitad del stroke-dasharray.</param>
    /// <param name="Desplazamiento">Dónde empieza el arco, ya negado para el stroke-dashoffset.</param>
    private sealed record ArcoDonut(string Clase, int Longitud, int Resto, int Desplazamiento);

    private sealed record LineaLeyenda(string Etiqueta, string Clase, string Valor, string Desglose);

    private IReadOnlyList<SegmentoDonut> SegmentosDonut(string codigo) => codigo switch
    {
        CatalogoKpis.SemaforoDocumental =>
        [
            new(Textos["SegmentoVigente"], _valores!.DocumentosVigentes, "segmento-exito"),
            new(Textos["SegmentoProximo"], _valores.DocumentosProximos, "segmento-advertencia"),
            new(Textos["SegmentoUrgente"], _valores.DocumentosUrgentes, "segmento-advertencia-fuerte"),
            new(Textos["SegmentoVencido"], _valores.DocumentosVencidos, "segmento-peligro"),
        ],
        CatalogoKpis.DistribucionAntelacion => _valores!.Bpo.DistribucionAntelacion
            .Select(t => new SegmentoDonut(
                AntelacionVisitaUi.Texto(t.Tramo), t.Cantidad, ClaseTono(AntelacionVisitaUi.Tono(t.Tramo))))
            .ToList(),
        _ => []
    };

    /// <summary>Qué se está contando, para que el total del donut no sea un número desnudo.</summary>
    private string UnidadDonut(string codigo) => codigo switch
    {
        CatalogoKpis.SemaforoDocumental => Textos["UnidadDocumentosConVigencia"].Value,
        CatalogoKpis.DistribucionAntelacion => Textos["UnidadVisitasMedidas"].Value,
        _ => Textos["UnidadGenerica"].Value
    };

    /// <summary>
    /// Reparte la circunferencia entera entre los segmentos: el último se queda
    /// con lo que sobra del redondeo, para que el anillo cierre exactamente y no
    /// quede una rendija que insinúe una categoría que no existe.
    /// </summary>
    private static IReadOnlyList<ArcoDonut> ArcosDonut(IReadOnlyList<SegmentoDonut> segmentos)
    {
        var conValor = segmentos.Where(s => s.Valor > 0).ToList();
        var total = conValor.Sum(s => s.Valor);
        if (total == 0) return [];

        var arcos = new List<ArcoDonut>(conValor.Count);
        var acumulado = 0;
        for (var i = 0; i < conValor.Count; i++)
        {
            var longitud = i == conValor.Count - 1
                ? CircunferenciaDonut - acumulado
                : (int)Math.Round(CircunferenciaDonut * (double)conValor[i].Valor / total);
            arcos.Add(new ArcoDonut(conValor[i].Clase, longitud, CircunferenciaDonut - longitud, -acumulado));
            acumulado += longitud;
        }

        return arcos;
    }

    private IReadOnlyList<LineaLeyenda> LeyendaDonut(IReadOnlyList<SegmentoDonut> segmentos, string unidad)
    {
        var total = segmentos.Sum(s => s.Valor);
        return segmentos.Select(s => new LineaLeyenda(
            s.Etiqueta,
            s.Clase,
            total == 0 ? s.Valor.ToString() : $"{s.Valor} ({Math.Round(s.Valor * 100.0 / total)}%)",
            total == 0
                ? Textos["LeyendaDesgloseSinTotal", s.Etiqueta, s.Valor, unidad].Value
                : Textos["LeyendaDesgloseConTotal", s.Etiqueta, s.Valor, total, unidad, Math.Round(s.Valor * 100.0 / total)].Value))
            .ToList();
    }

    // ---------------------------------------------------------------- barras

    /// <param name="Ancho">Porcentaje del carril que ocupa la barra; 0 cuando no hay dato que dibujar.</param>
    /// <param name="SinDato">Por qué no hay barra, cuando no la hay. Un 0% dibujado sería indistinguible de una ausencia.</param>
    private sealed record BarraKpi(string Etiqueta, string Valor, int Ancho, string Clase, string? SinDato = null);

    private IReadOnlyList<BarraKpi> BarrasKpi(string codigo) => codigo switch
    {
        CatalogoKpis.IncidenciasPorGravedad => Proporcionales(
            _valores!.IncidenciasPorGravedad
                .OrderBy(g => g.Gravedad)
                .Select(g => (Etiqueta: EtiquetaGravedad(g.Gravedad), Valor: g.Cantidad, Clase: ClaseTono(TonoGravedad(g.Gravedad))))
                .ToList()),
        CatalogoKpis.AtribucionUrgencia => Proporcionales(
            _valores!.Bpo.AtribucionUrgencia
                .OrderByDescending(a => a.Cantidad)
                .Select(a => (Etiqueta: AntelacionVisitaUi.TextoAtribucion(a.Atribucion), Valor: a.Cantidad, Clase: "segmento-neutro"))
                .ToList()),
        // Ya son porcentajes: el carril es el 100%, no el mayor de la serie.
        CatalogoKpis.CentrosConMenorCumplimiento => _valores!.CentrosConMenorCumplimiento
            .Select(c => new BarraKpi(
                $"{c.TenantNombre} · {c.CentroNombre}",
                $"{Math.Clamp(c.Porcentaje, 0, 100)}%",
                Math.Clamp(c.Porcentaje, 0, 100),
                ClaseTono(TonoPorcentaje(c.Porcentaje))))
            .ToList(),
        _ => []
    };

    /// <summary>Recuentos, no porcentajes: el carril lo marca el mayor de la serie, y una barra con algo nunca baja de 2 para que un 1 no desaparezca.</summary>
    private static IReadOnlyList<BarraKpi> Proporcionales(IReadOnlyList<(string Etiqueta, int Valor, string Clase)> filas)
    {
        var maximo = filas.Select(f => f.Valor).DefaultIfEmpty(0).Max();
        return filas.Select(f => new BarraKpi(
            f.Etiqueta,
            f.Valor.ToString(),
            f.Valor <= 0 || maximo <= 0 ? 0 : Math.Max(2, (int)Math.Round(f.Valor * 100.0 / maximo)),
            f.Clase)).ToList();
    }

    /// <summary>
    /// Duplicado a propósito de <c>Incidencias.razor.cs</c>, donde es privado:
    /// el enum no puede llegar a pantalla («MuyGrave»). Unificarlo es un
    /// incremento con sus dos consumidores, no un efecto colateral de este.
    /// </summary>
    private string EtiquetaGravedad(GravedadIncidencia gravedad) => gravedad switch
    {
        GravedadIncidencia.Leve => Textos["GravedadLeve"].Value,
        GravedadIncidencia.Grave => Textos["GravedadGrave"].Value,
        GravedadIncidencia.MuyGrave => Textos["GravedadMuyGrave"].Value,
        _ => gravedad.ToString()
    };

    private static TonoBadge TonoGravedad(GravedadIncidencia gravedad) => gravedad switch
    {
        GravedadIncidencia.Leve => TonoBadge.Advertencia,
        GravedadIncidencia.Grave => TonoBadge.Peligro,
        GravedadIncidencia.MuyGrave => TonoBadge.Peligro,
        _ => TonoBadge.Neutro
    };

    private static string ClaseTono(TonoBadge tono) => tono switch
    {
        TonoBadge.Exito => "segmento-exito",
        TonoBadge.Advertencia => "segmento-advertencia",
        TonoBadge.Peligro => "segmento-peligro",
        _ => "segmento-neutro"
    };

    // ---------------------------------------------------------------- tablas

    /// <param name="Reparto">Porcentaje sobre el tiempo de los Clientes empresariales MOSTRADOS, no sobre el de la cartera entera.</param>
    private sealed record FilaHoras(string Nombre, string Horas, string Reparto, string Desglose);

    /// <summary>
    /// La consulta devuelve solo los cinco Clientes empresariales con más tiempo
    /// (<c>ObtenerKpisBpoQueryHandler.TopClientesPorHoras</c>) y no el total de
    /// la cartera, así que el reparto es sobre lo mostrado y la columna lo dice:
    /// un porcentaje sobre lo que cabe en pantalla presentado como cuota del
    /// total sería falso.
    /// </summary>
    private IReadOnlyList<FilaHoras> FilasHorasPorCliente
    {
        get
        {
            var filas = _valores?.Bpo.HorasPorCliente ?? [];
            var totalMostrado = filas.Sum(f => f.SegundosActivos);

            return filas.Select(f => new FilaHoras(
                f.ClienteNombre,
                Horas(f.SegundosActivos),
                totalMostrado == 0 ? "—" : $"{Math.Round(f.SegundosActivos * 100.0 / totalMostrado)}%",
                totalMostrado == 0
                    ? Textos["DesgloseHorasSinTotal", f.ClienteNombre, Horas(f.SegundosActivos)].Value
                    : Textos["DesgloseHorasConTotal", f.ClienteNombre, Horas(f.SegundosActivos), Horas(totalMostrado), filas.Count].Value))
                .ToList();
        }
    }

    private static string Horas(int segundos) => $"{segundos / 3600.0:F1} h";

    // ---------------------------------------------------------------- vacíos

    /// <summary>
    /// Vacíos distinguidos: cada uno dice exactamente la condición que deja la
    /// serie vacía, sin culpar a una configuración que puede estar bien.
    /// </summary>
    private string VacioDonut(string codigo) => codigo switch
    {
        CatalogoKpis.DistribucionAntelacion => Textos["VacioDonutAntelacion"].Value,
        _ => Textos["VacioDonutVigencia"].Value
    };

    private string VacioBarras(string codigo) => codigo switch
    {
        CatalogoKpis.IncidenciasPorGravedad => Textos["VacioBarrasIncidencias"].Value,
        CatalogoKpis.AtribucionUrgencia => Textos["VacioDonutAntelacion"].Value,
        // "Obligatoria" implicaba una norma legal; es configuración
        // (ResolucionTipoDocumentoCentro.Aplica, mismo criterio que Alertas.razor):
        // la fila del centro o, si no dice nada, el valor general del tipo.
        // Y la lista también llega vacía cuando un centro sí la pide pero no
        // tiene trabajadores asignados (CalculoEstadoCentroService cuenta cero
        // requeridos): el texto dice exactamente la condición, sin culpar a la
        // configuración de un centro que puede tenerla bien.
        CatalogoKpis.CentrosConMenorCumplimiento => Textos["VacioBarrasCentros"].Value,
        _ => Textos["VacioTiempoGestion"].Value
    };

    // ---------------------------------------------------------------- pulso

    /// <summary>
    /// <see cref="ObtenerEstadisticasAprobacionDocumentoQuery"/> no recibe periodo
    /// ni filtra fechas: es el total desde el principio. La frase dice «en total»
    /// porque bajo un selector de periodo se leería como del periodo.
    /// </summary>
    private string PulsoVerificaciones => TotalAprobaciones switch
    {
        0 => Textos["PulsoVerificacionesNinguna"].Value,
        1 => Textos["PulsoVerificacionesUna"].Value,
        _ => Textos["PulsoVerificacionesVarias", TotalAprobaciones].Value
    };

    private string DetallePulsoVerificaciones => TotalAprobaciones == 0
        ? Textos["DetallePulsoSinDecisiones"].Value
        : Textos["DetallePulsoConDecisiones", TotalAprobaciones].Value;

    /// <summary>
    /// El importe estimado llega solo a quien pasa <c>AutorizacionTarifasCliente</c> (el servidor devuelve null al
    /// resto): sin importe no hay cifra que enseñar ni enlace a una pantalla a la que no se puede entrar.
    /// </summary>
    private bool VeImportesDeFacturacion => _valores?.FacturacionEstimadaMesActual is not null;

    private string ValorFacturacion => _valores!.FacturacionEstimadaMesActual is { } f ? $"{f:F2} €" : "—";

    private string DetalleFacturacion => _valores!.FacturacionEstimadaMesActual is { } f
        ? Textos["DetalleFacturacionPeriodo", f, Organizaciones].Value
        : Textos["DetalleFacturacionSinPermiso"].Value;

    private string DetalleCosteIa => TenantsConPresupuestoIaExcedido.Count == 0
        ? Textos["DetalleCosteIaDentro", _valores!.CosteIaMesActual, Organizaciones].Value
        : Textos["DetalleCosteIaExcedido", _valores!.CosteIaMesActual, Organizaciones, TenantsConPresupuestoIaExcedido.Count].Value;
}
