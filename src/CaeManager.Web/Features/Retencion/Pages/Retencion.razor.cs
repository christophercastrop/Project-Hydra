using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Retencion;
using CaeManager.Application.Retencion.Commands;
using CaeManager.Application.Retencion.Queries;
using CaeManager.Domain.Retencion;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Retencion.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Features.Retencion.Pages;

/// <summary>
/// Revisión de las propuestas de purga (Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md § 5).
///
/// El orden de la pantalla refleja el procedimiento acordado con el
/// propietario del producto: detectar → avisar a la organización → autorizar
/// con fecha → ejecutar.
///
/// <para>
/// La detección (paso 1) ocurre de dos formas: el botón de esta pantalla, y el
/// barrido diario de <c>RetencionHostedService</c> (REC-084), que crea las
/// mismas propuestas sin que nadie las pida cuando su interruptor de
/// Automatizaciones está encendido. Los tres pasos siguientes siguen siendo
/// íntegramente humanos: la máquina propone, la persona dispone, y hasta el
/// último momento se puede descartar. Ninguna rama automática programa ni
/// ejecuta una purga.
/// </para>
///
/// <para>
/// Sin política de retención activa (<see cref="RetencionDatosOptions.PoliticaAprobadaYEfectiva"/>)
/// <see cref="BuscarDatosPurgablesCommand"/> falla siempre, así que el botón se
/// deshabilita y la pantalla lo explica en vez de dejar que se pulse para
/// recibir un error. En su lugar ofrece el diagnóstico de DEC-35
/// (<see cref="DiagnosticarDatosPurgablesCommand"/>), que solo cuenta: no crea
/// ninguna propuesta ni destruye nada.
/// </para>
///
/// <para>
/// Con política, el botón de buscar también espera a que termine la carga de la lista (<c>_cargando</c>). Pulsado
/// durante la carga inicial, <see cref="BuscarAsync"/> lanzaba una segunda carga sin que acabara la primera: si la
/// consulta de la primera corría después del Command, pintaba la tabla con las propuestas recién creadas mientras la
/// recarga de buscar seguía en vuelo, y quien actuaba sobre esa tabla lo hacía con buscar todavía en curso (#2187).
/// </para>
/// </summary>
public partial class Retencion : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase
{
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private ILogger<Retencion> Logger { get; set; } = default!;
    [Inject] private IOptions<RetencionDatosOptions> OpcionesRetencion { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosRetencion> Textos { get; set; } = default!;

    private IReadOnlyList<SolicitudPurgaDto> _solicitudes = [];
    private bool _cargando = true;
    private bool _error;
    private bool _buscando;
    private bool _procesando;
    private string? _errorFormulario;

    private bool _diagnosticando;
    private ResultadoDiagnosticoPurgaDto? _diagnostico;

    private SolicitudPurgaDto? _aProgramar;
    private SolicitudPurgaDto? _aCancelar;
    private SolicitudPurgaDto? _aEjecutar;

    private string _fechaEjecucion = string.Empty;
    private string _motivoCancelacion = string.Empty;

    /// <summary>La misma condición que comprueba <see cref="BuscarDatosPurgablesCommandHandler"/>.</summary>
    private bool PoliticaActiva => OpcionesRetencion.Value.PoliticaAprobadaYEfectiva;

    /// <summary>Por qué una propuesta que ya existía solo se puede descartar, o null si puede avanzar. Es la regla que vuelve a aplicar el servidor.</summary>
    private Error? Impedimento(SolicitudPurgaDto solicitud) =>
        PoliticaPurgaVigente.Impedimento(OpcionesRetencion.Value, solicitud.TipoDato, solicitud.FechaCorte, DiaDeNegocio.Hoy());

    private bool PuedeAvanzar(SolicitudPurgaDto solicitud) => Impedimento(solicitud) is null;

    private bool HayAbiertasCon(Error impedimento) => _solicitudes.Any(s => !s.EstaResuelta && Impedimento(s) == impedimento);

    /// <summary>
    /// Sin plazo para trabajadores la categoría está desactivada y el
    /// diagnóstico devuelve 0 sin haber contado nada: pintar ese 0 diría que
    /// no hay trabajadores purgables cuando la pregunta ni se ha hecho.
    /// </summary>
    private bool TrabajadoresEnPolitica => OpcionesRetencion.Value.PlazoDeTrabajadores is not null;

    protected override Task OnInitializedAsync() => CargarAsync();

    private async Task CargarAsync()
    {
        _cargando = true;
        _error = false;
        StateHasChanged();

        try
        {
            _solicitudes = (await Mediator.Send(new ObtenerSolicitudesPurgaQuery())).Solicitudes;
            _idEnfocado = null;
        }
        catch (Exception ex)
        {
            Logger.LogError("Error al cargar las solicitudes de purga. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            _error = true;
        }
        finally
        {
            _cargando = false;
        }
    }

    private async Task BuscarAsync()
    {
        // Boton deja el @onclick enganchado aunque esté deshabilitado: la
        // guarda no puede vivir solo en el atributo disabled.
        if (!PoliticaActiva || _buscando) return;

        _buscando = true;
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(new BuscarDatosPurgablesCommand());

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar(
                resultado.Valor == 0
                    ? "Ningún dato ha cumplido todavía su plazo."
                    : $"{resultado.Valor} propuesta(s) nueva(s) pendientes de revisión.",
                TonoToast.Exito);

            await CargarAsync();
        }
        finally
        {
            _buscando = false;
        }
    }

    private async Task DiagnosticarAsync()
    {
        if (_diagnosticando) return;

        _diagnosticando = true;
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(new DiagnosticarDatosPurgablesCommand());

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            _diagnostico = resultado.Valor;
        }
        catch (Exception ex)
        {
            Logger.LogError("Error al calcular el diagnóstico de retención. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar("No pudimos calcular el diagnóstico. Inténtalo de nuevo.", TonoToast.Error);
        }
        finally
        {
            _diagnosticando = false;
        }
    }

    /// <summary>Solicitud que se está anotando como avisada: mientras corre, un segundo clic no vuelve a enviar la orden.</summary>
    private Guid? _marcandoAvisadoId;

    private async Task MarcarAvisadoAsync(SolicitudPurgaDto solicitud)
    {
        if (_marcandoAvisadoId is not null) return;
        _marcandoAvisadoId = solicitud.Id;

        try
        {
            var resultado = await Mediator.Send(new MarcarTenantAvisadoCommand(solicitud.Id));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar("Anotado que se avisó a la organización.", TonoToast.Exito);
            await CargarAsync();
        }
        finally
        {
            _marcandoAvisadoId = null;
        }
    }

    private void AbrirProgramar(SolicitudPurgaDto solicitud)
    {
        _aProgramar = solicitud;
        // Un mes por defecto: margen suficiente para que la organización
        // reaccione, sin que la propuesta se quede olvidada indefinidamente.
        _fechaEjecucion = DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd");
        _errorFormulario = null;
        _fechaEjecucionNoValida = false;
        // La fecha propuesta viene puesta: no es un cambio de quien autoriza.
        _instantaneaProgramar.Fijar(_fechaEjecucion);
    }

    private readonly InstantaneaFormulario _instantaneaProgramar = new();

    /// <summary>
    /// true mientras la fecha de ejecución tiene un texto a medias o ilegible (el padre tiene entonces null): la persona ha
    /// editado el campo y cerrar sin avisar lo perdería, aunque la instantánea propuesta también fuera null.
    /// </summary>
    private bool _fechaEjecucionNoValida;

    private void AlCambiarFechaEjecucionNoValida(bool noValida) => _fechaEjecucionNoValida = noValida;

    /// <summary>
    /// P1-E2b: «hay cambios» de cada ModalFormulario de la página (el guardián de su kit): la fecha de ejecución
    /// cambiada respecto a la propuesta en el de autorizar, o un motivo ya escrito en el de descartar. Cerrados
    /// (también tras confirmar) nunca hay nada que perder.
    /// </summary>
    private bool HayCambiosProgramar => _aProgramar is not null && (_instantaneaProgramar.Difiere(_fechaEjecucion) || _fechaEjecucionNoValida);

    private bool HayCambiosCancelar => _aCancelar is not null && !string.IsNullOrWhiteSpace(_motivoCancelacion);

    private void AbrirCancelar(SolicitudPurgaDto solicitud)
    {
        _aCancelar = solicitud;
        _motivoCancelacion = string.Empty;
        _errorFormulario = null;
    }

    private void AbrirEjecutar(SolicitudPurgaDto solicitud)
    {
        _aEjecutar = solicitud;
        _errorFormulario = null;
    }

    private async Task ProgramarAsync()
    {
        if (_aProgramar is null) return;

        _procesando = true;
        _errorFormulario = null;
        StateHasChanged();

        try
        {
            // Con el texto a medias el padre aún tiene la fecha propuesta: sin el blur previo al clic (Safari no enfoca un
            // botón al pulsarlo) se autorizaría la destrucción con una fecha que no es la que se ve.
            if (_fechaEjecucionNoValida || !DateOnly.TryParse(_fechaEjecucion, out var fecha))
            {
                _errorFormulario = "Indica una fecha válida.";
                return;
            }

            var resultado = await Mediator.Send(new ProgramarPurgaCommand(_aProgramar.Id, fecha));

            if (resultado.EsFallido)
            {
                _errorFormulario = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar("Purga autorizada.", TonoToast.Exito);
            _aProgramar = null;
            await CargarAsync();
        }
        finally
        {
            _procesando = false;
        }
    }

    private async Task CancelarAsync()
    {
        if (_aCancelar is null) return;

        // Espejo de CancelarPurgaCommandValidator (NotEmpty: nulo, vacío o solo
        // espacios), que sigue siendo la autoridad. Aquí solo evita enviar un
        // comando que se sabe rechazado y hace la regla visible en la pantalla.
        if (string.IsNullOrWhiteSpace(_motivoCancelacion))
        {
            _errorFormulario = "Indica por qué se descarta esta purga.";
            return;
        }

        _procesando = true;
        _errorFormulario = null;
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(new CancelarPurgaCommand(_aCancelar.Id, _motivoCancelacion));

            if (resultado.EsFallido)
            {
                _errorFormulario = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar("Propuesta descartada.", TonoToast.Exito);
            _aCancelar = null;
            await CargarAsync();
        }
        catch (FluentValidation.ValidationException ex)
        {
            _errorFormulario = string.Join(" ", ex.Errors.Select(e => e.ErrorMessage));
        }
        finally
        {
            _procesando = false;
        }
    }

    /// <summary>
    /// Lo llama <see cref="DialogoConfirmacion"/>, que ya descarta el segundo
    /// clic mientras el primero sigue en curso.
    ///
    /// <para>
    /// Un <see cref="Result"/> fallido es un rechazo limpio (la propuesta no
    /// era ejecutable): el diálogo sigue abierto para cancelar.
    /// </para>
    ///
    /// <para>
    /// Una excepción, en cambio, no dice qué pasó: <c>EjecucionPurgaService</c>
    /// borra los archivos después de confirmar, así que la ejecución puede haberse
    /// aplicado en parte. Por eso el aviso no afirma nada sobre el resultado,
    /// el diálogo se cierra —dejar «Destruir definitivamente» delante invitaría
    /// a repetir a ciegas— y la lista se recarga para enseñar el estado real
    /// de la propuesta antes de decidir si repetir.
    /// </para>
    /// </summary>
    private async Task EjecutarAsync()
    {
        if (_aEjecutar is not { } solicitud) return;

        _procesando = true;
        StateHasChanged();

        try
        {
            var resultado = await Mediator.Send(new EjecutarPurgaCommand(solicitud.Id));

            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar(solicitud.BorradoPendiente
                ? Textos["BorradoRevisado"].Value
                : $"{resultado.Valor} registro(s) anonimizados.", TonoToast.Exito);
            _aEjecutar = null;
            await CargarAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError("Error al ejecutar la purga {SolicitudId}: resultado sin confirmar. {Diagnostico}", solicitud.Id, DiagnosticoExcepcion.Describir(ex));
            ToastService.Mostrar(
                "No pudimos confirmar el resultado de la purga: puede haberse aplicado en parte. " +
                "Revisa el estado de la propuesta antes de volver a intentarlo.",
                TonoToast.Error);
            _aEjecutar = null;
            await CargarAsync();
        }
        finally
        {
            _procesando = false;
        }
    }

    /// <summary>
    /// Lo que se afirma tiene que ser lo que <c>EjecucionPurgaService</c> hace
    /// para ESE tipo: solo los Documentos tienen archivo que borrar;
    /// anonimizar un Trabajador vacía sus campos identificativos y no toca
    /// ningún fichero, y se dice expresamente para que nadie suponga un
    /// borrado que no ocurre.
    /// <para>
    /// Y el alcance es el que la ejecución aplica. En Documentos, los N Documentos propuestos al detectarla, y de ellos
    /// solo los que hoy sigan cumpliendo su plazo (R4: la lista es el tope; lo que ya no lo cumple se conserva); la
    /// fecha de corte de la propuesta solo informa, porque cada Documento cuenta con el plazo de su tipo o el del Tenant
    /// propietario. En Trabajadores la ejecución vuelve a comprobar el corte solo entre los propuestos de baja en
    /// la Empresa o están en la papelera, sin Asignaciones activas ni Visitas posteriores al corte, así que se dice de
    /// dónde sale el número. Ese número es el tope: si hoy cumplen la regla más, la ejecución se rechaza y pide volver a
    /// detectar.
    /// </para>
    /// </summary>
    private string MensajeEjecutar => _aEjecutar is not { } solicitud
        ? string.Empty
        : solicitud.BorradoPendiente
            ? Textos["ConfirmarReintento"].Value
            : MensajePrimeraEjecucion(solicitud);

    private string MensajePrimeraEjecucion(SolicitudPurgaDto solicitud) =>
        string.Concat(
            solicitud.TipoDato == TipoDatoPurgable.Documentos
                ? Textos["ConfirmarEjecutarDocumentos", solicitud.RegistrosAfectados].Value
                : string.Concat(
                    $"Se van a anonimizar los registros de {DescribirTipo(solicitud.TipoDato)} que cumplieron plazo antes del ",
                    $"{solicitud.FechaCorte:dd/MM/yyyy} ({solicitud.RegistrosAfectados} al detectarlos)",
                    ". No se borra ningún archivo: solo se vacían sus datos identificativos. "),
            "Esto no se puede deshacer: los datos personales dejarán de existir; el histórico se conserva sin ellos.");

    private static string DescribirTipo(TipoDatoPurgable tipo) => tipo switch
    {
        TipoDatoPurgable.Documentos => "Documentos",
        TipoDatoPurgable.TrabajadoresDadosDeBaja => "Trabajadores dados de baja",
        _ => tipo.ToString()
    };

    private static string DescribirEstado(SolicitudPurgaDto solicitud) => solicitud.Estado switch
    {
        EstadoSolicitudPurga.PendienteDeRevision => "Pendiente de revisar",
        EstadoSolicitudPurga.TenantAvisado => "Organización avisada",
        EstadoSolicitudPurga.Programada =>
            solicitud.PuedeEjecutarseHoy
                ? "Lista para ejecutar"
                : $"Autorizada para el {solicitud.FechaEjecucionProgramada:dd/MM/yyyy}",
        EstadoSolicitudPurga.Ejecutada => DescribirEjecutada(solicitud),
        EstadoSolicitudPurga.Cancelada => "Descartada",
        _ => solicitud.Estado.ToString()
    };

    /// <summary>
    /// "Ejecutada" no equivale a "se suprimió todo": ver
    /// SolicitudPurga.RegistrarResultadoEjecucion. Una ejecución con al menos
    /// un fallo se rotula explícitamente "con incidencias", nunca como una
    /// ejecución simple. Las solicitudes ejecutadas antes de que este eje
    /// existiera no tienen ResultadoEjecucion — para esas no se infiere nada,
    /// se muestra solo la fecha, igual que antes de este cambio.
    /// </summary>
    private static string DescribirEjecutada(SolicitudPurgaDto solicitud)
    {
        var fecha = solicitud.EjecutadaEnUtc?.EnHoraPeninsular().ToString("dd/MM/yyyy");

        if (solicitud.ResultadoEjecucion is not { } resultado)
            return $"Ejecutada el {fecha}";

        var conteo = $"{solicitud.SuprimidosEnEjecucion}/{solicitud.CandidatosEnEjecucion} suprimidos";
        return resultado == ResultadoEjecucionPurga.ConIncidencias
            ? $"Ejecutada con incidencias el {fecha} · {conteo}"
            : $"Ejecutada el {fecha} · {conteo}";
    }

    private static TonoBadge TonoDeEstado(SolicitudPurgaDto solicitud) => solicitud.Estado switch
    {
        EstadoSolicitudPurga.PendienteDeRevision => TonoBadge.Advertencia,
        EstadoSolicitudPurga.TenantAvisado => TonoBadge.Advertencia,
        EstadoSolicitudPurga.Programada => TonoBadge.Peligro,
        EstadoSolicitudPurga.Ejecutada =>
            solicitud.ResultadoEjecucion == ResultadoEjecucionPurga.ConIncidencias ? TonoBadge.Advertencia : TonoBadge.Neutro,
        _ => TonoBadge.Neutro
    };

    // ---- Atajos de lista j/k (I-13 de AUDITORIA-USUARIO-AVANZADO-POST-GEN2) ----

    /// <summary>Fila enfocada por teclado; cada carga descarta el foco.</summary>
    private Guid? _idEnfocado;

    /// <summary>
    /// Junta las dos señales, independientes entre sí: la resuelta es una
    /// solicitud ya atendida, la enfocada es donde está el cursor de teclado.
    /// </summary>
    private string ClaseFila(Guid id, bool resuelta)
    {
        var enfocada = _idEnfocado == id;
        return (resuelta, enfocada) switch
        {
            (true, true) => "fila-resuelta fila-enfocada",
            (true, false) => "fila-resuelta",
            (false, true) => "fila-enfocada",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Solo "j"/"k": recorren las solicitudes de purga. Aquí NO hay "Enter" ni
    /// "x" y es deliberado — las acciones de la fila son avisar, programar o
    /// purgar: escrituras, una de ellas irreversible. Ninguna puede colgar de
    /// una tecla que en el resto del producto significa "abrir".
    /// </summary>
    private Task ManejarAtajoAsync(string tecla)
    {
        var visibles = _solicitudes;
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
