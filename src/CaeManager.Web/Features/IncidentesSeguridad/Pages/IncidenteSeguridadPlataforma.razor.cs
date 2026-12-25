using CaeManager.Application.Seguridad.Incidentes.Aviso;
using CaeManager.Application.Seguridad.Incidentes.Aviso.Commands.ConfirmarYEnviarPrimerAviso;
using CaeManager.Application.Seguridad.Incidentes.Aviso.Commands.DecidirIncidenteSeguridad;
using CaeManager.Application.Seguridad.Incidentes.Aviso.Commands.EnviarNotificacionCompleta;
using CaeManager.Application.Seguridad.Incidentes.Aviso.Queries.ObtenerIncidenteSeguridad;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Web.Components.DesignSystem;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.IncidentesSeguridad.Pages;

/// <summary>Borrador editable de un aviso: la página lo rellena con el de la consulta y lo manda al comando.</summary>
public sealed class BorradorAvisoIncidente
{
    public string Naturaleza { get; set; } = "";
    public string DatosEInteresados { get; set; } = "";
    public string Consecuencias { get; set; } = "";
    public string Medidas { get; set; } = "";
    public string Contacto { get; set; } = "";

    public static BorradorAvisoIncidente Desde(ContenidoAvisoIncidente c) => new()
    {
        Naturaleza = c.Naturaleza,
        DatosEInteresados = c.DatosEInteresados,
        Consecuencias = c.Consecuencias,
        Medidas = c.Medidas,
        Contacto = c.Contacto,
    };

    public ContenidoAvisoIncidente AContenido() => new(Naturaleza, DatosEInteresados, Consecuencias, Medidas, Contacto);
}

/// <summary>Paso del aviso que la página ofrece con su único botón primario.</summary>
public enum PasoAviso
{
    Ninguno,
    PrimerAviso,
    NotificacionCompleta,
}

public partial class IncidenteSeguridadPlataforma : CaeManager.Web.Components.PaginaInteractiva
{
    [Parameter] public Guid IncidenteId { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    private VistaIncidenteSeguridad? _vista;
    private BorradorAvisoIncidente _primerAviso = new(), _completa = new();
    private bool _cargando = true, _procesando, _descartando, _borradoresCargados, _reintentandoPrimerAviso;
    private string? _error, _errorCarga, _errorMotivo, _errorDescarte;
    private string _motivo = "";
    private Timer? _reloj;
    private ElementReference _tituloPaso;
    private PasoAviso _pasoEnfocado = PasoAviso.Ninguno;

    protected override async Task OnInitializedAsync()
    {
        await CargarAsync();
        // La cuenta atrás se repinta cada minuto; el plazo lo fija ConfirmadoEnUtc, no este reloj.
        _reloj = new Timer(_ => _ = InvokeAsync(StateHasChanged), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public void Dispose() => _reloj?.Dispose();

    /// <summary>Al cambiar de un formulario a otro, el foco va al título del paso que queda a la vista.</summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var paso = PasoMostrado();
        if (paso == _pasoEnfocado)
            return;

        var anterior = _pasoEnfocado;
        _pasoEnfocado = paso;
        if (anterior == PasoAviso.Ninguno || paso == PasoAviso.Ninguno)
            return;

        try
        {
            await _tituloPaso.FocusAsync();
        }
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException or Microsoft.JSInterop.JSDisconnectedException or OperationCanceledException)
        {
        }
    }

    private static string Cuando(DateTime utc) => utc.EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm");

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = null;
        try
        {
            var resultado = await Mediator.Send(new ObtenerIncidenteSeguridadQuery(IncidenteId));
            if (resultado.EsFallido)
            {
                _vista = null;
                _errorCarga = resultado.Error.Mensaje;
                return;
            }

            // Los borradores salen de la consulta solo la primera vez que hay vista: recargar tras una acción
            // (evaluar, enviar, descartar) no puede borrar lo que el Actor de Plataforma TALVEG ya ha escrito.
            var primeraVista = !_borradoresCargados;
            _vista = resultado.Valor;
            if (primeraVista)
            {
                _primerAviso = BorradorAvisoIncidente.Desde(_vista.BorradorPrimerAviso);
                _completa = BorradorAvisoIncidente.Desde(_vista.BorradorNotificacionCompleta);
                _borradoresCargados = true;
            }
        }
        catch
        {
            _vista = null;
        }
        finally
        {
            _cargando = false;
        }
    }

    private string Restante(DateTime venceEnUtc, bool enviado)
    {
        if (enviado)
            return Textos["PlazoCumplido"];
        var quedan = venceEnUtc - DateTime.UtcNow;
        return quedan <= TimeSpan.Zero
            ? Textos["PlazoVencido"]
            : Textos["PlazoQuedan", (int)quedan.TotalHours, quedan.Minutes];
    }

    /// <summary>
    /// Todos los destinatarios de todos los Tenants afectados tienen esa plantilla Enviada. Es también lo que
    /// da el plazo por cumplido: con un solo Tenant afectado avisado, la cuenta atrás de los demás sigue, y un
    /// Tenant afectado sin destinatario no ha recibido nada, así que tampoco lo da por cumplido.
    /// </summary>
    private bool TodoEnviado(PlantillaAvisoIncidenteSeguridad plantilla)
    {
        if (_vista is null || _vista.Tenants.Any(t => !t.Destinatarios.Any()))
            return false;
        var esperados = DestinatariosActuales();
        if (esperados.Count == 0)
            return false;
        var enviados = _vista.Incidente.Envios
            .Where(e => e.Plantilla == plantilla && e.Estado == EstadoEnvioAvisoIncidenteSeguridad.Enviado)
            .Select(e => ClaveDestinatario(e.TenantAfectadoId, e.DestinatarioCorreo))
            .ToHashSet();
        return esperados.All(enviados.Contains);
    }

    private static (Guid TenantId, string Correo) ClaveDestinatario(Guid tenantId, string correo) =>
        (tenantId, correo.Trim().ToLowerInvariant());

    private HashSet<(Guid TenantId, string Correo)> DestinatariosActuales() =>
        _vista?.Tenants.SelectMany(t => t.Destinatarios.Select(d => ClaveDestinatario(t.TenantId, d.Correo))).ToHashSet() ?? [];

    /// <summary>Repinta la página al editar un apartado: de él dependen los pendientes y el botón de enviar.</summary>
    private static void AlCambiarBorrador() { }

    private List<string> Pendientes()
    {
        var pendientes = new List<string>();
        if (string.IsNullOrWhiteSpace(_completa.Naturaleza)) pendientes.Add(Textos["ApartadoNaturaleza"]);
        if (string.IsNullOrWhiteSpace(_completa.DatosEInteresados)) pendientes.Add(Textos["ApartadoDatosEInteresados"]);
        if (string.IsNullOrWhiteSpace(_completa.Consecuencias)) pendientes.Add(Textos["ApartadoConsecuencias"]);
        if (string.IsNullOrWhiteSpace(_completa.Medidas)) pendientes.Add(Textos["ApartadoMedidas"]);
        if (string.IsNullOrWhiteSpace(_completa.Contacto)) pendientes.Add(Textos["ApartadoContacto"]);
        return pendientes;
    }

    private string NombreEstado(EstadoIncidenteSeguridad estado) => estado switch
    {
        EstadoIncidenteSeguridad.Sospechado => Textos["EstadoSospechado"],
        EstadoIncidenteSeguridad.EnEvaluacion => Textos["EstadoEnEvaluacion"],
        EstadoIncidenteSeguridad.Confirmado => Textos["EstadoConfirmado"],
        _ => Textos["EstadoDescartado"],
    };

    private string NombrePlantilla(PlantillaAvisoIncidenteSeguridad plantilla) =>
        plantilla == PlantillaAvisoIncidenteSeguridad.PrimerAviso ? Textos["PlantillaPrimerAviso"] : Textos["PlantillaNotificacionCompleta"];

    private string DescripcionEnvio(EstadoEnvioAvisoIncidenteSeguridad estado, string plantilla, string nombre, string correo, string quien) =>
        estado switch
        {
            EstadoEnvioAvisoIncidenteSeguridad.Enviado => Textos["EnvioEnviado", plantilla, nombre, correo, quien],
            EstadoEnvioAvisoIncidenteSeguridad.Fallido => Textos["EnvioFallido", plantilla, nombre, correo, quien],
            _ => Textos["EnvioEnviando", plantilla, nombre, correo, quien],
        };

    /// <summary>Sin actor, la transición la hizo la detección automática (el alta del incidente como Sospechado).</summary>
    private string QuienDecidio(Guid? actorUsuarioId) =>
        actorUsuarioId is null ? Textos["PorDeteccionAutomatica"]
        : actorUsuarioId == _vista?.ActorUsuarioId ? Textos["PorTi"]
        : Textos["PorOtroActor"];

    private bool HayIntento(PlantillaAvisoIncidenteSeguridad plantilla) =>
        _vista?.Incidente.Envios.Any(e => e.Plantilla == plantilla) == true;

    /// <summary>
    /// El paso que la página ofrece ahora: el primer aviso mientras el incidente no esté confirmado o ningún
    /// destinatario tenga aún un intento; en cuanto lo haya, la notificación completa, aunque algún primer aviso
    /// haya fallado (un fallido no puede bloquear la completa de todos los Tenants afectados: su reintento queda
    /// como acción secundaria del mismo paso); con la completa enviada a todos (o descartado), ninguno.
    /// </summary>
    private PasoAviso PasoVigente()
    {
        if (_vista is null)
            return PasoAviso.Ninguno;
        return _vista.Incidente.Estado switch
        {
            EstadoIncidenteSeguridad.Sospechado or EstadoIncidenteSeguridad.EnEvaluacion => PasoAviso.PrimerAviso,
            EstadoIncidenteSeguridad.Confirmado when !HayIntento(PlantillaAvisoIncidenteSeguridad.PrimerAviso) => PasoAviso.PrimerAviso,
            EstadoIncidenteSeguridad.Confirmado when !TodoEnviado(PlantillaAvisoIncidenteSeguridad.NotificacionCompleta) => PasoAviso.NotificacionCompleta,
            _ => PasoAviso.Ninguno,
        };
    }

    /// <summary>En el paso de la completa, el primer aviso aún no ha salido a todos: se ofrece reintentarlo.</summary>
    private bool PrimerAvisoPendiente() =>
        _vista?.Incidente.Estado == EstadoIncidenteSeguridad.Confirmado
        && !TodoEnviado(PlantillaAvisoIncidenteSeguridad.PrimerAviso);

    /// <summary>
    /// El paso cuyo formulario está a la vista: el vigente o, si se ha pedido reintentar el primer aviso desde la
    /// notificación completa y sigue pendiente, el del primer aviso.
    /// </summary>
    private PasoAviso PasoMostrado()
    {
        var vigente = PasoVigente();
        return _reintentandoPrimerAviso && vigente == PasoAviso.NotificacionCompleta && PrimerAvisoPendiente()
            ? PasoAviso.PrimerAviso
            : vigente;
    }

    private static PlantillaAvisoIncidenteSeguridad PlantillaDe(PasoAviso paso) => paso == PasoAviso.PrimerAviso
        ? PlantillaAvisoIncidenteSeguridad.PrimerAviso
        : PlantillaAvisoIncidenteSeguridad.NotificacionCompleta;

    private void MostrarReintentoPrimerAviso() => _reintentandoPrimerAviso = true;

    private void VolverALaCompleta() => _reintentandoPrimerAviso = false;

    /// <summary>
    /// Algún destinatario actual tiene un intento de esa plantilla que no está Enviado. Ese envío se repite con
    /// el texto guardado en su primer intento, no con el del formulario.
    /// </summary>
    private bool HayIntentosSinSalir(PlantillaAvisoIncidenteSeguridad plantilla)
    {
        var actuales = DestinatariosActuales();
        return _vista?.Incidente.Envios.Any(e => e.Plantilla == plantilla && e.Estado != EstadoEnvioAvisoIncidenteSeguridad.Enviado
            && actuales.Contains(ClaveDestinatario(e.TenantAfectadoId, e.DestinatarioCorreo))) == true;
    }

    private string TextoEnviar(PasoAviso paso, EstadoIncidenteSeguridad estado) => paso switch
    {
        PasoAviso.PrimerAviso when estado == EstadoIncidenteSeguridad.Confirmado => Textos["BotonReintentarPrimerAviso"],
        PasoAviso.PrimerAviso => Textos["BotonConfirmarYEnviar"],
        _ => Textos["BotonEnviarCompleta"],
    };

    /// <summary>
    /// Envía el paso cuyo formulario está a la vista. Antes relee el incidente: si el paso ya no es el mismo, o
    /// ahora hay intentos sin salir que el formulario no anunciaba, no envía y lo explica.
    /// </summary>
    private async Task EnviarPasoMostradoAsync()
    {
        if (_procesando) return;
        _procesando = true;
        _error = null;
        try
        {
            var paso = PasoMostrado();
            var anunciados = HayIntentosSinSalir(PlantillaDe(paso));
            if (await RecargarAsync() is { } errorCarga)
            {
                _error = errorCarga;
                return;
            }

            if (_vista!.MotivoParaNoDecidir is not null)
                return;

            var releido = PasoMostrado();
            if (releido != paso || (!anunciados && HayIntentosSinSalir(PlantillaDe(releido))))
            {
                _error = Textos["IncidenteHaCambiado"];
                return;
            }

            await EnviarAsync(paso);
        }
        finally
        {
            _procesando = false;
        }
    }

    private async Task EnviarAsync(PasoAviso paso)
    {
        try
        {
            var resultado = paso == PasoAviso.PrimerAviso
                ? await Mediator.Send(new ConfirmarYEnviarPrimerAvisoCommand(IncidenteId, _primerAviso.AContenido()))
                : await Mediator.Send(new EnviarNotificacionCompletaCommand(IncidenteId, _completa.AContenido()));
            if (resultado.EsFallido)
            {
                await RecargarTrasErrorAsync(paso, resultado.Error.Mensaje);
                return;
            }

            var resumen = resultado.Valor;
            // Un Tenant afectado sin destinatario no es un éxito: se dice junto al resultado, no solo en la lista.
            var sinDestinatario = resumen.TenantsSinDestinatario.Count > 0
                ? " " + Textos["EnvioSinDestinatario", resumen.TenantsSinDestinatario.Count]
                : "";
            if (resumen.Fallidos > 0 || resumen.EnCurso > 0)
                _error = Textos["EnvioIncompleto", resumen.Enviados + resumen.YaEnviados, resumen.Fallidos, resumen.EnCurso] + sinDestinatario;
            else if (sinDestinatario.Length > 0)
                _error = Textos["EnvioCorrecto", resumen.Enviados + resumen.YaEnviados] + sinDestinatario;
            else
                ToastService.Mostrar(Textos["EnvioCorrecto", resumen.Enviados + resumen.YaEnviados], TonoToast.Exito);
            _reintentandoPrimerAviso = false;
            await RecargarAsync();
        }
        catch
        {
            await RecargarTrasErrorAsync(paso, Textos["ErrorEnvio"]);
        }
    }

    /// <summary>
    /// Un envío con error puede haber dejado intentos registrados: relee para anunciarlos, con el mismo formulario
    /// a la vista y el error del envío aunque la relectura también falle.
    /// </summary>
    private async Task RecargarTrasErrorAsync(PasoAviso paso, string error)
    {
        _error = error;
        _reintentandoPrimerAviso = paso == PasoAviso.PrimerAviso;
        await RecargarAsync();
    }

    /// <summary>
    /// Relee el incidente sin vaciar la pantalla ni tocar los borradores. Si falla, conserva la vista anterior y
    /// devuelve el mensaje del error de carga.
    /// </summary>
    private async Task<string?> RecargarAsync()
    {
        try
        {
            var resultado = await Mediator.Send(new ObtenerIncidenteSeguridadQuery(IncidenteId));
            if (resultado.EsFallido)
                return resultado.Error.Mensaje;

            _vista = resultado.Valor;
            return null;
        }
        catch
        {
            return Textos["ErrorCarga"];
        }
    }

    private async Task EvaluarAsync()
    {
        if (_procesando) return;
        _procesando = true;
        _error = null;
        try
        {
            var resultado = await Mediator.Send(new DecidirIncidenteSeguridadCommand(IncidenteId, DecisionIncidenteSeguridad.Evaluar, null));
            if (resultado.EsFallido)
            {
                _error = resultado.Error.Mensaje;
                return;
            }

            await CargarAsync();
        }
        catch
        {
            _error = Textos["ErrorDecidir"];
        }
        finally
        {
            _procesando = false;
        }
    }

    private void AbrirDescarte()
    {
        _descartando = true;
        _motivo = "";
        _errorMotivo = _errorDescarte = _error = null;
    }

    private void CerrarDescarte(bool visible)
    {
        if (visible || _procesando) return;
        _descartando = false;
    }

    private async Task DescartarAsync()
    {
        if (_procesando) return;
        if (string.IsNullOrWhiteSpace(_motivo))
        {
            _errorMotivo = Textos["MotivoObligatorio"];
            return;
        }

        _procesando = true;
        _errorMotivo = _errorDescarte = null;
        try
        {
            var resultado = await Mediator.Send(new DecidirIncidenteSeguridadCommand(IncidenteId, DecisionIncidenteSeguridad.Descartar, _motivo));
            if (resultado.EsFallido)
            {
                _errorDescarte = resultado.Error.Mensaje;
                return;
            }

            _descartando = false;
            ToastService.Mostrar(Textos["DescartadoAviso"], TonoToast.Exito);
            await CargarAsync();
        }
        catch
        {
            _errorDescarte = Textos["ErrorDecidir"];
        }
        finally
        {
            _procesando = false;
        }
    }
}
