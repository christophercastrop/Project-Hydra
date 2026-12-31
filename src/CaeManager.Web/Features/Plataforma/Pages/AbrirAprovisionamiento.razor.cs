using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Queries.ObtenerConcesionesAprovisionamiento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;

namespace CaeManager.Web.Features.Plataforma.Pages;

public partial class AbrirAprovisionamiento
{
    [SupplyParameterFromQuery(Name = "acto")] private string? Acto { get; set; }
    private ActoDeConcesion? _acto;
    private string Titulo => Textos[_acto?.Apertura ?? "AperturaErrorCarga"];
    [SupplyParameterFromQuery(Name = "errorSoporte")] private string? ErrorSoporte { get; set; }
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private AntiforgeryStateProvider Antifalsificacion { get; set; } = default!;
    [Inject] private ILogger<AbrirAprovisionamiento> Logger { get; set; } = default!;

    private IReadOnlyList<ConcesionAprovisionamientoDto>? _concesiones;
    private AntiforgeryRequestToken? _token;
    private bool _cargando = true;
    private bool _errorCarga;
    private string _seleccion = string.Empty;
    private string _motivo = string.Empty;
    private string _horas = "1";

    private static int MaximoHoras => (int)SesionPrivilegiada.VentanaMaxima.TotalHours;
    private bool PuedeEnviar => !string.IsNullOrWhiteSpace(_motivo)
        && _motivo.Length <= SesionPrivilegiada.LongitudMaximaMotivo
        && int.TryParse(_horas, out var horas) && horas >= 1 && horas <= MaximoHoras;

    private static string Clave(ConcesionAprovisionamientoDto opcion) =>
        $"{opcion.ConcesionId:N}/{opcion.TenantObjetivoId:N}";

    private string Descripcion(ConcesionAprovisionamientoDto opcion)
    {
        var nombre = _acto?.EsSoporte == true
            ? $"{opcion.Organizacion} · {opcion.TenantObjetivoId} · {opcion.ConcesionId}"
            : opcion.Organizacion;
        return opcion.HastaUtc is { } fin ? Textos["AperturaOpcion", nombre, fin.EnHoraPeninsular()] : nombre;
    }

    private ConcesionAprovisionamientoDto[]? Vigentes =>
        _concesiones?.Where(c => c.HastaUtc is null || c.HastaUtc > DateTime.UtcNow).ToArray();

    private ConcesionAprovisionamientoDto? Elegida(ConcesionAprovisionamientoDto[] opciones) =>
        opciones.FirstOrDefault(c => Clave(c) == _seleccion);

    private string? MensajeApertura => ErrorSoporte switch
    {
        null or "" => null,
        "Autorizacion.SoloLectura" => Textos[_acto?.EsSoporte == true ? "AperturaError" : "AperturaRol"].Value,
        "SesionPrivilegiada.SinDobleFactor" => Textos["AperturaDobleFactor"].Value,
        "SesionPrivilegiada.TotpNoVerificado" => Textos["AperturaTotp"].Value,
        _ => Textos["AperturaError"].Value
    };

    protected override Task OnInitializedAsync()
    {
        _acto = ActoDeConcesion.Para(Acto);
        return CargarAsync();
    }

    private async Task CargarAsync()
    {
        if (_acto is null) return;
        _cargando = true;
        _errorCarga = false;
        try
        {
            _concesiones = await Mediator.Send(new ObtenerConcesionesAprovisionamientoQuery { Capacidad = _acto.Capacidad });
            if (_concesiones is { Count: > 0 })
                ActualizarToken();
        }
        catch (Exception ex)
        {
            Logger.LogError("No se pudo preparar la apertura de la sesión de aprovisionamiento. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _errorCarga = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private void ActualizarToken()
    {
        _token = Antifalsificacion.GetAntiforgeryToken();
        _errorCarga = _token is null;
    }

    private void Elegir(string clave)
    {
        _seleccion = clave;
        _motivo = string.Empty;
        _horas = "1";
        ActualizarToken();
    }

    private void CambiarMotivo(string valor) => _motivo = valor;
    private void CambiarHoras(string valor) => _horas = valor;
}
