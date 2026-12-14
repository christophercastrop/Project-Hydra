using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

public enum BloqueoDecision { Ninguno, RequiereCuentaPropia, Otro }

public sealed record ResultadoAsignaciones(Guid ContratoId, IReadOnlyList<string> Avisos, IReadOnlyList<string> Errores,
    BloqueoDecision Bloqueo, int? ConfirmadasEnBloque);

public partial class PanelAsignacionesContrato
{
    [Parameter, EditorRequired] public ContratoAccesoDto Contrato { get; set; } = default!;
    [Parameter] public string Empresa { get; set; } = string.Empty;
    [Parameter] public string? Centro { get; set; }
    [Parameter] public string? HoraLectura { get; set; }
    [Parameter] public IReadOnlyList<AsignacionContratoAccesoDto>? Filas { get; set; }
    [Parameter] public bool PuedeEscribir { get; set; }
    [Parameter] public bool ErrorCarga { get; set; }
    [Parameter] public ResultadoAsignaciones? Resultado { get; set; }
    [Parameter] public EventCallback<ResultadoAsignaciones> AlDecidir { get; set; }
    [Parameter] public EventCallback<Guid> Actualizar { get; set; }
    [Parameter] public EventCallback AlCerrarDialogo { get; set; }

    internal bool DialogoAbierto => _dialogo != Dialogo.Ninguno;

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosContratosAcceso> Textos { get; set; } = default!;

    private enum Dialogo { Ninguno, Exceso, Rechazo, Bloque }

    private static readonly (EstadoAsignacionTrabajadorContrato? Estado, string Clave)[] Filtros =
    [
        (null, "AsigTodas"),
        (EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, "AsigPorDecidir"),
        (EstadoAsignacionTrabajadorContrato.Confirmada, "AsigConfirmadas"),
        (EstadoAsignacionTrabajadorContrato.Rechazada, "AsigRechazadas"),
    ];

    private EstadoAsignacionTrabajadorContrato? _filtro;
    private readonly HashSet<Guid> _seleccion = [];
    private ElementReference _cabecera;
    private bool _indeterminada;
    private Dialogo _dialogo;
    private AsignacionContratoAccesoDto[] _propuesta = [];
    private bool _ocupado;
    private int _caben;

    private bool PuedeDecidir => PuedeEscribir && (Resultado is null || Resultado.Bloqueo == BloqueoDecision.Ninguno)
        && Filas is not null && Contrato.Vinculado && !Cerrado(Contrato);
    private static bool Cerrado(ContratoAccesoDto contrato) =>
        contrato.Estado is EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Rechazado;

    private int Confirmadas => Contar(EstadoAsignacionTrabajadorContrato.Confirmada);
    private int Contar(EstadoAsignacionTrabajadorContrato? estado) =>
        Filas?.Count(f => estado is null || f.Estado == estado) ?? 0;
    private IEnumerable<AsignacionContratoAccesoDto> Visibles => (Filas ?? [])
        .Where(f => _filtro is null || f.Estado == _filtro)
        .OrderBy(f => f.Estado).ThenByDescending(f => f.AsignadaEnUtc).ThenBy(f => f.AsignacionId);

    private static string Nombre(AsignacionContratoAccesoDto fila) => $"{fila.Nombre} {fila.Apellidos}".Trim();
    private static string Fecha(DateTime fecha) => ContratoAccesoUi.Fecha(DiaDeNegocio.De(fecha));
    private string Total(int cantidad) => Contrato.CupoTrabajadores is { } maximo
        ? Textos["AsigDe", cantidad, maximo].Value : cantidad.ToString();
    private string Confirmar(int cantidad) => Textos[cantidad == 1 ? "AsigConfirmarUna" : "AsigConfirmarVarias", cantidad].Value;

    /// <summary>Qué pasará con la fila propuesta <paramref name="posicion"/>: se confirma si cabe en el cupo.</summary>
    private LocalizedString Destino(int posicion) => Textos[posicion < _caben ? "AsigSeConfirma" : "AsigQueda"];

    private string Documento(AsignacionContratoAccesoDto fila) => fila.Estado switch
    {
        EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar => Textos["AsigAlConfirmar"],
        EstadoAsignacionTrabajadorContrato.Confirmada when fila.Dni is { Length: > 4 } dni => Textos["AsigDni", dni[^4..]],
        _ => Textos["AsigOculto"],
    };

    private void Filtrar(EstadoAsignacionTrabajadorContrato? estado)
    {
        _filtro = estado;
        _seleccion.Clear();
    }

    private void Seleccionar(Guid id, ChangeEventArgs cambio)
    {
        if (_ocupado || !PuedeDecidir) return;
        if (cambio.Value is true) _seleccion.Add(id);
        else _seleccion.Remove(id);
    }

    private IEnumerable<AsignacionContratoAccesoDto> PendientesVisibles =>
        Visibles.Where(f => f.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);

    private int NumeroPendientesVisibles => _filtro is null or EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
        ? Contar(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar) : 0;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var parcial = PuedeDecidir && _seleccion.Count > 0 && _seleccion.Count < NumeroPendientesVisibles;
        if (parcial == _indeterminada) return;
        _indeterminada = parcial;
        if (!PuedeDecidir || NumeroPendientesVisibles == 0) return;

        try
        {
            await using var modulo = await JS.InvokeAsync<IJSObjectReference>("import", "./js/seleccion-asignaciones.js");
            if (modulo is not null) await modulo.InvokeVoidAsync("sincronizarCabecera", _cabecera);
        }
        catch (Exception)
        {
            // La marca visual es opcional. La selección y aria-checked no dependen del módulo.
        }
    }

    private void SeleccionarTodas(ChangeEventArgs cambio)
    {
        if (_ocupado || !PuedeDecidir) return;
        _seleccion.Clear();
        if (cambio.Value is true) _seleccion.UnionWith(PendientesVisibles.Select(f => f.AsignacionId));
    }

    private Task ConfirmarSeleccionAsync()
    {
        var filas = PendientesVisibles.Where(f => _seleccion.Contains(f.AsignacionId)).ToArray();
        if (filas.Length == 0) return Task.CompletedTask;
        if (filas.Length == 1) return ConfirmarAsync(filas[0]);

        Abrir(Dialogo.Bloque, filas);
        return Task.CompletedTask;
    }

    private Task ConfirmarAsync(AsignacionContratoAccesoDto fila)
    {
        if (Contrato.CupoTrabajadores is { } maximo && Confirmadas >= maximo)
        {
            Abrir(Dialogo.Exceso, [fila]);
            return Task.CompletedTask;
        }
        return DecidirAsync([fila], Dialogo.Ninguno);
    }

    private void Abrir(Dialogo dialogo, AsignacionContratoAccesoDto[] filas)
    {
        if (!PuedeDecidir || _ocupado || _dialogo != Dialogo.Ninguno) return;
        _propuesta = filas;
        _caben = Contrato.CupoTrabajadores is { } maximo ? Math.Clamp(maximo - Confirmadas, 0, filas.Length) : filas.Length;
        _dialogo = dialogo;
    }

    private void LimpiarDialogo()
    {
        _dialogo = Dialogo.Ninguno;
        _propuesta = [];
    }

    private async Task Cerrar()
    {
        if (_ocupado || !DialogoAbierto) return;
        LimpiarDialogo();
        await AlCerrarDialogo.InvokeAsync();
    }

    private Task CerrarDialogo(bool visible) => visible ? Task.CompletedTask : Cerrar();

    private async Task RecargarAsync()
    {
        if (_ocupado) return;
        _ocupado = true;
        Filtrar(null);
        try
        {
            await Actualizar.InvokeAsync(Contrato.Id);
        }
        finally
        {
            _ocupado = false;
        }
    }

    private string Titulo => _dialogo switch
    {
        Dialogo.Exceso => Textos["AsigPreguntaExceso", Nombre(_propuesta[0])],
        Dialogo.Rechazo => Textos["AsigPreguntaRechazo", Nombre(_propuesta[0])],
        _ when _caben == 0 => Textos["AsigSinPlazas"],
        _ when _caben == _propuesta.Length => Textos["AsigPreguntaBloque", _caben],
        _ => Textos[_caben == 1 ? "AsigCabeUna" : "AsigCaben", _caben],
    };

    private Task AceptarAsync() => _dialogo == Dialogo.Ninguno ? Task.CompletedTask :
        DecidirAsync(_dialogo == Dialogo.Bloque ? _propuesta.Take(_caben).ToArray() : _propuesta, _dialogo);

    private async Task DecidirAsync(AsignacionContratoAccesoDto[] filas, Dialogo origen)
    {
        if (_ocupado || !PuedeDecidir || filas.Length == 0 || origen != _dialogo) return;
        _ocupado = true;
        var avisos = new List<string>();
        var errores = new List<string>();
        var bloqueo = BloqueoDecision.Ninguno;
        var contrato = Contrato;
        var rechazar = origen == Dialogo.Rechazo;
        var decision = rechazar ? DecisionAsignacionTrabajador.Rechazar : DecisionAsignacionTrabajador.Confirmar;
        var total = origen == Dialogo.Bloque ? _propuesta.Length : 1;
        var exitos = 0;
        var inciertas = false;
        var exceso = false;
        try
        {
            // El comando no recibe versión. Evitamos decidir con un cierre ya visible o reutilizar
            // una aceptación del máximo para otro cupo. La base vuelve a contar al decidir cada fila.
            foreach (var fila in filas)
            {
                ContratoAccesoDto? actual;
                try
                {
                    actual = await Mediator.Send(new ObtenerContratoAccesoPorIdQuery(contrato.Id));
                }
                catch (Exception)
                {
                    errores.Add(Textos["AsigIncidencia", Nombre(fila), Textos["AsigFalloLecturaPrevia"].Value]);
                    continue;
                }

                try
                {
                    if (actual is null || !actual.Vinculado || Cerrado(actual) || actual.CentroId != contrato.CentroId)
                    {
                        errores.Add(Textos[actual is not null && Cerrado(actual) ? "AsigCerrado" : "AsigNoEncontrada"]);
                        break;
                    }
                    if (!rechazar && actual.CupoTrabajadores != contrato.CupoTrabajadores)
                    {
                        errores.Add(Textos["AsigCambioMaximo"]);
                        break;
                    }

                    var resultado = await Mediator.Send(new DecidirAsignacionTrabajadorCommand(
                        contrato.Id, fila.AsignacionId, decision, SuperarCupo: origen == Dialogo.Exceso));
                    if (resultado.EsFallido)
                    {
                        var error = resultado.Error;
                        if (RequiereCuentaPropia(error))
                        {
                            bloqueo = BloqueoDecision.RequiereCuentaPropia;
                            break;
                        }
                        if (error.Codigo == "Contexto.SeleccionObsoleta" ||
                            error.Codigo.StartsWith("Autorizacion.", StringComparison.Ordinal) ||
                            error.Codigo.StartsWith("Tenant.", StringComparison.Ordinal) ||
                            error.Codigo.StartsWith("Comercial.", StringComparison.Ordinal))
                        {
                            bloqueo = BloqueoDecision.Otro;
                            errores.Add(error.Codigo == "Contexto.SeleccionObsoleta" ? Textos["AsigContextoObsoleto"].Value : error.Mensaje);
                            break;
                        }
                        exceso = error.Equals(DecisionAsignacionTrabajadorErrores.SuperaCupo);
                        errores.Add(Textos["AsigIncidencia", Nombre(fila), Mensaje(error)]);
                        if (exceso) break;
                    }
                    else if (resultado.Valor == ResultadoDecisionAsignacionTrabajador.SinCambios)
                    {
                        avisos.Add(Textos[rechazar ? "AsigYaRechazada" : "AsigYaConfirmada", Nombre(fila)]);
                    }
                    else
                    {
                        exitos++;
                        if (total == 1)
                            avisos.Add(Textos[rechazar ? "AsigHechoRechazo" : "AsigHechoConfirmar", Nombre(fila)]);
                    }
                }
                catch (Exception)
                {
                    inciertas = true;
                    errores.Add(Textos["AsigIncidencia", Nombre(fila), Textos["AsigIncierta"].Value]);
                }
            }

            var completo = total > 1 && exitos == total;
            if (total > 1 && (bloqueo == BloqueoDecision.Ninguno || exitos > 0 || avisos.Count > 0 || inciertas))
                avisos.Insert(0, Textos[completo ? "AsigBloqueConfirmado" : inciertas ? "AsigBalanceIncierto" : "AsigBalance", exitos, total]);

            LimpiarDialogo();
            Filtrar(null);
            await AlDecidir.InvokeAsync(new ResultadoAsignaciones(contrato.Id, avisos, errores, bloqueo, completo ? exitos : null));
        }
        finally
        {
            _ocupado = false;
        }

        if (exceso && origen == Dialogo.Ninguno && Filas?.FirstOrDefault(f =>
            f.AsignacionId == filas[0].AsignacionId && f.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar) is { } pendiente
            && Contrato.CupoTrabajadores is { } limite && Confirmadas >= limite)
            Abrir(Dialogo.Exceso, [pendiente]);
    }

    private static bool RequiereCuentaPropia(Error error) =>
        error.Equals(DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro) ||
        error.Equals(AutorizacionInboundErrores.SinCapacidad) ||
        error.Codigo is "Autorizacion.SoloLectura" or "Autorizacion.SesionPrivilegiadaSoloLectura"
            or "Autorizacion.BreakGlassSinCaminoDeEscritura" or "Autorizacion.ComandoFueraDelAprovisionamiento"
            or "Autorizacion.ComandoFueraDelRestablecimiento" or "Autorizacion.ComandoFueraDeLaRevocacion"
            or "Autorizacion.ComandoFueraDeLaConcesionAdministrador" or "Autorizacion.ComandoFueraDelAjusteSegundoFactor";

    private string Mensaje(Error error)
    {
        if (error.Equals(DecisionAsignacionTrabajadorErrores.Retirada)) return Textos["AsigRetirada"];
        if (error.Equals(DecisionAsignacionTrabajadorErrores.YaRechazada)) return Textos["AsigRechazoPrevio"];
        if (error.Equals(DecisionAsignacionTrabajadorErrores.NoEncontrada)) return Textos["AsigNoEncontrada"];
        if (error.Equals(DecisionAsignacionTrabajadorErrores.SuperaCupo)) return Textos["AsigExceso"];
        return Textos["AsigNoGuardada", error.Mensaje];
    }
}
