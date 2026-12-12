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

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

public partial class PanelAsignacionesContrato
{
    [Parameter, EditorRequired] public ContratoAccesoDto Contrato { get; set; } = default!;
    [Parameter] public string Empresa { get; set; } = string.Empty;
    [Parameter] public string? Centro { get; set; }
    [Parameter] public string? HoraLectura { get; set; }
    [Parameter] public IReadOnlyList<AsignacionContratoAccesoDto>? Filas { get; set; }
    [Parameter] public bool PuedeEscribir { get; set; }
    [Parameter] public bool ErrorCarga { get; set; }
    [Parameter] public EventCallback<Guid> Actualizar { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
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
    private readonly List<string> _avisos = [];
    private Dialogo _dialogo;
    private AsignacionContratoAccesoDto[] _propuesta = [];
    private bool _ocupado;
    private bool _denegado;
    private int _caben;

    private bool PuedeDecidir => PuedeEscribir && !_denegado && Filas is not null && Contrato.Vinculado && !Cerrado(Contrato);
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

    private Task ConfirmarSeleccionAsync()
    {
        var filas = Visibles.Where(f => f.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
            && _seleccion.Contains(f.AsignacionId)).ToArray();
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

    private void Cerrar()
    {
        _dialogo = Dialogo.Ninguno;
        _propuesta = [];
    }

    private void CerrarDialogo(bool visible)
    {
        if (!visible && !_ocupado) Cerrar();
    }

    private async Task RecargarAsync()
    {
        if (_ocupado) return;
        _ocupado = true;
        _avisos.Clear();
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
        _avisos.Clear();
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
                try
                {
                    var actual = await Mediator.Send(new ObtenerContratoAccesoPorIdQuery(contrato.Id));
                    if (actual is null || !actual.Vinculado || Cerrado(actual) || actual.CentroId != contrato.CentroId)
                    {
                        _avisos.Add(Textos[actual is not null && Cerrado(actual) ? "AsigCerrado" : "AsigNoEncontrada"]);
                        break;
                    }
                    if (!rechazar && actual.CupoTrabajadores != contrato.CupoTrabajadores)
                    {
                        _avisos.Add(Textos["AsigCambioMaximo"]);
                        break;
                    }

                    var resultado = await Mediator.Send(new DecidirAsignacionTrabajadorCommand(
                        contrato.Id, fila.AsignacionId, decision, SuperarCupo: origen == Dialogo.Exceso));
                    if (resultado.EsFallido)
                    {
                        var error = resultado.Error;
                        _denegado = error.Equals(AutorizacionInboundErrores.SinCapacidad) ||
                            error.Equals(DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro);
                        exceso = error.Equals(DecisionAsignacionTrabajadorErrores.SuperaCupo);
                        var mensaje = Mensaje(error);
                        inciertas |= mensaje is null;
                        if (!_denegado)
                            _avisos.Add(Textos["AsigIncidencia", Nombre(fila), mensaje ?? Textos["AsigIncierta"].Value]);
                        if (_denegado || exceso) break;
                    }
                    else if (resultado.Valor == ResultadoDecisionAsignacionTrabajador.SinCambios)
                    {
                        _avisos.Add(Textos[rechazar ? "AsigYaRechazada" : "AsigYaConfirmada", Nombre(fila)]);
                    }
                    else
                    {
                        exitos++;
                        if (total == 1)
                            _avisos.Add(Textos[rechazar ? "AsigHechoRechazo" : "AsigHechoConfirmar", Nombre(fila)]);
                    }
                }
                catch (Exception)
                {
                    inciertas = true;
                    _avisos.Add(Textos["AsigIncidencia", Nombre(fila), Textos["AsigIncierta"].Value]);
                }
            }

            if (total > 1)
                _avisos.Insert(0, Textos[inciertas ? "AsigBalanceIncierto" : "AsigBalance", exitos, total]);

            Cerrar();
            Filtrar(null);
            await Actualizar.InvokeAsync(contrato.Id);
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

    private string? Mensaje(Error error)
    {
        if (error.Equals(DecisionAsignacionTrabajadorErrores.Retirada)) return Textos["AsigRetirada"];
        if (error.Equals(DecisionAsignacionTrabajadorErrores.YaRechazada)) return Textos["AsigRechazoPrevio"];
        if (error.Equals(DecisionAsignacionTrabajadorErrores.NoEncontrada)) return Textos["AsigNoEncontrada"];
        if (error.Equals(DecisionAsignacionTrabajadorErrores.SuperaCupo)) return Textos["AsigExceso"];
        if (_denegado) return Textos["AsigSoloLectura"];
        return null;
    }
}
