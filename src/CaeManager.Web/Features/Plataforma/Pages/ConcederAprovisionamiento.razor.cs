using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Commands.ConcederPrivilegio;
using CaeManager.Application.Plataforma.Commands.RevocarConcesionPrivilegio;
using CaeManager.Application.Plataforma.Queries.ObtenerGestionAprovisionamiento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Plataforma.Pages;

public partial class ConcederAprovisionamiento : IDisposable
{
    [SupplyParameterFromQuery(Name = "acto")] private string? Acto { get; set; }
    private ActoDeConcesion? _acto;
    private string Titulo => Textos[_acto?.Gestion ?? "GestionErrorCarga"];
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ILogger<ConcederAprovisionamiento> Logger { get; set; } = default!;

    private GestionAprovisionamientoDto? _datos;
    private ConcederPrivilegioCommand? _alta;
    private AprovisionamientoRevocableDto? _baja;
    private bool _ocupado;
    private bool _revisionDescartada;
    private string? _error;
    private string? _aviso;
    private string _cuenta = "";
    private string _organizacion = "";
    private string _dias = "";
    private string _motivo = "";

    private ConcederPrivilegioCommand? Propuesta(OpcionesConcesionDto? opciones)
    {
        if (_acto is null || opciones is null || !Guid.TryParse(_cuenta, out var cuenta)
            || !opciones.Cuentas.Any(c => c.Id == cuenta)
            || !Guid.TryParse(_organizacion, out var objetivo)
            || !opciones.Organizaciones.Any(o => o.Id == objetivo)
            || !int.TryParse(_dias, out var dias) || dias is < 1 or > ConcesionPrivilegio.MaximoDiasDeVigencia
            || string.IsNullOrWhiteSpace(_motivo) || _motivo.Length > ConcesionPrivilegio.LongitudMaximaMotivo)
            return null;

        return new(cuenta, objetivo, dias, _motivo.Trim(), _acto.Capacidad);
    }

    private static (string Cuenta, string Organizacion) NombresDeLaConcesion(
        OpcionesConcesionDto opciones, ConcederPrivilegioCommand alta) =>
        (opciones.Cuentas.Single(c => c.Id == alta.UsuarioPlataformaBeneficiarioId).Nombre,
         opciones.Organizaciones.Single(o => o.Id == alta.TenantObjetivoId).Nombre);

    private string Descripcion(AprovisionamientoRevocableDto fila)
    {
        var cuenta = fila.NombreBeneficiario
            ?? (fila.EsPropia ? Textos["GestionPropia"].Value : Textos["GestionCuentaNoDisponible"].Value);
        var objetivo = fila.Organizaciones ?? Textos["GestionOculto"].Value;
        return Textos["GestionDetalle", cuenta, objetivo, fila.DesdeUtc.EnHoraPeninsular(),
            fila.HastaUtc is { } fin ? Textos["GestionFin", fin.EnHoraPeninsular()].Value : Textos["GestionSinFin"].Value,
            fila.ConcesionId];
    }

    protected override Task OnInitializedAsync()
    {
        _acto = ActoDeConcesion.Para(Acto);
        return CargarAsync();
    }

    protected override void OnParametersSet()
    {
        if (_acto != ActoDeConcesion.Para(Acto))
            DescartarRevision();
    }

    public void Dispose() => DescartarRevision();

    private async Task CargarAsync()
    {
        if (_acto is null) return;
        _ocupado = true;
        _error = null;
        _datos = null;
        try
        {
            _datos = await Mediator.Send(new ObtenerGestionAprovisionamientoQuery { Capacidad = _acto.Capacidad });
        }
        catch (Exception ex)
        {
            Logger.LogError("No se pudieron consultar las concesiones de aprovisionamiento. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _error = Textos["GestionErrorCarga"];
        }
        finally
        {
            _ocupado = false;
        }
    }

    private void Revisar(AprovisionamientoRevocableDto? baja = null)
    {
        if (_ocupado || _alta is not null || _baja is not null) return;
        _revisionDescartada = false;
        _error = _aviso = null;
        _baja = baja;
        _alta = baja is null ? Propuesta(_datos?.Opciones) : null;
    }

    private void Cancelar()
    {
        if (_ocupado) return;
        _alta = null;
        _baja = null;
    }

    private void DescartarRevision()
    {
        _revisionDescartada = true;
        Cancelar();
    }

    private async Task ConfirmarAsync()
    {
        if (_ocupado || _acto is null || _acto != ActoDeConcesion.Para(Acto) || (_alta is null && _baja is null)) return;
        _ocupado = true;
        try
        {
            // El circuito puede seguir abierto tras perder la autoridad o vencer la concesión.
            var consulta = new ObtenerGestionAprovisionamientoQuery { Capacidad = _acto.Capacidad };
            var actuales = await Mediator.Send(consulta);
            // Si la página se cerró o cambió de acto durante la consulta, incluso de ida
            // y vuelta, ya no queda una confirmación vinculada a esta revisión.
            if (_revisionDescartada) return;
            if (_alta is { } alta && alta == Propuesta(actuales?.Opciones)
                && _datos?.Opciones is { } vistas && actuales?.Opciones is { } nuevas
                && NombresDeLaConcesion(vistas, alta) == NombresDeLaConcesion(nuevas, alta))
            {
                var resultado = await Mediator.Send(alta);
                if (resultado.EsExitoso)
                    _aviso = Textos[_acto.EsSoporte ? "SoporteConcesion" : "GestionConcedida", resultado.Valor];
                else
                    _error = MensajeError(resultado);
            }
            else if (_alta is { } propuesta && actuales?.Opciones is { } opciones
                && !opciones.Cuentas.Any(c => c.Id == propuesta.UsuarioPlataformaBeneficiarioId))
                _error = Textos["GestionCuentaNoApta"];
            else if (_baja is { } baja && actuales?.Revocables.Any(c => c.ConcesionId == baja.ConcesionId) == true)
            {
                var resultado = await Mediator.Send(new RevocarConcesionPrivilegioCommand(baja.ConcesionId));
                if (resultado.EsExitoso)
                    _aviso = Textos["GestionRevocada"];
                else
                    _error = MensajeError(resultado);
            }
            else
                _error = Textos["GestionDenegada"];

            _datos = await Mediator.Send(consulta);
        }
        catch (Exception ex)
        {
            Logger.LogError("No se pudo completar la gestión de aprovisionamiento. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _datos = null;
            _error = Textos["GestionComprobar"];
        }
        finally
        {
            _alta = null;
            _baja = null;
            _cuenta = _organizacion = _dias = _motivo = "";
            _ocupado = false;
        }
    }

    private string MensajeError(Result resultado) => resultado.Error.Codigo switch
    {
        "ConcesionPrivilegio.SinDobleFactor" => Textos["GestionDobleFactor"].Value,
        "ConcesionPrivilegio.CuentaNoApta" => Textos["GestionCuentaNoApta"].Value,
        _ => Textos["GestionDenegada"].Value
    };
}
