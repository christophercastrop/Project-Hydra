using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Queries.ObtenerIdentidadPlataforma;
using CaeManager.Application.Tenants.Commands.MarcarParticipanteTec;
using CaeManager.Application.Tenants.Queries.ObtenerTenantObjetivoSesion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.Plataforma.Pages;

public partial class AcreditarTenantTec
{
    private enum Estado { Cargando, ErrorCarga, SinSesion, Impersonacion, TenantNoResuelto, Disponible, Acreditada }

    [Inject] private IMediator Mediator { get; set; } = default!;

    private Estado _estado = Estado.Cargando;
    private string _nombreTenant = string.Empty;
    private string _cif = string.Empty;
    private bool _confirmado;
    private bool _enviando;
    private string? _errorCif;
    private string? _error;

    protected override Task OnInitializedAsync() => CargarAsync();

    // Solo presentación, como en AltaTenantTce. El comando comprueba la autoridad y resuelve el Tenant activo.
    private async Task CargarAsync()
    {
        _estado = Estado.Cargando;
        try
        {
            var identidad = await Mediator.Send(new ObtenerIdentidadPlataformaQuery());
            if (identidad?.UsuarioSimuladoId is not null)
            {
                _estado = Estado.Impersonacion;
                return;
            }
            if (identidad?.CapacidadActiva != CapacidadPrivilegio.Aprovisionamiento)
            {
                _estado = Estado.SinSesion;
                return;
            }

            var tenant = await Mediator.Send(new ObtenerTenantObjetivoSesionQuery());
            _nombreTenant = tenant?.Nombre ?? string.Empty;
            _estado = tenant is null ? Estado.TenantNoResuelto : Estado.Disponible;
        }
        catch
        {
            _estado = Estado.ErrorCarga;
        }
    }

    private void CambiarCif(string valor)
    {
        _cif = valor;
        _confirmado = false;
        _errorCif = null;
        _error = null;
    }

    private void CambiarConfirmacion(ChangeEventArgs cambio) => _confirmado = cambio.Value is true;

    private async Task AcreditarAsync()
    {
        if (_estado != Estado.Disponible || _enviando || !_confirmado)
            return;

        if (!CifPropietarioTenant.EsValido(_cif))
        {
            _errorCif = Textos["ErrorCifNoValido"];
            return;
        }

        _enviando = true;
        _error = null;
        try
        {
            var resultado = await Mediator.Send(new MarcarTenantComoParticipanteTecCommand(_cif.Trim()));
            if (resultado.EsExitoso)
            {
                _cif = string.Empty;
                _estado = Estado.Acreditada;
            }
            else
            {
                _error = Textos[ClavesDeError.GetValueOrDefault(resultado.Error.Codigo, "ErrorInesperado")];
            }
        }
        catch
        {
            _error = Textos["ErrorInesperado"];
        }
        finally
        {
            _enviando = false;
            _confirmado = false;
        }
    }

    private static readonly Dictionary<string, string> ClavesDeError = new()
    {
        [GuardaPestanaObsoletaBehavior<MarcarTenantComoParticipanteTecCommand, Result>.CodigoError] = "ErrorSeleccionObsoleta",
        ["Autorizacion.SoloLectura"] = "ErrorSesionNoVigente",
        ["Autorizacion.SesionPrivilegiadaSoloLectura"] = "ErrorSesionNoVigente",
        ["Autorizacion.AprovisionamientoFueraDelTenantObjetivo"] = "ErrorSesionNoVigente",
        ["Autorizacion.ComandoFueraDelRestablecimiento"] = "ErrorSesionNoVigente",
        ["Autorizacion.ComandoFueraDeLaRevocacion"] = "ErrorSesionNoVigente",
        ["Autorizacion.ComandoFueraDeLaConcesionAdministrador"] = "ErrorSesionNoVigente",
        ["Autorizacion.ComandoFueraDelAjusteSegundoFactor"] = "ErrorSesionNoVigente",
        ["Autorizacion.BreakGlassSinCaminoDeEscritura"] = "ErrorSesionNoVigente",
        ["Autorizacion.OperacionQueYaNoAutoriza"] = "ErrorSesionNoVigente",
        ["Autorizacion.ComandoFueraDelPapelInbound"] = "ErrorSesionNoVigente",
        ["Tenant.Suspendido"] = "ErrorOrganizacionSinCambios",
        ["Comercial.SoloLectura"] = "ErrorOrganizacionSinCambios",
        ["Comercial.Suspendido"] = "ErrorOrganizacionSinCambios",
        [ErroresMarcarParticipanteTec.NoAutorizado.Codigo] = "ErrorNoAutorizado",
        [ErroresMarcarParticipanteTec.CifNoValido.Codigo] = "ErrorCifNoValido",
        [ErroresMarcarParticipanteTec.CifNoCoincideConEmpresaPropia.Codigo] = "ErrorCifNoCoincideConEmpresaPropia",
        [ErroresMarcarParticipanteTec.CifYaDeclarado.Codigo] = "ErrorCifYaDeclarado",
        [ErroresMarcarParticipanteTec.CifYaDeclaradoEnLaOrganizacion.Codigo] = "ErrorCifYaDeclaradoEnLaOrganizacion",
    };
}
