using CaeManager.Domain.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Commands.ActualizarEstadoAutomatizacion;
using CaeManager.Application.Configuracion.Queries.ObtenerEstadoAutomatizaciones;
using CaeManager.Infrastructure.Alertas;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.VigilanciaNormativa;
using CaeManager.Web.Components.DesignSystem;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Features.Configuracion.Components;

public partial class AutomatizacionesPanel : ComponentBase
{
    [Inject] private IOptions<Microsoft365GraphOptions> OpcionesMicrosoft365 { get; set; } = default!;
    [Inject] private IOptions<WhatsAppCloudApiOptions> OpcionesWhatsApp { get; set; } = default!;
    [Inject] private IOptions<AlertasPorCorreoOptions> OpcionesAlertasPorCorreo { get; set; } = default!;
    [Inject] private IOptions<VigilanciaNormativaBoeOptions> OpcionesVigilanciaNormativaBoe { get; set; } = default!;

    private bool _cargando = true;
    private bool _errorCarga;
    private IReadOnlyList<AutomatizacionDto> _trabajos = [];
    private readonly HashSet<string> _actualizando = [];

    /// <summary>
    /// Un trabajo condicional (M365/WhatsApp/alertas por correo/BOE) cuyo
    /// hosted service no está registrado nunca deja fila en
    /// <c>EstadosAutomatizacion</c> — "Sin datos" en la tabla sería
    /// indistinguible entre "todavía no ejecutó" y "nunca va a ejecutar
    /// porque no está configurado" (A-06, salud de plataforma). Mismas
    /// condiciones que <c>InfrastructureServiceCollectionExtensions</c> usa
    /// para decidir si registra cada <c>AddHostedService</c> — no se
    /// duplican reglas nuevas, se lee la misma fuente.
    /// </summary>
    private bool EstaConfigurado(string trabajoId) => trabajoId switch
    {
        CatalogoAutomatizaciones.IngestaCorreoM365 => OpcionesMicrosoft365.Value.EstaConfigurado,
        CatalogoAutomatizaciones.IngestaWhatsApp => OpcionesWhatsApp.Value.EstaConfigurado,
        CatalogoAutomatizaciones.AlertasVencimientoDiarias => OpcionesAlertasPorCorreo.Value.Activo,
        CatalogoAutomatizaciones.VigilanciaNormativaBoe => OpcionesVigilanciaNormativaBoe.Value.Activa,
        _ => true, // Vigilancia de visitas urgentes: sin interruptor de configuración, siempre registrado.
    };

    protected override Task OnInitializedAsync() => CargarAsync();

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = false;
        StateHasChanged();

        try
        {
            _trabajos = await Mediator.Send(new ObtenerEstadoAutomatizacionesQuery());
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private async Task ConmutarAsync(AutomatizacionDto trabajo)
    {
        if (!_actualizando.Add(trabajo.Id)) return;
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(new ActualizarEstadoAutomatizacionCommand(trabajo.Id, !trabajo.Activo));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            await CargarAsync();
        }
        catch (Exception)
        {
            ToastService.Mostrar(Textos["AutomatizacionesErrorConmutar"], TonoToast.Error);
        }
        finally
        {
            _actualizando.Remove(trabajo.Id);
            StateHasChanged();
        }
    }

    private static string FormatearUltimaEjecucion(DateTime? ultimaEjecucionUtc) =>
        ultimaEjecucionUtc is null ? "—" : ultimaEjecucionUtc.Value.EnHoraPeninsular().ToString("dd/MM HH:mm");

    /// <summary>"Continuo" para los trabajos sin Cadencia (sondean en segundos); "—" para los que aún no han ejecutado nunca.</summary>
    private string FormatearProximoCiclo(AutomatizacionDto trabajo) => trabajo switch
    {
        { UltimaEjecucionUtc: null } => "—",
        { ProximoCicloUtc: null } => Textos["ProximoCicloContinuo"].Value,
        _ => trabajo.ProximoCicloUtc!.Value.EnHoraPeninsular().ToString("dd/MM HH:mm")
    };

    /// <summary>
    /// Detalle bajo el indicador de resultado: texto del fallo o recuento de evaluados y afectados.
    /// REC-126: los fallos del BOE se muestran solo con el estado localizado; los del resumen de
    /// vencimientos, con su texto fijo.
    /// </summary>
    private string? FormatearDetalleResultado(AutomatizacionDto trabajo)
    {
        if (trabajo.UltimoResultadoExitoso == false)
        {
            if (trabajo.Id == CatalogoAutomatizaciones.VigilanciaNormativaBoe)
                return null;

            if (trabajo.Id != CatalogoAutomatizaciones.AlertasVencimientoDiarias)
                return trabajo.UltimoMensajeError;

            return trabajo.UltimoMensajeError switch
            {
                DetalleFalloResumenVencimientos.CodigoEnvio => Textos["ResumenVencimientosEnvioFallido"].Value,
                DetalleFalloResumenVencimientos.CodigoCiclo => Textos["ResumenVencimientosCicloFallido"].Value,
                DetalleFalloResumenVencimientos.CodigoSinDestinatarios => Textos["ResumenVencimientosSinDestinatarios"].Value,
                _ => null
            };
        }

        if (trabajo.UltimoResultadoExitoso != true)
            return null;

        return (trabajo.UltimosElementosEvaluados, trabajo.UltimosElementosAfectados) switch
        {
            (not null, not null) => Textos["DetalleEvaluadosYAfectados", trabajo.UltimosElementosEvaluados, trabajo.UltimosElementosAfectados].Value,
            (not null, null) => Textos["DetalleSoloEvaluados", trabajo.UltimosElementosEvaluados].Value,
            (null, not null) => Textos["DetalleSoloAfectados", trabajo.UltimosElementosAfectados].Value,
            (null, null) => null
        };
    }
}
