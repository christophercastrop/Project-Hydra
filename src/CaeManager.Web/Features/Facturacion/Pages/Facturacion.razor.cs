using System.Globalization;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Dashboard.TarifasOperadorCae;
using CaeManager.Application.Facturacion.LiquidacionesOperadorCae;
using CaeManager.Domain.Common;
using CaeManager.Domain.Dashboard;
using CaeManager.Domain.Facturacion;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.CuadroDireccion;
using CaeManager.Web.Features.Facturacion.Recursos;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Facturacion.Pages;

/// <summary>
/// «Facturación»: la cuota que el Operador CAE externo cobra a cada Empresa gestionada (Tenant beneficiario) contra su
/// maqueta («Facturacion TALVEG.dc.html», assets/facturacion-operador.js y «Drawer Tarifas TALVEG»). No calcula nada:
/// compone lo que ya miden y valoran <see cref="ObtenerSerieCuadroDireccionQuery"/>,
/// <see cref="ContarExtranjerosCobrablesDelMesQuery"/> y <see cref="ObtenerTarifasOperadorCaeQuery"/>
/// (<see cref="FacturacionOperadorModelo"/>), con las mismas autorizaciones y el mismo alcance que el Cuadro de
/// dirección; las tarifas las fija <see cref="FijarTarifasOperadorCaeCommand"/>, que solo admite al Administrador o la
/// Dirección CAE del Operador. Lo que cada Empresa gestionada cobra a sus Clientes empresariales (TarifaCliente) no se
/// usa de momento: <see cref="FacturacionPorClienteEmpresarial"/> se conserva sin ruta y la pestaña sale
/// «Próximamente».
/// </summary>
public partial class Facturacion : CaeManager.Web.Components.PaginaInteractiva
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private TimeProvider Reloj { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosFacturacion> Textos { get; set; } = default!;

    /// <summary>Los meses que ofrece el selector: los tres anteriores, el actual y el siguiente (que sale como futuro).</summary>
    private const int MesesAntes = 3;

    private static readonly ConceptoTarifaOperadorCae[] Conceptos =
        [ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero, ConceptoTarifaOperadorCae.CentroNuevo, ConceptoTarifaOperadorCae.ObraNueva];

    /// <summary>Un índice por concepto, en el orden de <see cref="Conceptos"/>: lo recorre el drawer de tarifas.</summary>
    private static readonly int[] IndicesTarifa = [0, 1, 2];

    private int _anyo;
    private int _mes;
    private bool _cargando = true;
    private bool _error;
    private bool _sinAcceso;
    private int _solicitud;
    private ModeloFacturacion? _modelo;
    private IReadOnlyList<TarifaOperadorCaeDto>? _tarifas;
    private Guid _empresaId;
    private CobrosLiquidacionOperadorCaeDto _cobros = CobrosLiquidacionOperadorCaeDto.Ninguno;

    /// <summary>Lo que el formulario de cobro tiene escrito para la Empresa elegida; null mientras no se toque.</summary>
    private (Guid TenantId, EstadoCobroLiquidacion Estado, string Referencia)? _cobroEditado;
    private bool _guardandoCobro;

    protected override async Task OnInitializedAsync()
    {
        var hoy = DiaDeNegocio.Hoy(Reloj);
        _anyo = hoy.Year;
        _mes = hoy.Month;
        await CargarAsync();
    }

    private (int Anyo, int Mes) MesActual
    {
        get
        {
            var hoy = DiaDeNegocio.Hoy(Reloj);
            return (hoy.Year, hoy.Month);
        }
    }

    private DateTime AhoraUtc => Reloj.GetUtcNow().UtcDateTime;

    // ------------------------------------------------------------------ carga

    private async Task CargarAsync()
    {
        var solicitud = ++_solicitud;
        _cargando = true;
        _error = false;
        _sinAcceso = false;
        StateHasChanged();

        try
        {
            // En serie: el DbContext del circuito no admite consultas concurrentes.
            var serie = await Mediator.Send(new ObtenerSerieCuadroDireccionQuery(_anyo, _mes, 1, ConFacturacion: true));
            // Una sola fuente de vigencia, la del Cuadro de dirección: solo las Empresas que el Operador CAE gestiona con una
            // Asignación de Operación externa en vigor en el mes, y los extranjeros se cuentan dentro de esos tramos.
            var gestionadas = await Mediator.Send(new ObtenerEmpresasGestionadasDelMesQuery(_anyo, _mes));
            var extranjeros = await Mediator.Send(
                new ContarExtranjerosCobrablesDelMesQuery(_anyo, _mes, gestionadas.EsOperadorCae ? gestionadas.Tramos : null));
            var tarifas = await Mediator.Send(new ObtenerTarifasOperadorCaeQuery());
            var cobros = await Mediator.Send(new ObtenerCobrosLiquidacionOperadorCaeQuery(_anyo, _mes));
            var operadas = gestionadas.Tramos.Keys.ToList();
            if (solicitud != _solicitud)
                return;

            _tarifas = tarifas;
            _cobros = cobros;
            _cobroEditado = null;
            _modelo = FacturacionOperadorModelo.Construir(_anyo, _mes, serie, extranjeros, tarifas, operadas, AhoraUtc, gestionadas.Tramos);
            if (_modelo.Empresas.All(e => e.TenantId != _empresaId))
                _empresaId = _modelo.Empresas.FirstOrDefault()?.TenantId ?? Guid.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            if (solicitud != _solicitud)
                return;

            _sinAcceso = true;
        }
        catch (Exception)
        {
            if (solicitud != _solicitud)
                return;

            _error = true;
        }
        finally
        {
            if (solicitud == _solicitud)
                _cargando = false;
        }
    }

    private async Task ElegirMesAsync(int anyo, int mes)
    {
        if (_cargando || (anyo == _anyo && mes == _mes))
            return;

        _anyo = anyo;
        _mes = mes;
        await CargarAsync();
    }

    // ------------------------------------------------------------------ selector de mes

    private sealed record ChipMes(int Anyo, int Mes, string Corto, string Marca, bool Futuro, string Titulo);

    private IEnumerable<ChipMes> Meses()
    {
        var (anyoActual, mesActual) = MesActual;
        var actual = new DateOnly(anyoActual, mesActual, 1);
        for (var i = -MesesAntes; i <= 1; i++)
        {
            var d = actual.AddMonths(i);
            var futuro = i > 0;
            yield return new ChipMes(
                d.Year, d.Month, Textos[$"MesCorto{d.Month}"].Value,
                futuro ? Textos["MarcaFuturo"].Value : i == 0 ? Textos["MarcaEnCurso"].Value : Textos["MarcaCerrado"].Value,
                futuro,
                futuro ? Textos["TituloMesFuturo", NombreMes(d.Year, d.Month)].Value : NombreMes(d.Year, d.Month));
        }
    }

    private string NombreMes(int anyo, int mes) => $"{Textos[$"Mes{mes}"].Value} {anyo.ToString(CultureInfo.CurrentCulture)}";

    // ------------------------------------------------------------------ estado del mes

    private bool ConDesgloseDeAltas => _modelo?.Empresas.Any(e => e.AltasParaCobro is not null) == true;

    private (string Clave, string Texto, string Detalle) EstadoDelMes => _modelo?.Estado switch
    {
        EstadoCifraMensual.Existe => ("cerrado", Textos["EstadoCerrado"].Value, ConDesgloseDeAltas ? Textos["EstadoCerradoDetalleConAltas"].Value : Textos["EstadoCerradoDetalle"].Value),
        EstadoCifraMensual.Estimado => ("sin-cerrar", Textos["EstadoSinCerrar"].Value, Textos["EstadoSinCerrarDetalle"].Value),
        _ => ("en-curso", Textos["EstadoEnCurso"].Value,
            Textos["EstadoEnCursoDetalle", DiaDeNegocio.Hoy(Reloj).ToString("d", CultureInfo.CurrentCulture)].Value),
    };

    private string AlcanceParcial => _modelo is { TenantsSinAlcanceCompleto: 1 }
        ? Textos["AlcanceParcialUna"].Value
        : Textos["AlcanceParcial", _modelo?.TenantsSinAlcanceCompleto ?? 0].Value;

    // ------------------------------------------------------------------ empresas

    private EmpresaFacturada? Seleccionada => _modelo?.Empresas.FirstOrDefault(e => e.TenantId == _empresaId);

    private void ElegirEmpresa(Guid tenantId) => _empresaId = tenantId;

    /// <summary>«14 extranjeros · 1 Centro nuevo · 2 Obras nuevas»: cada concepto en singular con 1 y en plural con el resto.</summary>
    private string SubEmpresa(EmpresaFacturada e) => string.Join(" · ",
        Cantidad(e.Extranjeros, "SubExtranjerosUno", "SubExtranjerosVarios"),
        Cantidad(e.CentrosNuevos, "SubCentrosUno", "SubCentrosVarios"),
        Cantidad(e.ObrasNuevas, "SubObrasUno", "SubObrasVarios"));

    private string Cantidad(int? unidades, string claveUno, string claveVarios) =>
        Textos[unidades == 1 ? claveUno : claveVarios, Unidades(unidades)].Value;

    private string Unidades(int? unidades) => unidades?.ToString(CultureInfo.CurrentCulture) ?? Textos["SinDato"].Value;

    private string TextoCuota(EmpresaFacturada e)
    {
        if (e.ImportesOcultos)
            return Textos["SinImporte"].Value;
        if (e.SinTarifa)
            return Textos["SinTarifa"].Value;
        if (e.SinTarifaEnElMes)
            return Textos["SinTarifaEnElMes"].Value;
        // Con todos los conceptos sin cobrar la cuota es «0 €» (la línea lleva su moneda), no un hueco.
        return e.Cuota.Count > 0 ? Dinero(e.Cuota) : Textos["SinImporte"].Value;
    }

    private static string ClaseCuota(EmpresaFacturada e) =>
        (e.SinTarifa || e.SinTarifaEnElMes) && !e.ImportesOcultos ? "fct-cuota fct-cuota-aviso" : "fct-cuota";

    private string TextoTotal() => _modelo is { Total.Count: > 0 } ? Dinero(_modelo.Total) : Textos["SinImporte"].Value;

    /// <summary>El total no incluye las Empresas que quien mira no alcanza por completo: se dice junto a la cifra.</summary>
    private string TextoTotalParcial => _modelo is { TenantsSinAlcanceCompleto: 1 }
        ? Textos["TotalParcialUna"].Value
        : Textos["TotalParcial", _modelo?.TenantsSinAlcanceCompleto ?? 0].Value;

    /// <summary>
    /// Con línea de facturación las unidades son las de la línea (unidades × precio = importe). Si el Excel de extranjeros
    /// cuenta otras, se enseña como información complementaria, nunca en su lugar.
    /// </summary>
    private string? ComplementoUnidades(EmpresaFacturada e, ConceptoFacturado c) =>
        c.Concepto == ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero && c.Moneda is not null && c.Unidades != e.ExtranjerosEnExcel
            ? Textos["ExtranjerosEnExcel", e.ExtranjerosEnExcel.ToString(CultureInfo.CurrentCulture)].Value
            : null;

    // ------------------------------------------------------------------ conceptos

    private string NombreConcepto(ConceptoTarifaOperadorCae concepto) => concepto switch
    {
        ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero => Textos["ConceptoExtranjeros"].Value,
        ConceptoTarifaOperadorCae.CentroNuevo => Textos["ConceptoCentros"].Value,
        _ => Textos["ConceptoObras"].Value,
    };

    private string UnidadConcepto(ConceptoTarifaOperadorCae concepto) => concepto switch
    {
        ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero => Textos["UnidadExtranjero"].Value,
        ConceptoTarifaOperadorCae.CentroNuevo => Textos["UnidadCentro"].Value,
        _ => Textos["UnidadObra"].Value,
    };

    private string TextoTarifa(EmpresaFacturada e, ConceptoFacturado c)
    {
        if (e.ImportesOcultos)
            return Textos["SinImporte"].Value;
        return c.Estado switch
        {
            EstadoTarifaConcepto.NoSeCobra => Textos["NoSeCobra"].Value,
            EstadoTarifaConcepto.Cobra when c.Precio is { } precio =>
                Textos["TarifaPorUnidad", Dinero(precio, c.Moneda, true), UnidadConcepto(c.Concepto)].Value,
            EstadoTarifaConcepto.Cobra or EstadoTarifaConcepto.SinDato => Textos["SinDato"].Value,
            _ => Textos["SinTarifa"].Value,
        };
    }

    private string TextoImporte(ConceptoFacturado c) =>
        c.Estado is EstadoTarifaConcepto.Cobra or EstadoTarifaConcepto.SinDato && c.Importe is { } importe
            ? Dinero(importe, c.Moneda, false)
            : Textos["SinImporte"].Value;

    private static bool TarifaActiva(ConceptoFacturado c) => c.Estado == EstadoTarifaConcepto.Cobra;

    private string TextoGestiones(EmpresaFacturada e) => e.Gestiones is { } gestiones
        ? Textos["GestionesDetalle", Math.Max(0, gestiones - (e.GestionesExtranjero ?? 0)).ToString(CultureInfo.CurrentCulture),
            (e.GestionesExtranjero ?? 0).ToString(CultureInfo.CurrentCulture)].Value
        : Textos["SinDato"].Value;

    private string DineroOSinDato(double? valor, EmpresaFacturada e) =>
        valor is { } v && e.Cuota.Count == 1 ? Dinero((decimal)v, e.Cuota[0].Moneda, true) : Textos["SinDato"].Value;

    /// <summary>
    /// «Costo × gestión» con su cuenta, como la maqueta y la tabla del Cuadro: «(cuota − importe de extranjeros) ÷ gestiones
    /// normales». Solo se pinta la cuenta con una única moneda y con las cifras a la vista; el valor lo da el modelo.
    /// </summary>
    private string CostoPorGestionConCuenta(EmpresaFacturada e)
    {
        var valor = DineroOSinDato(e.CostoPorGestion, e);
        if (e.CostoPorGestion is null || e.Cuota.Count != 1 || e.Gestiones is not { } gestiones)
            return valor;

        var cuota = e.Cuota[0];
        var importeExtranjeros = e.Concepto(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero).Importe ?? 0m;
        var normales = Math.Max(0, gestiones - (e.GestionesExtranjero ?? 0));
        return Textos["ValorConCuenta", valor,
            Textos["CuentaGestionesNormales", Dinero(cuota.Importe - importeExtranjeros, cuota.Moneda, false), normales.ToString(CultureInfo.CurrentCulture)].Value].Value;
    }

    /// <summary>«Costo × extranjero» con su cuenta: «importe de extranjeros ÷ gestiones de extranjeros».</summary>
    private string CostoPorExtranjeroConCuenta(EmpresaFacturada e)
    {
        var valor = DineroOSinDato(e.CostoPorExtranjero, e);
        if (e.CostoPorExtranjero is null || e.Cuota.Count != 1 || e.GestionesExtranjero is not { } gestionesExtranjero)
            return valor;

        var importeExtranjeros = e.Concepto(ConceptoTarifaOperadorCae.VisitaTrabajadorExtranjero);
        if (importeExtranjeros.Importe is not { } importe)
            return valor;

        return Textos["ValorConCuenta", valor,
            Textos["CuentaGestionesExtranjero", Dinero(importe, importeExtranjeros.Moneda ?? e.Cuota[0].Moneda, false), gestionesExtranjero.ToString(CultureInfo.CurrentCulture)].Value].Value;
    }

    private string TextoRelacion(EmpresaFacturada e) => e.Relacion is { } r
        ? "×" + r.ToString("0.0", CultureInfo.CurrentCulture)
        : Textos["SinDato"].Value;

    // ------------------------------------------------------------------ dinero

    private static string Simbolo(string? moneda) => (moneda ?? "EUR").Trim().ToUpperInvariant() switch
    {
        "EUR" => "€",
        "USD" => "$",
        var otra => otra,
    };

    /// <summary>«1.234 €» o «40,00 €»: con decimales los precios y las tasas, sin ellos los importes enteros.</summary>
    private static string Dinero(decimal importe, string? moneda, bool decimales)
    {
        var enteroExacto = !decimales && decimal.Round(importe, 0) == importe;
        return importe.ToString(enteroExacto ? "N0" : "N2", CultureInfo.CurrentCulture) + " " + Simbolo(moneda);
    }

    private static string Dinero(IReadOnlyList<ImporteEnMoneda> importes) =>
        string.Join(" + ", importes.Select(i => Dinero(i.Importe, i.Moneda, false)));

    // ------------------------------------------------------------------ exportaciones

    private string RutaExcel => FormattableString.Invariant($"{FacturacionEndpoints.RutaCuotaDelOperador}?anyo={_anyo}&mes={_mes}");

    private string RutaExtranjeros =>
        FormattableString.Invariant($"{CuadroDireccionEndpoints.RutaExtranjerosDelMes}?anyo={_anyo}&mes={_mes}");

    private int ExtranjerosDelMes => _modelo?.ExtranjerosDelMes ?? 0;

    private string TituloExtranjeros => ExtranjerosDelMes > 0
        ? Textos["ExtranjerosFilas", ExtranjerosDelMes.ToString(CultureInfo.CurrentCulture)].Value
        : Textos["ExtranjerosNinguno", NombreMes(_anyo, _mes)].Value;

    // ------------------------------------------------------------------ liquidación y cobro (V-2)

    private string RutaLiquidacion => FormattableString.Invariant($"{FacturacionEndpoints.RutaLiquidacionDelOperador}?anyo={_anyo}&mes={_mes}");

    /// <summary>La liquidación de un mes se exporta y su cobro se marca cuando el mes ha terminado.</summary>
    private bool MesTerminado => MesCuadroDireccion.EsValido(_anyo, _mes) && new MesCuadroDireccion(_anyo, _mes).FinUtc <= AhoraUtc;

    /// <summary>Exportar la liquidación solo lo ve quien ve importes (Administrador o Dirección CAE del Operador, D-F9).</summary>
    private bool PuedeExportarLiquidacion => _modelo is { ImportesOcultos: false };

    private string TituloLiquidacion => MesTerminado ? Textos["ExportarLiquidacionAyuda"].Value : Textos["ExportarLiquidacionMesEnCurso"].Value;

    private CobroLiquidacionOperadorCaeDto? CobroDe(EmpresaFacturada empresa) => _cobros.De(empresa.TenantId);

    private EstadoCobroLiquidacion EstadoCobro(EmpresaFacturada empresa) => CobroDe(empresa)?.Estado ?? EstadoCobroLiquidacion.Pendiente;

    private string ClaveCobro(EmpresaFacturada empresa) => EstadoCobro(empresa) switch
    {
        EstadoCobroLiquidacion.Cobrada => "cobrada",
        EstadoCobroLiquidacion.Impagada => "impagada",
        _ => "pendiente",
    };

    private string TextoEstadoCobro(EstadoCobroLiquidacion estado) => LiquidacionOperadorCsv.EstadoCobroTexto(estado, Textos);

    private string EtiquetaCobro(EmpresaFacturada empresa) => TextoEstadoCobro(EstadoCobro(empresa));

    private static readonly EstadoCobroLiquidacion[] EstadosCobro = Enum.GetValues<EstadoCobroLiquidacion>();

    private bool PuedeMarcarCobro => _cobros.PuedeMarcar && MesTerminado;

    private EstadoCobroLiquidacion EstadoEditado(EmpresaFacturada empresa) =>
        _cobroEditado is { } e && e.TenantId == empresa.TenantId ? e.Estado : EstadoCobro(empresa);

    private string ReferenciaEditada(EmpresaFacturada empresa) =>
        _cobroEditado is { } e && e.TenantId == empresa.TenantId ? e.Referencia : CobroDe(empresa)?.ReferenciaFacturaEmisor ?? string.Empty;

    private bool HayCambiosCobro(EmpresaFacturada empresa) =>
        EstadoEditado(empresa) != EstadoCobro(empresa)
        || !string.Equals(ReferenciaEditada(empresa).Trim(), CobroDe(empresa)?.ReferenciaFacturaEmisor ?? string.Empty, StringComparison.Ordinal);

    private void EditarEstadoCobro(EmpresaFacturada empresa, object? valor)
    {
        if (Enum.TryParse<EstadoCobroLiquidacion>(valor?.ToString(), out var estado) && Enum.IsDefined(estado))
            _cobroEditado = (empresa.TenantId, estado, ReferenciaEditada(empresa));
    }

    private void EditarReferenciaCobro(EmpresaFacturada empresa, object? valor) =>
        _cobroEditado = (empresa.TenantId, EstadoEditado(empresa), valor?.ToString() ?? string.Empty);

    private async Task GuardarCobroAsync(EmpresaFacturada empresa)
    {
        if (_guardandoCobro || !PuedeMarcarCobro)
            return;

        _guardandoCobro = true;
        try
        {
            var referencia = ReferenciaEditada(empresa).Trim();
            var resultado = await Mediator.Send(new MarcarCobroLiquidacionOperadorCaeCommand(
                empresa.TenantId, _anyo, _mes, EstadoEditado(empresa), referencia.Length == 0 ? null : referencia, CobroDe(empresa)?.Version));
            if (!resultado.EsExitoso)
            {
                ToastService.MostrarError(Textos["CobroError"].Value, resultado.Error);
                // Otra persona marcó a la vez: se enseña su marca para que esta decida si aplica la suya encima.
                if (resultado.Error == AutorizacionCobrosLiquidacionOperadorCae.Conflicto)
                {
                    _cobros = await Mediator.Send(new ObtenerCobrosLiquidacionOperadorCaeQuery(_anyo, _mes));
                    _cobroEditado = null;
                }
                return;
            }

            _cobros = await Mediator.Send(new ObtenerCobrosLiquidacionOperadorCaeQuery(_anyo, _mes));
            _cobroEditado = null;
            ToastService.Mostrar(Textos["CobroGuardado"].Value, TonoToast.Exito);
        }
        catch (ValidationException)
        {
            ToastService.Mostrar(Textos["CobroError"].Value, TonoToast.Error);
        }
        finally
        {
            _guardandoCobro = false;
        }
    }

    // ------------------------------------------------------------------ drawer de tarifas

    private readonly InstantaneaFormulario _instantanea = new();
    private bool _drawerVisible;
    private bool _guardando;
    private string? _errorGuardar;
    private Guid _drawerTenantId;
    private string _drawerNombre = string.Empty;
    private string _moneda = "EUR";

    /// <summary>La moneda de la tarifa en vigor al abrir el drawer; null si la Empresa no tenía tarifa.</summary>
    private string? _monedaOriginal;

    private readonly bool[] _activo = new bool[3];

    /// <summary>El precio tal como lo escribió quien edita: se valida entero al guardar y un hueco nunca se guarda como 0.</summary>
    private readonly string?[] _precioTexto = new string?[3];

    private readonly string?[] _errorPrecio = new string?[3];

    private bool DrawerSinTarifa => _tarifas is null || _tarifas.All(t => t.PropietarioTenantId != _drawerTenantId);

    private bool CambiaMoneda => _monedaOriginal is not null && !string.Equals(_moneda, _monedaOriginal, StringComparison.OrdinalIgnoreCase);

    /// <summary>Una moneda guardada que el selector no ofrece (EUR y USD) se añade para no perderla al abrir.</summary>
    private bool MonedaOriginalFueraDeLista => _monedaOriginal is { } m && m != "EUR" && m != "USD";

    private bool HayCambiosTarifas => _drawerVisible && _instantanea.Difiere(ValoresDrawer());

    private object?[] ValoresDrawer() => [_moneda, _activo[0], _precioTexto[0], _activo[1], _precioTexto[1], _activo[2], _precioTexto[2]];

    private TarifaOperadorCaeDto? Vigente(Guid tenantId, ConceptoTarifaOperadorCae concepto) =>
        _tarifas is null ? null : ValoracionOperadorCae.VigenteEn(_tarifas, tenantId, concepto, AhoraUtc);

    private void AbrirTarifas(EmpresaFacturada empresa)
    {
        if (_tarifas is null)
            return;

        _drawerTenantId = empresa.TenantId;
        _drawerNombre = empresa.Nombre;
        _errorGuardar = null;
        _monedaOriginal = Conceptos.Select(c => Vigente(empresa.TenantId, c)).FirstOrDefault(v => v is not null)?.MonedaIso.Trim().ToUpperInvariant();
        _moneda = _monedaOriginal ?? "EUR";
        for (var i = 0; i < Conceptos.Length; i++)
        {
            var version = Vigente(empresa.TenantId, Conceptos[i]);
            // Sin tarifa, como la maqueta: extranjeros activo y los otros dos sin cobrar, todos sin precio.
            _activo[i] = version?.Activa ?? i == 0;
            _precioTexto[i] = version?.PrecioUnitario.ToString(CultureInfo.InvariantCulture);
            _errorPrecio[i] = null;
        }

        _drawerVisible = true;
        _instantanea.Fijar(ValoresDrawer());
    }

    private Task CerrarDrawerAsync(bool visible)
    {
        _drawerVisible = visible;
        if (!visible)
            _errorGuardar = null;
        return Task.CompletedTask;
    }

    private void AlternarActivo(int indice, bool valor)
    {
        _activo[indice] = valor;
        _errorPrecio[indice] = null;
    }

    private void FijarPrecio(int indice, object? valor)
    {
        _precioTexto[indice] = valor?.ToString();
        _errorPrecio[indice] = null;
    }

    private string UnidadPrecio => _moneda == "USD" ? Textos["UnidadPrecioUsd"].Value : Textos["UnidadPrecioEur"].Value;

    private string NombreTarifaDrawer(int indice) => indice == 0 ? Textos["NombreTarifaExtranjeros"].Value : NombreConcepto(Conceptos[indice]);

    private string AyudaDrawer(int indice) => indice switch
    {
        0 => Textos["AyudaExtranjeros"].Value,
        1 => Textos["AyudaCentros"].Value,
        _ => Textos["AyudaObras"].Value,
    };

    private string? MotivoGuardarDeshabilitado => HayCambiosTarifas ? null : Textos["MotivoSinCambios"].Value;

    /// <summary>Lo máximo que admite el comando (<see cref="FijarTarifasOperadorCaeCommandValidator"/>).</summary>
    private const decimal PrecioMaximo = 999_999.99m;

    /// <summary>
    /// Un precio válido: número con punto o coma decimal, de cero a <see cref="PrecioMaximo"/> y con como mucho dos
    /// decimales. Sin separador de miles: «36,5» es 36,50 y no 365.
    /// </summary>
    private static bool TryLeerPrecio(string? texto, out decimal precio)
    {
        precio = 0m;
        var limpio = texto?.Trim().Replace(',', '.');
        return !string.IsNullOrEmpty(limpio)
            && decimal.TryParse(limpio, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out precio)
            && precio is >= 0m and <= PrecioMaximo
            && decimal.Round(precio, 2) == precio;
    }

    /// <summary>
    /// Valida los tres conceptos ANTES de enviar nada. Un concepto que se cobra necesita su precio: en blanco o ilegible no
    /// se guarda (nunca como 0). Uno que no se cobra no usa el precio y su casilla está deshabilitada: en blanco o ilegible
    /// conserva el de su versión anterior, o 0 si no tuvo ninguna, solo porque el comando exige una cifra; no se muestra
    /// ni se cobra.
    /// </summary>
    private bool ValidarPrecios(out decimal[] precios)
    {
        precios = new decimal[Conceptos.Length];
        var todoBien = true;
        for (var i = 0; i < Conceptos.Length; i++)
        {
            _errorPrecio[i] = null;
            if (!_activo[i])
            {
                precios[i] = TryLeerPrecio(_precioTexto[i], out var escrito)
                    ? escrito
                    : Vigente(_drawerTenantId, Conceptos[i])?.PrecioUnitario ?? 0m;
                continue;
            }

            if (string.IsNullOrWhiteSpace(_precioTexto[i]))
            {
                _errorPrecio[i] = Textos["ErrorPrecioVacio"].Value;
                todoBien = false;
            }
            else if (!TryLeerPrecio(_precioTexto[i], out precios[i]))
            {
                _errorPrecio[i] = Textos["ErrorPrecioNoValido"].Value;
                todoBien = false;
            }
        }

        return todoBien;
    }

    private async Task GuardarTarifasAsync()
    {
        if (_guardando || !HayCambiosTarifas)
            return;

        _guardando = true;
        _errorGuardar = null;
        try
        {
            if (!ValidarPrecios(out var precios))
            {
                _errorGuardar = Textos["ErrorRevisaPrecios"].Value;
                return;
            }

            // Una versión por concepto que cambió, todas en un comando: se guardan juntas o no se guarda ninguna.
            var pendientes = ConceptosAEnviar(precios).ToList();
            if (pendientes.Count == 0)
            {
                _drawerVisible = false;
                return;
            }

            _errorGuardar = await EnviarAsync(new FijarTarifasOperadorCaeCommand(_drawerTenantId, _moneda, [.. pendientes.Select(p => p.Concepto)]));
            if (_errorGuardar is not null)
                return;

            _drawerVisible = false;
            ToastService.Mostrar(Textos["AvisoTarifasGuardadas", NombresConceptos(pendientes.Select(p => p.Indice))].Value, TonoToast.Exito);
            await CargarAsync();
        }
        finally
        {
            _guardando = false;
        }
    }

    /// <summary>Envía las tarifas; null si se guardaron, y si no el motivo para enseñar en el drawer.</summary>
    private async Task<string?> EnviarAsync(FijarTarifasOperadorCaeCommand comando)
    {
        try
        {
            var resultado = await Mediator.Send(comando);
            return resultado.EsFallido ? resultado.Error.Mensaje : null;
        }
        catch (ValidationException ex)
        {
            return ex.Errors.FirstOrDefault()?.ErrorMessage ?? Textos["ErrorGuardarTarifas"].Value;
        }
        catch (Exception)
        {
            return Textos["ErrorGuardarTarifas"].Value;
        }
    }

    private string NombresConceptos(IEnumerable<int> indices) =>
        string.Join(", ", indices.Select(i => NombreTarifaDrawer(i).ToLower(CultureInfo.CurrentCulture)));

    /// <summary>
    /// Una versión nueva por concepto que cambió (y las tres si la Empresa no tenía tarifa o cambió la moneda: la tarifa
    /// se guarda entera).
    /// </summary>
    private IEnumerable<(int Indice, ConceptoDeTarifaOperadorCae Concepto)> ConceptosAEnviar(decimal[] precios)
    {
        var todas = DrawerSinTarifa;
        for (var i = 0; i < Conceptos.Length; i++)
        {
            var version = Vigente(_drawerTenantId, Conceptos[i]);
            var cambia = todas || version is null || version.Activa != _activo[i] || version.PrecioUnitario != precios[i]
                || !string.Equals(version.MonedaIso.Trim(), _moneda, StringComparison.OrdinalIgnoreCase);
            if (cambia)
                yield return (i, new ConceptoDeTarifaOperadorCae(Conceptos[i], precios[i], _activo[i]));
        }
    }
}
