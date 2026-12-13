using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

public partial class HistorialCumplimientoContrato : IDisposable
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Parameter, EditorRequired] public ContratoAccesoDto Contrato { get; set; } = default!;
    [Parameter] public SerieDeLecturas Serie { get; set; } = new();
    [Parameter] public IReadOnlyDictionary<Guid, string>? NombresPorParticipacion { get; set; }
    [Parameter] public IReadOnlyList<AsignacionContratoAccesoDto>? Asignaciones { get; set; }
    [Parameter] public Guid? ParticipacionInicial { get; set; }
    [Parameter] public EventCallback<Guid> AlElegirParticipacion { get; set; }

    private const string Otro = "otro";
    private readonly List<(Guid Id, string Nombre)> _opciones = [];
    private Guid? _contratoId;
    private int _revisionContrato;
    private int _revisionConsulta;
    private RequisitosNoAplicaContratoDto? _tipos;
    private bool _accesoSolicitado;
    private bool _permitido;
    private bool _errorAcceso;
    private bool _cargando;
    private bool _consultando;
    private bool _consultado;
    private bool _error;
    private string _participacion = string.Empty;
    private string _sujeto = string.Empty;
    private string _tipo = string.Empty;
    private string _otroTrabajador = string.Empty;
    private string _otroTipo = string.Empty;
    private DateOnly? _fecha = DiaDeNegocio.Hoy();
    private bool _fechaNoValida;
    private CumplimientoInboundAFechaDto? _resultado;
    private VigenciaConsulta? _vigenciaConsulta;

    private readonly record struct VigenciaConsulta(
        DateOnly? FechaFin, EstadoContratoAcceso Estado, DateOnly? FechaCierreReal, EstadoParticipacionContrato EstadoParticipacion);

    private VigenciaConsulta VigenciaDe(Guid participacionId) =>
        new(Contrato.FechaFin, Contrato.Estado, Contrato.FechaCierreReal, Contrato.Participaciones.First(p => p.Id == participacionId).Estado);

    // Las listas actuales ayudan a elegir, pero no delimitan los sujetos ni los tipos de un día cerrado.
    private IEnumerable<AsignacionContratoAccesoDto> Trabajadores =>
        (Asignaciones ?? []).DistinctBy(a => a.TrabajadorId).OrderBy(a => a.Apellidos).ThenBy(a => a.Nombre);
    private IEnumerable<(Guid TipoDocumentoId, string TipoDocumentoNombre)> TiposDelSujeto
    {
        get
        {
            if (_tipos is null) return [];
            var entidad = _sujeto.Length == 0 ? EntidadRequisito.Empresa : EntidadRequisito.Trabajador;
            var requisitos = _tipos.Requisitos.Where(r => r.Entidad == entidad)
                .Select(r => (r.TipoDocumentoId, r.TipoDocumentoNombre));
            var inclusiones = _tipos.Inclusiones.Where(i => i.Entidad == entidad)
                .Select(i => (i.TipoDocumentoId, i.TipoDocumentoNombre));
            return requisitos.UnionBy(inclusiones, t => t.TipoDocumentoId).OrderBy(t => t.TipoDocumentoNombre);
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_contratoId != Contrato.Id)
        {
            _contratoId = Contrato.Id;
            _revisionContrato++;
            _accesoSolicitado = _permitido = _errorAcceso = _cargando = false;
            _tipos = null;
            _participacion = ParticipacionInicial?.ToString() ?? string.Empty;
            _sujeto = _tipo = _otroTrabajador = _otroTipo = string.Empty;
            _fecha = DiaDeNegocio.Hoy();
            _fechaNoValida = false;
            Limpiar();
        }

        _opciones.Clear();
        var hoy = DiaDeNegocio.Hoy();
        foreach (var (fila, indice) in Contrato.Participaciones.Select((p, i) => (p, i)))
        {
            if (fila.Estado is not (EstadoParticipacionContrato.Activa or EstadoParticipacionContrato.Retirada)) continue;
            var nombre = NombresPorParticipacion?.GetValueOrDefault(fila.Id) ?? Textos["EmpresaNoDisponible"].Value;
            var estado = fila.Estado switch
            {
                EstadoParticipacionContrato.Retirada => "HistorialRetirada",
                _ when fila.FechaAlta > hoy => "HistorialFutura",
                _ => "HistorialActiva",
            };
            _opciones.Add((fila.Id, Textos[estado, indice + 1, nombre, ContratoAccesoUi.Fecha(fila.FechaAlta)].Value));
        }
        if (Identificador(_participacion) is not { } id || !_opciones.Any(p => p.Id == id))
        {
            _participacion = _opciones.Count == 0 ? string.Empty : _opciones[0].Id.ToString();
            Limpiar();
        }
        else if (_vigenciaConsulta is { } vigencia && vigencia != VigenciaDe(id))
        {
            Limpiar();
        }

        if (_opciones.Count == 0 || _accesoSolicitado) return;
        _accesoSolicitado = true;
        var revision = _revisionContrato;
        try
        {
            using var turno = await Serie.TomarAsync(CancellationToken.None);
            if (revision != _revisionContrato) return;
            var permitido = await Mediator.Send(new PuedeConsultarHistorialContratoQuery(Contrato.Id));
            if (revision == _revisionContrato) _permitido = permitido;
        }
        catch (Exception)
        {
            if (revision == _revisionContrato) _errorAcceso = true;
        }
    }

    private async Task CargarTiposAsync()
    {
        if (!_permitido || _cargando) return;
        var revision = _revisionContrato;
        _cargando = true;
        try
        {
            using var turno = await Serie.TomarAsync(CancellationToken.None);
            if (revision != _revisionContrato) return;
            var tipos = await Mediator.Send(new ObtenerRequisitosNoAplicaContratoQuery(Contrato.Id));
            if (revision != _revisionContrato) return;
            _tipos = tipos;
            _error = _tipos is null;
        }
        catch (Exception)
        {
            if (revision == _revisionContrato) _error = true;
        }
        finally
        {
            if (revision == _revisionContrato) _cargando = false;
        }
    }

    private async Task CambiarParticipacionAsync(string valor)
    {
        _participacion = valor;
        Limpiar();
        if (Identificador(valor) is { } id && _opciones.Any(p => p.Id == id))
            await AlElegirParticipacion.InvokeAsync(id);
    }

    private void CambiarSujeto(string valor)
    {
        _sujeto = valor;
        _tipo = string.Empty;
        Limpiar();
    }

    private void Limpiar()
    {
        // Volver a la misma fecha no recupera la consulta que se abandonó.
        _revisionConsulta++;
        _vigenciaConsulta = null;
        _consultando = false;
        _resultado = null;
        _consultado = false;
        _error = false;
    }

    private bool FechaFutura => _fecha > DiaDeNegocio.Hoy();
    private static Guid? Identificador(string texto) => Guid.TryParse(texto, out var id) && id != Guid.Empty ? id : null;
    private bool IdentificadorInvalido =>
        (_sujeto == Otro && _otroTrabajador.Length > 0 && Identificador(_otroTrabajador) is null)
        || (_tipo == Otro && _otroTipo.Length > 0 && Identificador(_otroTipo) is null);

    private ObtenerCumplimientoInboundAFechaQuery? Peticion()
    {
        var trabajador = Identificador(_sujeto == Otro ? _otroTrabajador : _sujeto);
        if (!_permitido || _fechaNoValida || _fecha is not { } fecha || FechaFutura
            || (_sujeto.Length > 0 && trabajador is null)
            || Identificador(_participacion) is not { } participacion || !_opciones.Any(p => p.Id == participacion)
            || Identificador(_tipo == Otro ? _otroTipo : _tipo) is not { } tipo)
            return null;

        return new(Contrato.Id, participacion, trabajador, tipo, fecha);
    }

    private async Task ConsultarAsync()
    {
        if (_consultando || Peticion() is not { } peticion) return;
        Limpiar();
        _vigenciaConsulta = VigenciaDe(peticion.ParticipacionId);
        var revision = _revisionConsulta;
        _consultando = true;
        try
        {
            using var turno = await Serie.TomarAsync(CancellationToken.None);
            if (revision != _revisionConsulta) return;
            var resultado = await Mediator.Send(peticion);
            if (revision != _revisionConsulta || peticion != Peticion()) return;
            _resultado = resultado;
            _consultado = true;
        }
        catch (Exception)
        {
            if (revision == _revisionConsulta) _error = peticion == Peticion();
        }
        finally
        {
            if (revision == _revisionConsulta) _consultando = false;
        }
    }

    public void Dispose()
    {
        _revisionContrato++;
        _revisionConsulta++;
        GC.SuppressFinalize(this);
    }

    private static string ClaveEstado(EstadoAptitudInbound estado) => estado switch
    {
        EstadoAptitudInbound.Apto => "HistorialApto",
        EstadoAptitudInbound.EnTolerancia => "HistorialTolerancia",
        EstadoAptitudInbound.NoApto => "HistorialNoApto",
        _ => throw new ArgumentOutOfRangeException(nameof(estado)),
    };

    private static string? ClaveCausa(CausaNoAptitudInbound? causa) => causa switch
    {
        CausaNoAptitudInbound.SinDocumentoValidado => "HistorialSinDocumento",
        CausaNoAptitudInbound.Vencido => "HistorialVencido",
        CausaNoAptitudInbound.SinFechaDeVencimiento => "HistorialSinFecha",
        CausaNoAptitudInbound.NoAcreditado => "HistorialNoAcreditado",
        _ => null,
    };
}
