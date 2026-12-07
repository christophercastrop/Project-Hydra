using CaeManager.Application.Common;
using CaeManager.Application.ApiKeys.Commands.GenerarClaveApi;
using CaeManager.Application.ApiKeys.Commands.RevocarClaveApi;
using CaeManager.Application.ApiKeys.Queries.ObtenerClavesApi;
using CaeManager.Application.Tenants.Queries.ObtenerDelegaciones;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using CaeManager.Web.Features.ApiKeys.Recursos;
using System.Globalization;

namespace CaeManager.Web.Features.ApiKeys.Pages;

public partial class ClavesApi : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase, IDisposable
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ILogger<ClavesApi> Logger { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosClavesApi> Textos { get; set; } = default!;
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;
    private IReadOnlyList<DelegacionDto> _delegacionesSoporte = [];
    private bool _cargandoDelegaciones = true;
    private Guid? _delegacionSeleccionadaId;
    private IReadOnlyList<ClaveApiDto> _claves = [];
    private bool _cargandoClaves;
    private int _versionCarga;
    private int _generacionContexto;
    private bool _mostrarFormularioGenerar;
    private string _nombreNuevaClave = string.Empty;
    private string _motivoNuevaClave = string.Empty;
    private string _caducidadNuevaClave = string.Empty;
    private bool _generando;
    private string? _errorGenerar;
    private bool _caducidadNoValida;
    private string? _claveGenerada;
    private ClaveApiDto? _claveARevocar;
    private bool _revocando;
    private Guid? _procesandoId;

    private string MensajeRevocacion => _claveARevocar is null ? string.Empty : $"Se revocará la clave «{_claveARevocar.NombreDescriptivo}». No se puede deshacer; para volver a usar una integración habrá que generar una clave nueva.";

    protected override async Task OnInitializedAsync()
    {
        try { _delegacionesSoporte = (await Mediator.Send(new ObtenerDelegacionesQuery(), _ciclo.Token)).Where(d => d.EsSoporte && d.SomosLaConsultora).ToList(); }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested) { }
        catch (Exception ex) { Logger.LogError("Error al cargar las delegaciones de soporte disponibles. {Diagnostico}", DiagnosticoExcepcion.Describir(ex)); ToastService.Mostrar("No pudimos cargar las organizaciones disponibles.", TonoToast.Error); }
        finally { if (!_desechado) _cargandoDelegaciones = false; }
    }

    private async Task OnDelegacionSeleccionadaAsync(string valor)
    {
        ReiniciarContexto();
        _delegacionSeleccionadaId = Guid.TryParse(valor, out var id) ? id : null;
        await CargarClavesAsync();
    }

    private void ReiniciarContexto()
    {
        _generacionContexto++; _versionCarga++; _claves = []; _idEnfocado = null; _cargandoClaves = false; _mostrarFormularioGenerar = false; _nombreNuevaClave = string.Empty; _motivoNuevaClave = string.Empty; _caducidadNuevaClave = string.Empty; _caducidadNoValida = false; _generando = false; _errorGenerar = null; _claveGenerada = null; _claveARevocar = null; _revocando = false; _procesandoId = null;
    }

    private bool EsContextoVigente(int generacionContexto, Guid delegacionId) => !_desechado && _generacionContexto == generacionContexto && _delegacionSeleccionadaId == delegacionId;
    private bool HayCambiosGeneracion => !_generando && (!string.IsNullOrWhiteSpace(_nombreNuevaClave)
        || !string.IsNullOrWhiteSpace(_motivoNuevaClave) || !string.IsNullOrWhiteSpace(_caducidadNuevaClave));
    // Mismo corte que ClaveApi.EstaVigente: la clave deja de valer en el instante de su caducidad.
    private static bool EstaVigente(ClaveApiDto clave) => clave.EstaActiva && !clave.Cortada && DateTime.UtcNow < clave.CaducaEnUtc;
    private string TextoEstado(ClaveApiDto clave) =>
        !clave.EstaActiva ? "Revocada" : clave.Cortada ? Textos["Cortada"].Value : EstaVigente(clave) ? "Activa" : Textos["Caducada"].Value;
    // Último día de negocio en que la clave vale: el anterior al instante de caducidad, que para las
    // emitidas desde esta página es el inicio del día siguiente al elegido en hora peninsular.
    private static string UltimoDiaValido(ClaveApiDto clave) =>
        DiaDeNegocio.De(clave.CaducaEnUtc.AddTicks(-1)).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    private string NombreOrganizacion(Guid delegacionId) => _delegacionesSoporte.FirstOrDefault(d => d.Id == delegacionId)?.ClienteNombre ?? "la organización original";

    private async Task CargarClavesAsync()
    {
        if (_delegacionSeleccionadaId is not { } delegacionId) return;
        var version = ++_versionCarga;
        _cargandoClaves = true;
        try
        {
            var claves = await Mediator.Send(new ObtenerClavesApiQuery(delegacionId), _ciclo.Token);
            if (_desechado || version != _versionCarga || _delegacionSeleccionadaId != delegacionId) return;
            _claves = claves;
            _idEnfocado = null;
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_desechado || version != _versionCarga || _delegacionSeleccionadaId != delegacionId) return;
            Logger.LogError("Error al cargar las claves API de la delegación {DelegacionId}. {Diagnostico}", delegacionId, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar("No pudimos cargar las claves de esta organización.", TonoToast.Error);
        }
        finally { if (!_desechado && version == _versionCarga && _delegacionSeleccionadaId == delegacionId) _cargandoClaves = false; }
    }

    private void AbrirGeneracion() { if (!_generando) { _errorGenerar = null; _mostrarFormularioGenerar = true; } }
    private void CambiarNombreNuevaClave(string valor) { _nombreNuevaClave = valor; _errorGenerar = null; }
    private void CambiarMotivoNuevaClave(string valor) { _motivoNuevaClave = valor; _errorGenerar = null; }
    private void CambiarCaducidadNuevaClave(string valor) { _caducidadNuevaClave = valor; _errorGenerar = null; }
    // «Cancelar» cierra como la X (D-05): con el nombre escrito pregunta antes de descartarlo; lo hace el ModalFormulario.
    // Al volver a ser una fecha entera (o quedar vacía), el aviso «no es una fecha» de un envío anterior ya no es cierto.
    private void CambiarCaducidadNoValida(bool noValida) { _caducidadNoValida = noValida; if (!noValida) _errorGenerar = null; }
    private void CerrarFormularioGenerar(bool visible) { if (!visible && !_generando) { _mostrarFormularioGenerar = false; _nombreNuevaClave = string.Empty; _motivoNuevaClave = string.Empty; _caducidadNuevaClave = string.Empty; _caducidadNoValida = false; _errorGenerar = null; } }
    private void CerrarClaveGenerada(bool visible) { if (!visible) _claveGenerada = null; }
    private void PedirRevocacion(ClaveApiDto clave) { if (!_revocando) _claveARevocar = clave; }
    private void CerrarRevocacion(bool visible) { if (!visible && !_revocando) _claveARevocar = null; }

    private async Task GenerarAsync()
    {
        if (_generando || _delegacionSeleccionadaId is not { } delegacionId) return;
        // Lo escrito en «Caducidad» que no es una fecha llega aquí como «»; emitir con eso sería emitir sin la caducidad
        // que la persona cree haber puesto.
        if (_caducidadNoValida) { _errorGenerar = Textos["CaducidadNoValida"]; return; }
        // La clave caduca al empezar el día siguiente al elegido: el 31/12/9999 no lo tiene (AddDays lanzaría), y emitirla
        // sin caducidad no es lo que se pidió. La fecha está bien escrita: el aviso es el del plazo máximo, no el de formato.
        var diaElegido = MascaraFecha.DesdeIso(_caducidadNuevaClave);
        if (diaElegido == DateOnly.MaxValue) { _errorGenerar = Textos["LimiteCaducidad"]; return; }
        var generacionContexto = _generacionContexto;
        var nombreOrganizacion = NombreOrganizacion(delegacionId);
        _generando = true; _errorGenerar = null;
        try
        {
            // La fecha elegida vale entera en hora peninsular: la clave caduca al empezar el día
            // siguiente en Madrid, expresado en UTC, que es lo que exige el validador.
            DateTime? caducidad = diaElegido is { } dia ? DiaDeNegocio.InicioEnUtc(dia.AddDays(1)) : null;
            var resultado = await Mediator.Send(new GenerarClaveApiCommand(delegacionId, _nombreNuevaClave, caducidad, _motivoNuevaClave));
            var fallido = resultado.EsFallido; var error = fallido ? resultado.Error.Mensaje : null;
            if (!EsContextoVigente(generacionContexto, delegacionId))
            {
                if (!_desechado && !fallido) ToastService.Mostrar($"Se generó una clave para «{nombreOrganizacion}», pero no se mostrará porque cambiaste de organización. Revócala y genera otra.", TonoToast.Advertencia);
                return;
            }
            if (fallido) { _errorGenerar = error; return; }
            _mostrarFormularioGenerar = false; _nombreNuevaClave = string.Empty; _claveGenerada = resultado.Valor.ClaveEnClaro;
            await CargarClavesAsync();
        }
        catch (ValidationException ex) { if (EsContextoVigente(generacionContexto, delegacionId)) _errorGenerar = string.Join(" ", ex.Errors.Select(e => e.ErrorMessage)); }
        finally { if (EsContextoVigente(generacionContexto, delegacionId)) _generando = false; }
    }

    private async Task RevocarAsync()
    {
        if (_revocando || _claveARevocar is not { } clave || _delegacionSeleccionadaId is not { } delegacionId) return;
        var generacionContexto = _generacionContexto;
        var nombreOrganizacion = NombreOrganizacion(delegacionId);
        _revocando = true; _procesandoId = clave.Id;
        try
        {
            var resultado = await Mediator.Send(new RevocarClaveApiCommand(delegacionId, clave.Id));
            var fallido = resultado.EsFallido; var error = fallido ? resultado.Error.Mensaje : null;
            if (!EsContextoVigente(generacionContexto, delegacionId))
            {
                if (!_desechado) ToastService.Mostrar(fallido ? $"No se pudo revocar la clave en «{nombreOrganizacion}»: {error}" : $"Clave revocada en «{nombreOrganizacion}», pero no se actualizó la pantalla porque cambiaste de organización.", fallido ? TonoToast.Error : TonoToast.Advertencia);
                return;
            }
            if (fallido) { ToastService.Mostrar(error!, TonoToast.Error); return; }
            ToastService.Mostrar("Clave revocada.", TonoToast.Exito); _claveARevocar = null;
            await CargarClavesAsync();
        }
        catch (Exception ex) { if (EsContextoVigente(generacionContexto, delegacionId)) { Logger.LogError("Error al revocar la clave API {ClaveApiId}. {Diagnostico}", clave.Id, DiagnosticoExcepcion.Describir(ex)); ToastService.Mostrar("No pudimos revocar la clave. Vuelve a cargar la lista para ver en qué estado quedó.", TonoToast.Error); } }
        finally { if (EsContextoVigente(generacionContexto, delegacionId)) { _revocando = false; _procesandoId = null; } }
    }

    public void Dispose() { _desechado = true; _claveGenerada = null; _nombreNuevaClave = null!; _claveARevocar = null; _ciclo.Cancel(); _ciclo.Dispose(); }

    // ---- Atajos de lista j/k (I-13 de AUDITORIA-USUARIO-AVANZADO-POST-GEN2) ----

    /// <summary>Fila enfocada por teclado; cambiar de organización o recargar las claves la descarta.</summary>
    private Guid? _idEnfocado;

    private string ClaseFila(Guid id) => _idEnfocado == id ? "fila-enfocada" : string.Empty;

    /// <summary>
    /// Solo "j"/"k": recorren las claves emitidas. Aquí NO hay "Enter" ni "x",
    /// y es deliberado — una clave no tiene ficha que abrir y su única acción
    /// de fila es revocarla, que es destructiva. Atar "Enter" a una revocación
    /// sería justo lo contrario de lo que la tecla significa en el resto del
    /// producto; el gesto que falte, si falta, es decisión de producto.
    /// </summary>
    private Task ManejarAtajoAsync(string tecla)
    {
        var visibles = _claves;
        if (visibles.Count == 0 || (tecla != "j" && tecla != "k")) return Task.CompletedTask;

        var indice = -1;
        if (_idEnfocado is not null)
            for (var i = 0; i < visibles.Count; i++)
                if (visibles[i].Id == _idEnfocado) indice = i;

        _idEnfocado = tecla == "j"
            ? visibles[Math.Min(indice + 1, visibles.Count - 1)].Id
            : visibles[indice <= 0 ? 0 : indice - 1].Id;

        StateHasChanged();
        return Task.CompletedTask;
    }
}
