using CaeManager.Domain.Common;
using System.Globalization;
using CaeManager.Application.Calendario.Queries;
using CaeManager.Application.Visitas.Queries.ObtenerVisitasParaCalendario;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Calendario.Components;
using CaeManager.Web.Features.Calendario.Recursos;
using CaeManager.Web.Features.Documentos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Calendario.Pages;

public partial class Calendario : CaeManager.Web.Components.PaginaInteractiva
{
    // Rejilla en lunes: las claves van en ese orden. Los nombres salen del
    // recurso y no de DateTimeFormat.AbbreviatedDayNames, que en es-ES da
    // «lun.» en minúscula y con punto.
    private static readonly string[] ClavesDiasSemana =
        ["DiaLunes", "DiaMartes", "DiaMiercoles", "DiaJueves", "DiaViernes", "DiaSabado", "DiaDomingo"];

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosCalendario> Textos { get; set; } = default!;

    /// <summary>
    /// Cultura de las fechas: la de la petición o el circuito, que
    /// RequestLocalization resuelve desde la cookie de idioma de la cuenta.
    /// </summary>
    private static CultureInfo Cultura => CultureInfo.CurrentCulture;

    private IEnumerable<string> NombresDiasSemana => ClavesDiasSemana.Select(clave => Textos[clave].Value);

    /// <summary>
    /// Fecha que la pantalla toma por «hoy»: el mes con el que arranca, al que
    /// vuelve «Hoy» y el día que resalta. Sin informar es el día de negocio,
    /// <see cref="DiaDeNegocio.Hoy()"/> (Europe/Madrid); el router nunca la
    /// rellena (la ruta no tiene segmentos ni lleva <c>[SupplyParameterFromQuery]</c>).
    /// Existe para que los tests fijen el día y no dependan del día en que se
    /// ejecutan (un test que cruza medianoche a fin de mes cambiaría de mes a mitad).
    /// </summary>
    [Parameter] public DateOnly? Hoy { get; set; }

    private DateOnly HoyEfectivo => Hoy ?? DiaDeNegocio.Hoy();

    private DateOnly _mesActual;
    private DateOnly _semanaActual;
    private bool _vistaSemana;
    private ElementReference _tabMes;
    private ElementReference _tabSemana;
    private IReadOnlyList<SemanaEmpresaDto> _empresasSemana = [];
    private SemanaEmpresaDto? _empresaReclamacion;
    private IReadOnlyList<VencimientoCalendarioDto> _vencimientos = [];
    private IReadOnlyList<VisitaCalendarioDto> _visitas = [];
    private bool _cargando = true;
    private bool _error;
    private DateOnly? _diaSeleccionado;

    /// <summary>Lo que pintan las capas «Festivos» y «Jornada intensiva» del mes; lo entrega <see cref="CapasCalendario"/>.</summary>
    private MarcasCapasMes _marcasCapas = MarcasCapasMes.Vacias;

    /// <summary>
    /// Número de la carga vigente. Cada <see cref="CargarAsync"/> se queda con
    /// uno nuevo; una respuesta que vuelve cuando ya hay otro no es la del mes
    /// que se ve y se descarta entera (datos, error y fin de carga).
    /// </summary>
    private int _versionCarga;

    /// <summary>Una celda de la rejilla: los días de relleno de la primera y última semana llevan <see cref="DelMes"/> a false.</summary>
    private readonly record struct CeldaCalendario(DateOnly Fecha, bool DelMes);

    private string TituloMes => Capitalizar((_vistaSemana ? _semanaActual : _mesActual).ToString("MMMM yyyy", Cultura));

    protected override Task OnInitializedAsync()
    {
        _mesActual = PrimeroDeMes(HoyEfectivo);
        _semanaActual = Lunes(HoyEfectivo);
        return CargarAsync();
    }

    // Navegar de mes mientras otra carga sigue en vuelo deja dos cargas
    // abiertas que pueden volver en cualquier orden. Por eso: el mes se captura
    // antes del primer await (las dos consultas piden el MISMO mes aunque
    // _mesActual cambie entre ellas), y lo que vuelve de una carga que ya no es
    // la vigente no toca el estado — ni datos, ni error, ni _cargando.
    private async Task CargarAsync()
    {
        var version = ++_versionCarga;
        var mes = _mesActual;
        var semana = _semanaActual;
        var vistaSemana = _vistaSemana;

        _cargando = true;
        _error = false;
        StateHasChanged();

        IReadOnlyList<VencimientoCalendarioDto> vencimientos;
        IReadOnlyList<VisitaCalendarioDto> visitas;
        try
        {
            if (vistaSemana)
            {
                var empresas = await Mediator.Send(new ObtenerSemanaPorEmpresaQuery(semana));
                if (version != _versionCarga) return;
                _empresasSemana = empresas;
                _cargando = false;
                return;
            }
            vencimientos = await Mediator.Send(new ObtenerVencimientosMesQuery(mes.Year, mes.Month));
            visitas = await Mediator.Send(new ObtenerVisitasParaCalendarioQuery(mes.Year, mes.Month));
        }
        catch (Exception)
        {
            if (version != _versionCarga) return;
            _error = true;
            _cargando = false;
            return;
        }

        if (version != _versionCarga) return;
        _vencimientos = vencimientos;
        _visitas = visitas;
        _cargando = false;
    }

    private static DateOnly PrimeroDeMes(DateOnly fecha) => new(fecha.Year, fecha.Month, 1);
    private static DateOnly Lunes(DateOnly fecha) => fecha.AddDays(-((int)fecha.DayOfWeek + 6) % 7);

    private Task CambiarVistaAsync(bool semana)
    {
        _vistaSemana = semana;
        _diaSeleccionado = null;
        return CargarAsync();
    }

    private async Task CambiarVistaTecladoAsync(KeyboardEventArgs e, bool semana)
    {
        bool? destino = e.Key switch
        {
            "ArrowLeft" or "ArrowRight" => !semana,
            "Home" => false,
            "End" => true,
            _ => null
        };
        if (destino is not { } nuevaVista) return;
        var carga = CambiarVistaAsync(nuevaVista);
        await (nuevaVista ? _tabSemana : _tabMes).FocusAsync();
        await carga;
    }

    private Task MesAnteriorAsync()
    {
        if (_vistaSemana) _semanaActual = _semanaActual.AddDays(-7);
        else _mesActual = _mesActual.AddMonths(-1);
        _diaSeleccionado = null;
        return CargarAsync();
    }

    private Task MesSiguienteAsync()
    {
        if (_vistaSemana) _semanaActual = _semanaActual.AddDays(7);
        else _mesActual = _mesActual.AddMonths(1);
        _diaSeleccionado = null;
        return CargarAsync();
    }

    private Task MesActualAsync()
    {
        _mesActual = PrimeroDeMes(HoyEfectivo);
        _semanaActual = Lunes(HoyEfectivo);
        _diaSeleccionado = null;
        return CargarAsync();
    }

    private void SeleccionarDia(DateOnly dia)
    {
        if (VencimientosDelDia(dia).Count > 0 || VisitasDelDia(dia).Count > 0)
            _diaSeleccionado = dia;
    }

    private void CerrarDetalle() => _diaSeleccionado = null;

    // Detalle del día (DetalleDia): Renovar lleva a Documentos con el documento abierto. /visitas no admite hoy un
    // parámetro que abra una visita concreta, así que el destino es la lista; por eso el enlace dice «Ir a Visitas» y
    // no el «Abrir visita» del mockup, que prometería algo que no ocurre.
    private IReadOnlyList<FilaDetalleDia> FilasDelDiaSeleccionado => _diaSeleccionado is { } dia
        ? VencimientosDelDia(dia).Select(v => new FilaDetalleDia(
            v.DocumentoId, v.TrabajadorNombre, v.TipoDocumentoNombre,
            EstadoDocumentoUi.Texto(v.Estado), EstadoDocumentoUi.Tono(v.Estado), v.Reclamable, v.EmpresaId, v.EmpresaNombre, v.Adelanto)).ToArray()
        : [];

    // «Reclamar» desde el día del Mes: el drawer de lote es de un único titular, así que el detalle ofrece un botón por
    // Empresa y aquí llegan los Documentos de UNA. Se acota a lo que el Mes marcó reclamable (la regla de la Semana más la
    // Asignación reclamable del lote, AsignacionesReclamables) y se reutiliza el drawer de la Semana por Empresa; el envío revalida el alcance de gestión.
    private void ReclamarDelDia(IReadOnlyList<Guid> documentoIds)
    {
        if (_diaSeleccionado is not { } dia) return;
        // Un documento puede salir varios días (vence antes en algún Centro): cuenta el vencimiento del día que se pulsó.
        var elegidos = VencimientosDelDia(dia)
            .Where(v => v.Reclamable && v.EmpresaId is not null && documentoIds.Contains(v.DocumentoId))
            .DistinctBy(v => v.DocumentoId)
            .ToList();
        _diaSeleccionado = null;
        if (elegidos.Count == 0 || elegidos.Select(v => v.EmpresaId).Distinct().Count() != 1) return;

        var primero = elegidos[0];
        _empresaReclamacion = new SemanaEmpresaDto(primero.EmpresaId!.Value, primero.EmpresaNombre ?? string.Empty,
            [.. elegidos.Select(v => new DocumentoSemanaDto(v.DocumentoId, v.FechaVencimiento, false,
                v.TipoDocumentoNombre, v.TrabajadorNombre, true, true))],
            false);
    }

    private IReadOnlyList<VisitaCalendarioDto> VisitasDelDiaSeleccionado => _diaSeleccionado is { } dia ? VisitasDelDia(dia) : [];

    private List<VencimientoCalendarioDto> VencimientosDelDia(DateOnly dia) =>
        _vencimientos.Where(v => v.FechaVencimiento == dia).ToList();

    // Una Visita cubre un rango, no un solo día — a diferencia de
    // VencimientosDelDia, aquí se comprueba que el día caiga dentro de
    // [FechaInicio, FechaFin], no una igualdad exacta.
    private List<VisitaCalendarioDto> VisitasDelDia(DateOnly dia) =>
        _visitas.Where(v => dia >= v.FechaInicio && dia <= v.FechaFin).ToList();

    private static EstadoDocumento? PeorEstado(IReadOnlyList<VencimientoCalendarioDto> vencimientosDelDia)
    {
        if (vencimientosDelDia.Count == 0) return null;

        if (vencimientosDelDia.Any(v => v.Estado == EstadoDocumento.Vencido)) return EstadoDocumento.Vencido;
        if (vencimientosDelDia.Any(v => v.Estado == EstadoDocumento.Urgente)) return EstadoDocumento.Urgente;
        if (vencimientosDelDia.Any(v => v.Estado == EstadoDocumento.Proximo)) return EstadoDocumento.Proximo;
        return EstadoDocumento.Vigente;
    }

    /// <summary>
    /// Nombre accesible del día: el color del recuento es su peor estado, y el
    /// color solo no puede ser la información (WCAG 1.4.1) — aquí va dicho.
    /// </summary>
    private string EtiquetaDia(
        DateOnly dia,
        IReadOnlyList<VencimientoCalendarioDto> vencimientosDelDia,
        IReadOnlyList<VisitaCalendarioDto> visitasDelDia,
        EstadoDocumento? peorEstado)
    {
        var partes = new List<string>();
        if (peorEstado is not null)
            partes.Add(Textos["EtiquetaDiaPeorEstado",
                Contar(vencimientosDelDia.Count, "VencimientoUno", "VencimientoVarios"),
                EstadoDocumentoUi.TextoDeSeveridad(peorEstado.Value).ToLower(Cultura)]);
        if (visitasDelDia.Count > 0)
            partes.Add(Contar(visitasDelDia.Count, "VisitaProgramadaUna", "VisitaProgramadaVarias"));

        return Textos["EtiquetaDia", dia.ToString(Textos["FormatoDiaMes"], Cultura),
            string.Join($" {Textos["ConjuncionY"]} ", partes)];
    }

    /// <summary>
    /// Recuento con su sustantivo. Singular solo para 1: es la regla de es-ES
    /// y de ca-ES; una cultura con más formas de plural necesitaría otra cosa.
    /// </summary>
    private string Contar(int cantidad, string claveSingular, string clavePlural) =>
        Textos[cantidad == 1 ? claveSingular : clavePlural, cantidad];

    private static string Capitalizar(string texto) =>
        string.IsNullOrEmpty(texto) ? texto : char.ToUpper(texto[0], Cultura) + texto[1..];

    private static int NumeroSemanaIso(DateOnly fecha) => ISOWeek.GetWeekOfYear(fecha.ToDateTime(TimeOnly.MinValue));

    /// <summary>Las celdas del mes agrupadas por semana (de lunes a domingo), para pintar delante el número ISO.</summary>
    private IEnumerable<CeldaCalendario[]> SemanasDelMes() => CeldasDelMes().Chunk(7);

    // Rejilla de semana en lunes (convención española). La primera y la
    // última semana se completan con los días del mes anterior/siguiente,
    // marcados como fuera del mes: se pintan atenuados y no son interactivos.
    private List<CeldaCalendario> CeldasDelMes()
    {
        var primerDia = _mesActual;
        var ultimoDia = primerDia.AddMonths(1).AddDays(-1);
        var diaSemanaInicio = primerDia.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)primerDia.DayOfWeek;

        var celdas = new List<CeldaCalendario>();
        for (var i = diaSemanaInicio - 1; i >= 1; i--)
            celdas.Add(new CeldaCalendario(primerDia.AddDays(-i), DelMes: false));
        for (var dia = primerDia; dia <= ultimoDia; dia = dia.AddDays(1))
            celdas.Add(new CeldaCalendario(dia, DelMes: true));
        var siguiente = ultimoDia.AddDays(1);
        while (celdas.Count % 7 != 0)
        {
            celdas.Add(new CeldaCalendario(siguiente, DelMes: false));
            siguiente = siguiente.AddDays(1);
        }

        return celdas;
    }
}
