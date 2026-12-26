using CaeManager.Application.AsistenteIa.Candidatos;
using CaeManager.Application.AsistenteIa.Edicion;
using CaeManager.Application.AsistenteIa.Preparacion;
using CaeManager.Application.AsistenteIa.Queries.PreguntarAlAsistente;
using CaeManager.Application.AsistenteIa.Queries.ProponerPlan;
using CaeManager.Application.AsistenteIa.Tareas;
using CaeManager.Application.AsistenteIa.Tareas.Commands;
using CaeManager.Application.AsistenteIa.Tareas.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.AsistenteIa.Recursos;
using FluentValidation;
using Markdig;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.AsistenteIa;

/// <summary>
/// Qué hace Vega con lo que se escribe. Hoy hay dos caminos en el backend: el modo Operativo
/// (<see cref="Gestion"/>: el agente propone un plan) y la Consulta PRL (<see cref="Preguntar"/>:
/// normativa, sin datos de ninguna Empresa). El modo Soporte de la maqueta (leer datos de la
/// Empresa gestionada) y el clasificador que elige el modo solo no existen todavía: la persona
/// elige el modo.
/// </summary>
public enum ModoAsistente
{
    Preguntar,
    Gestion,
}

public enum TipoEntradaHilo
{
    Usuario,
    Asistente,
    Aviso,
    Plan,
}

/// <summary>Una entrada del hilo. <see cref="Modo"/> es el modo que respondió (la etiqueta de cada respuesta de Vega).</summary>
public sealed record EntradaHilo(TipoEntradaHilo Tipo, string Texto, VistaPlanAsistente? Plan = null, ModoAsistente? Modo = null);

public partial class AsistenteIa : IDisposable
{
    // DisableHtml(): el system prompt le pide al modelo un formato en
    // markdown (## Respuesta, ## Base legal…), pero nunca HTML — si de
    // todas formas apareciera HTML crudo en una respuesta (p. ej. por un
    // intento de inyección de instrucciones en la pregunta del usuario), se
    // trata como texto literal en vez de pasar sin escapar al navegador.
    //
    // DisableHtml() no basta: Markdig no filtra esquemas, y un enlace o una
    // imagen en sintaxis Markdown ([x](javascript:…), ![x](data:…), la
    // autoliga <vbscript:…>, las entidades que decodifica el propio parser)
    // sale tal cual en el href/src. Por eso el HTML resultante pasa además
    // por el sanitizador de lista blanca del producto (RenderizarMarkdown).
    private static readonly MarkdownPipeline PipelineMarkdown =
        new MarkdownPipelineBuilder().DisableHtml().Build();

    [Inject] private AsistenteIaService AsistenteIaService { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosAsistenteIa> Textos { get; set; } = default!;
    [Inject] private Microsoft.Extensions.Options.IOptions<CaeManager.Application.AsistenteIa.AsistenteConsultaOptions> LimitesConsulta { get; set; } = default!;
    [Inject] private ISanitizadorHtmlService Sanitizador { get; set; } = default!;
    [Inject] private DisponibilidadAsistente Disponibilidad { get; set; } = default!;
    [Inject] private IActorAuditoria ActorAuditoria { get; set; } = default!;
    [Inject] private ICurrentUserService UsuarioActual { get; set; } = default!;
    /// <summary>El Tenant efectivo del circuito (claim firmado más la Empresa gestionada elegida y vigente).</summary>
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;

    /// <summary>
    /// true en /asistente: Vega es el contenido de la pantalla, siempre visible, sin
    /// Plegar ni Pantalla completa, y sin el atajo Ctrl+I.
    /// </summary>
    [Parameter] public bool PantallaCompleta { get; set; }

    private string _pregunta = string.Empty;

    /// <summary>
    /// Ver el comentario equivalente en BuscadorGlobal — deliberadamente
    /// separado de _pregunta (que sí se actualiza en cada tecla para
    /// habilitar el botón "Enviar"). Reflejar _pregunta de vuelta en el
    /// value del mismo textarea que la genera es lo que permite que, bajo
    /// latencia, un render en cola se aplique tarde y borre visualmente lo
    /// que el usuario ya escribió. Solo se toca al reiniciar el campo desde
    /// fuera. Vaciarlo tras enviar no basta con esto: como el último valor
    /// pintado ya era vacío, Blazor no ve diferencia y no toca lo tecleado,
    /// así que además se crea un campo nuevo (<see cref="_versionCampo"/>).
    /// </summary>
    private string _valorMostrado = string.Empty;

    /// <summary>La clave del textarea cambia al enviar o iniciar otra conversación. El elemento nuevo se vuelve a preparar en vega.js.</summary>
    private int _versionCampo;

    private bool _sesionPrivilegiada = true;
    private bool _enviando;
    private string? _mensajeError;

    private ModoAsistente? _modoElegido;
    private int _versionConversacion;
    private bool _verBorradores;
    private IReadOnlyList<ResumenTareaAsistenteDto>? _borradores;

    /// <summary>La Empresa del Tenant efectivo: la pastilla «Trabajando en».</summary>
    private ClienteAutorizadoDto? _empresa;
    private bool _empresaCargada;
    private Guid? _tenantOrigenId;

    private bool EnTenantOrigen => TenantActual.TenantId is { } tenantId && tenantId == _tenantOrigenId;

    /// <summary>El Tenant efectivo con el que esta instancia leyó la pastilla y los borradores (null: aún no leyó nada).</summary>
    private TenantLeido? _tenantDeLoLeido;

    private sealed record TenantLeido(Guid? TenantId);

    private bool _enRutaPantallaCompleta;
    private bool _abiertoReflejado;
    private AccionTrasRender _accionPendiente;
    private ElementReference _campo;
    private string? _campoPreparado;

    private IJSObjectReference? _modulo;
    private IJSObjectReference? _suscripcionAtajo;
    private IJSObjectReference? _campoJs;
    private DotNetObjectReference<AsistenteIa>? _referenciaDotNet;
    private bool _desechado;

    private enum AccionTrasRender
    {
        Ninguna,
        MarcarAbiertoSinFoco,
        MarcarAbiertoYEnfocarCampo,
        MarcarPlegadoYEnfocarBoton,
    }

    private List<EntradaHilo> Hilo => AsistenteIaService.Hilo;

    /// <summary>Sin ningún proveedor configurado no hay Vega: ni panel, ni atajo, ni pantalla completa.</summary>
    private bool Visible => Disponibilidad.Alguna
        && _papelAdmiteElAsistente
        && (PantallaCompleta || (AsistenteIaService.Abierto && !_enRutaPantallaCompleta));

    /// <summary>
    /// Lo que dice <see cref="DisponibilidadAsistente.AdmiteAlPapelActivoAsync"/>, el mismo criterio que usa el botón.
    /// Falso mientras no se conoce el papel: el primer render no enseña el panel.
    /// </summary>
    private bool _papelAdmiteElAsistente;

    private bool _papelConocido;
    private bool _atajoPreparado;

    /// <summary>
    /// Comprueba el Tenant efectivo frente al de la conversación. Si ha cambiado (revocación de
    /// la delegación o retirada de la Empresa gestionada en mitad del circuito), el hilo ya está
    /// vacío al volver de aquí, se avisa y la pastilla se vuelve a leer. Se llama al pintar y
    /// antes de cada envío, y otra vez al volver de cada llamada que tarda: nada de lo dicho en
    /// el Tenant anterior se enseña ni se reenvía al proveedor de IA.
    /// </summary>
    /// <returns>true si el Tenant efectivo ha cambiado: quien llama no debe enviar nada.</returns>
    private bool TenantEfectivoCambiado()
    {
        var tenantEfectivo = TenantActual.TenantId;
        var conversacionDeOtroTenant = AsistenteIaService.AsegurarTenant(tenantEfectivo);

        // AsegurarTenant solo avisa a la primera instancia que pregunta (el panel del layout y
        // la pantalla completa comparten la conversación): cada instancia compara además el
        // Tenant con el que leyó lo suyo, o la otra seguiría enseñándolo.
        var leidoEnOtroTenant = _tenantDeLoLeido is { } leido && leido.TenantId != tenantEfectivo;
        _tenantDeLoLeido = new TenantLeido(tenantEfectivo);

        if (!conversacionDeOtroTenant && !leidoEnOtroTenant)
            return false;

        OlvidarLoLeidoEnOtroTenant();
        _mensajeError = Textos[EnTenantOrigen ? "EmpresaCambiadaOrigen" : "EmpresaCambiadaGestionada"];
        return true;
    }

    /// <summary>
    /// Todo lo que este componente leyó con el Tenant efectivo anterior: la pastilla y la lista
    /// de borradores (con el texto en claro de cada orden). El hilo lo vacía
    /// <see cref="AsistenteIaService.AsegurarTenant"/>; esto es lo que vive en el componente, y
    /// sin borrarlo aquí la lista de borradores de una Empresa seguía en pantalla en la otra.
    /// </summary>
    private void OlvidarLoLeidoEnOtroTenant()
    {
        _empresa = null;
        _empresaCargada = false;
        _borradores = null;
        _verBorradores = false;
    }

    /// <summary>La comprobación del pintado: el marcado nunca enumera un hilo de otro Tenant.</summary>
    private List<EntradaHilo> HiloDelTenantEfectivo()
    {
        TenantEfectivoCambiado();
        return Hilo;
    }

    protected override void OnInitialized()
    {
        _enRutaPantallaCompleta = Vega.EsPantallaCompleta(NavigationManager.ToBaseRelativePath(NavigationManager.Uri));
        _abiertoReflejado = AsistenteIaService.Abierto;
        _versionConversacion = AsistenteIaService.VersionConversacion;
        AsistenteIaService.Cambio += AlCambiarVega;
        NavigationManager.LocationChanged += AlCambiarDeRuta;
    }

    protected override async Task OnInitializedAsync()
    {
        _sesionPrivilegiada = (await ActorAuditoria.ObtenerAsync()).Via == TipoViaAcceso.SesionPrivilegiada;
        _tenantOrigenId = await UsuarioActual.ObtenerTenantOrigenIdAsync();
        _papelAdmiteElAsistente = await DisponibilidadAsistente.AdmiteAlPapelActivoAsync(UsuarioActual);
        _papelConocido = true;
        if (_papelAdmiteElAsistente && PantallaCompleta)
            await CargarEmpresaAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_desechado) return;

        if (firstRender)
            _modulo = await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/vega.js");

        // El atajo, el «abierto» recordado y la acción pendiente esperan a conocer el papel: sin panel que
        // enseñar, marcar Vega como abierta estrecharía la pantalla y retiraría el botón.
        if (_modulo is null || !_papelConocido) return;

        if (!_atajoPreparado)
        {
            _atajoPreparado = true;
            if (!PantallaCompleta && Disponibilidad.Alguna && _papelAdmiteElAsistente)
                await PrepararAtajoAsync(_modulo);
        }

        // El Tenant efectivo cambió al pintar: la pastilla se lee de nuevo para la Empresa vigente.
        if (Visible && !_empresaCargada)
        {
            await CargarEmpresaAsync();
            StateHasChanged();
        }

        await PrepararCampoAsync();

        var accion = _accionPendiente;
        _accionPendiente = AccionTrasRender.Ninguna;
        switch (accion)
        {
            case AccionTrasRender.MarcarAbiertoSinFoco when Visible:
                await _modulo.InvokeVoidAsync("marcarAbierto", true);
                break;
            case AccionTrasRender.MarcarAbiertoYEnfocarCampo when Visible:
                await _modulo.InvokeVoidAsync("marcarAbierto", true);
                await _modulo.InvokeVoidAsync("enfocar", _campo);
                break;
            case AccionTrasRender.MarcarPlegadoYEnfocarBoton:
                await _modulo.InvokeVoidAsync("marcarAbierto", false);
                await _modulo.InvokeVoidAsync("enfocarBoton");
                break;
        }
    }

    private async Task PrepararAtajoAsync(IJSObjectReference modulo)
    {
        _referenciaDotNet = DotNetObjectReference.Create(this);
        _suscripcionAtajo = await modulo.InvokeAsync<IJSObjectReference>("registrarAtajo", _referenciaDotNet);

        // Abierto o plegado se recuerda por pestaña: si esta pestaña lo dejó abierto,
        // se vuelve a abrir sin robar el foco a la pantalla que se acaba de cargar.
        if (!_enRutaPantallaCompleta && await modulo.InvokeAsync<bool>("estaAbierto"))
        {
            _accionPendiente = AccionTrasRender.MarcarAbiertoSinFoco;
            AsistenteIaService.Abrir();
        }
        else if (_enRutaPantallaCompleta)
        {
            await modulo.InvokeVoidAsync("marcarAbierto", false);
        }
    }

    /// <summary>El textarea crece hasta 120 px y Enter no añade línea (vega.js). Se prepara cada vez que aparece uno nuevo.</summary>
    private async Task PrepararCampoAsync()
    {
        if (_modulo is null || !Visible || _verBorradores || string.IsNullOrEmpty(_campo.Id) || _campo.Id == _campoPreparado)
            return;

        _campoPreparado = _campo.Id;
        if (_campoJs is not null)
        {
            await _campoJs.InvokeVoidAsync("dispose");
            await _campoJs.DisposeAsync();
        }
        _campoJs = await _modulo.InvokeAsync<IJSObjectReference>("prepararCampo", _campo);
    }

    /// <summary>Ctrl/Cmd+I con el foco en cualquier parte (vega.js): abre o pliega Vega.</summary>
    [JSInvokable]
    public Task AlternarDesdeJs()
    {
        if (Disponibilidad.Alguna && _papelAdmiteElAsistente && !PantallaCompleta && !_enRutaPantallaCompleta)
            AsistenteIaService.Alternar();
        return Task.CompletedTask;
    }

    private void AlCambiarVega()
    {
        if (_desechado) return;

        _ = InvokeAsync(async () =>
        {
            // Tanto el panel como la pantalla completa conservan su propia lista de borradores.
            if (_versionConversacion != AsistenteIaService.VersionConversacion)
            {
                _versionConversacion = AsistenteIaService.VersionConversacion;
                VaciarCampo();
                _verBorradores = false;
                _borradores = null;
                _mensajeError = null;
            }

            var abierto = AsistenteIaService.Abierto;
            if (!PantallaCompleta && abierto != _abiertoReflejado)
            {
                _abiertoReflejado = abierto;
                if (_accionPendiente != AccionTrasRender.MarcarAbiertoSinFoco)
                    _accionPendiente = abierto ? AccionTrasRender.MarcarAbiertoYEnfocarCampo : AccionTrasRender.MarcarPlegadoYEnfocarBoton;
                // El campo se vuelve a crear al abrir: enseña el borrador que quedó, para que
                // Enter nunca envíe un texto que la persona no ve en la caja.
                if (abierto)
                    _valorMostrado = _pregunta;
                StateHasChanged();
                if (abierto && !_empresaCargada)
                {
                    await CargarEmpresaAsync();
                    StateHasChanged();
                }
                return;
            }
            StateHasChanged();
        });
    }

    private void AlCambiarDeRuta(object? sender, LocationChangedEventArgs e)
    {
        var enPantalla = Vega.EsPantallaCompleta(NavigationManager.ToBaseRelativePath(e.Location));
        if (enPantalla == _enRutaPantallaCompleta) return;
        _ = InvokeAsync(async () =>
        {
            _enRutaPantallaCompleta = enPantalla;
            // En la pantalla completa no hay panel: el contenido no se estrecha por él.
            if (enPantalla && _modulo is not null)
                await _modulo.InvokeVoidAsync("marcarAbierto", false);
            else if (!enPantalla && AsistenteIaService.Abierto)
            {
                _accionPendiente = AccionTrasRender.MarcarAbiertoSinFoco;
                _valorMostrado = _pregunta;
            }
            StateHasChanged();
        });
    }

    /// <summary>
    /// La Empresa gestionada actual, la misma que enseña el selector del menú. Cambiar de
    /// Empresa es un POST con recarga completa; si el Tenant efectivo cambia dentro del
    /// circuito (revocación), <see cref="TenantEfectivoCambiado"/> la manda leer de nuevo.
    /// Si el circuito habló en otro Tenant, ese hilo no se enseña aquí.
    /// </summary>
    private async Task CargarEmpresaAsync()
    {
        if (_empresaCargada) return;
        _empresaCargada = true;

        var tenantEfectivo = TenantActual.TenantId;
        ClienteAutorizadoDto? empresa;
        try
        {
            var autorizados = await Mediator.Send(new ObtenerClientesAutorizadosQuery { ParaTenantActivo = true });
            empresa = ClientesAutorizados.Activo(autorizados, tenantEfectivo);
        }
        catch (Exception excepcion) when (excepcion is not OperationCanceledException)
        {
            // La pastilla solo informa: sin ella Vega sigue funcionando, y cada consulta y
            // cada escritura resuelven el Tenant por su cuenta (nunca desde esta coordenada).
            empresa = null;
        }

        // Si el Tenant efectivo cambió durante la lectura, lo leído es del anterior: ni se
        // pinta ni vuelve a atar la conversación a él (el pintado siguiente la ata al vigente).
        if (TenantActual.TenantId != tenantEfectivo)
        {
            _empresaCargada = false;
            return;
        }

        TenantEfectivoCambiado();
        _empresa = empresa;
        _empresaCargada = true;
    }

    private void Plegar() => AsistenteIaService.Plegar();

    private void NuevaConversacion()
    {
        AsistenteIaService.NuevaConversacion();
        _accionPendiente = AccionTrasRender.Ninguna;
    }

    /// <summary>Esc pliega Vega si el foco está dentro del panel (no en la pantalla completa).</summary>
    private Task ManejarTeclaPanelAsync(KeyboardEventArgs e)
    {
        if (e.Key == "Escape")
            PlegarPorEscape();
        return Task.CompletedTask;
    }

    /// <summary>
    /// También desde los botones del plan (Confirmar, Descartar, chips de Tenant), que detienen
    /// la propagación del teclado para que su Enter no confirme dos veces: su Esc llega por aquí.
    /// </summary>
    private void PlegarPorEscape()
    {
        if (!PantallaCompleta)
            AsistenteIaService.Plegar();
    }

    /// <summary>
    /// Modo en el que se escribe. Por defecto, el agente si está disponible en este
    /// entorno; si no, las consultas. Nunca <see cref="ModoAsistente.Gestion"/> sin
    /// agente: el modo elegido se descarta si la configuración no lo permite.
    /// </summary>
    private ModoAsistente Modo =>
        _modoElegido is { } elegido && ModoPermitido(elegido)
            ? elegido
            : Disponibilidad.AgenteDisponible ? ModoAsistente.Gestion : ModoAsistente.Preguntar;

    private bool EnModoGestion => Modo == ModoAsistente.Gestion;

    /// <summary>Los modos con backend en este entorno, en el orden de la bienvenida: un ejemplo por modo.</summary>
    private IEnumerable<ModoAsistente> ModosDisponibles =>
        new[] { ModoAsistente.Gestion, ModoAsistente.Preguntar }.Where(ModoPermitido);

    // Claves literales y completas: así las comprueba LocalizacionRecursosYRegistroTests.
    private string NombreModo(ModoAsistente modo) =>
        modo == ModoAsistente.Gestion ? Textos["Modo_Operativo"] : Textos["Modo_ConsultaPrl"];

    private string TooltipModo(ModoAsistente modo) =>
        modo == ModoAsistente.Gestion ? Textos["ModoTooltip_Operativo"] : Textos["ModoTooltip_ConsultaPrl"];

    private string ResumenModo(ModoAsistente modo) =>
        modo == ModoAsistente.Gestion ? Textos["ModoResumen_Operativo"] : Textos["ModoResumen_ConsultaPrl"];

    private string EjemploModo(ModoAsistente modo) =>
        modo == ModoAsistente.Gestion ? Textos["Ejemplo_Operativo"] : Textos["Ejemplo_ConsultaPrl"];

    private static string IconoModo(ModoAsistente modo) => modo == ModoAsistente.Gestion ? "pulso" : "roles";

    /// <summary>Iniciales de la Empresa para la pastilla: las dos primeras palabras con letra.</summary>
    private static string Iniciales(string nombre) =>
        string.Concat(nombre.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => char.IsLetter(p[0]))
            .Take(2)
            .Select(p => char.ToUpperInvariant(p[0])));

    private string TextoSinRespuestaSegura => _empresa is { } empresa
        ? Textos["SinRespuestaSegura", empresa.Nombre]
        : Textos["SinRespuestaSeguraSinEmpresa"];

    /// <summary>
    /// Día de negocio (Europe/Madrid) de la última actualización, con el formato único
    /// dd/MM/yyyy (vale igual para es-ES y ca-ES; el formato corto de la cultura daba «2/10/2026»).
    /// </summary>
    private static string FechaDeBorrador(DateTime instanteUtc) =>
        DiaDeNegocio.De(instanteUtc).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);

    private bool ModoPermitido(ModoAsistente modo) => modo == ModoAsistente.Gestion
        ? Disponibilidad.AgenteDisponible
        : Disponibilidad.PreguntasDisponibles;

    private void CambiarModo(ModoAsistente modo)
    {
        _modoElegido = modo;
        _mensajeError = null;
    }

    private async Task EnviarEjemploAsync(ModoAsistente modo)
    {
        CambiarModo(modo);
        _pregunta = EjemploModo(modo);
        await EnviarAsync();
    }

    private void VaciarCampo()
    {
        _pregunta = string.Empty;
        _valorMostrado = string.Empty;
        _versionCampo++;
    }

    private async Task EnviarAsync()
    {
        var texto = _pregunta.Trim();
        if (texto.Length == 0 || _enviando || _sesionPrivilegiada) return;

        // Si el Tenant efectivo cambió, el hilo anterior ya se ha vaciado y este texto tampoco
        // sale: se escribió viendo otra Empresa. Se queda en la caja para revisarlo.
        if (TenantEfectivoCambiado()) return;
        var tenant = TenantActual.TenantId;
        var conversacion = AsistenteIaService.VersionConversacion;
        var modo = Modo;

        _mensajeError = null;
        Hilo.Add(new EntradaHilo(TipoEntradaHilo.Usuario, texto));
        VaciarCampo();
        _enviando = true;
        StateHasChanged();
        if (_modulo is not null)
            await _modulo.InvokeVoidAsync("reajustarCampo", _campo);

        try
        {
            // El viaje al navegador también tarda: si el Tenant cambió en él, el texto vuelve a la caja y no sale.
            if (VolvioDeOtroTenant(tenant))
            {
                _pregunta = texto;
                _valorMostrado = texto;
                return;
            }

            if (conversacion != AsistenteIaService.VersionConversacion) return;

            // Un cambio de modo durante el reajuste se aplica al siguiente envío.
            if (modo == ModoAsistente.Gestion)
                await EnviarOrdenAsync(texto, tenant, conversacion);
            else
                await EnviarPreguntaAsync(texto, tenant, conversacion);
        }
        catch (ValidationException ex)
        {
            if (conversacion == AsistenteIaService.VersionConversacion)
                _mensajeError = string.Join(" ", ex.Errors.Select(e => e.ErrorMessage));
        }
        finally
        {
            _enviando = false;
            await DevolverFocoAlCampoAsync();
        }
    }

    /// <summary>
    /// Tras enviar, el campo es otro y ha estado deshabilitado: recupera el foco si nadie lo tiene (vega.js). Quien
    /// se ha puesto a escribir en otro sitio lo conserva, y un plan recién llegado se lo queda en «Confirmar».
    /// </summary>
    private async Task DevolverFocoAlCampoAsync()
    {
        if (_desechado || _modulo is null || !Visible || _verBorradores) return;

        StateHasChanged();
        try
        {
            await _modulo.InvokeVoidAsync("enfocarSiEstaLibre", _campo, false);
        }
        catch (JSDisconnectedException)
        {
            // El circuito se cerró mientras se esperaba la respuesta: no hay campo al que volver.
        }
    }

    /// <summary>
    /// La guarda al volver de una llamada que tarda. No basta con <see cref="TenantEfectivoCambiado"/>:
    /// un pintado en mitad de la llamada ya pudo atar la conversación al Tenant nuevo, y entonces
    /// lo que vuelve (del Tenant en el que se pidió) se pintaría en el nuevo. Por eso se compara
    /// además con el Tenant de la petición. El operador | (no ||) hace que la comprobación del
    /// hilo corra siempre.
    /// </summary>
    private bool VolvioDeOtroTenant(Guid? tenantDeLaPeticion) =>
        TenantEfectivoCambiado() | TenantActual.TenantId != tenantDeLaPeticion;

    private async Task EnviarPreguntaAsync(string texto, Guid? tenant, int conversacion)
    {
        var historial = AsistenteIaService.Historial;
        var pregunta = new MensajeChatDto(RolMensajeChat.Usuario, texto);
        historial.Add(pregunta);

        Result<string> resultado;
        try
        {
            resultado = await Mediator.Send(new PreguntarAlAsistenteQuery(historial.ToList()));
        }
        catch
        {
            // Una pregunta rechazada (validación, error del servicio) no es un turno de la conversación.
            QuitarPregunta(historial, pregunta);
            throw;
        }

        // Solo la conversación que hizo la pregunta puede incorporar la respuesta al historial.
        if (VolvioDeOtroTenant(tenant) || conversacion != AsistenteIaService.VersionConversacion) return;

        if (resultado.EsExitoso)
        {
            historial.Add(new MensajeChatDto(RolMensajeChat.Asistente, resultado.Valor));
            Hilo.Add(new EntradaHilo(TipoEntradaHilo.Asistente, resultado.Valor, Modo: ModoAsistente.Preguntar));
        }
        else
        {
            // No se agrega al historial que se manda a la API — un mensaje de
            // error no es un turno de conversación real y confundiría al
            // modelo si se le reenviara como si el asistente lo hubiera dicho.
            // Por la misma razón, la pregunta rechazada (cuota, instrucción, proveedor) tampoco se
            // conserva: si no, se reenviaría con la pregunta siguiente.
            QuitarPregunta(historial, pregunta);
            _mensajeError = resultado.Error.Mensaje;
        }
    }

    /// <summary>
    /// Quita la pregunta concreta (por referencia, no una igual escrita antes). Si el historial ya se
    /// vació por un cambio de Tenant efectivo, no hay nada que quitar.
    /// </summary>
    private static void QuitarPregunta(List<MensajeChatDto> historial, MensajeChatDto pregunta)
    {
        var indice = historial.FindLastIndex(m => ReferenceEquals(m, pregunta));
        if (indice >= 0) historial.RemoveAt(indice);
    }

    /// <summary>
    /// Una orden de gestión. Primero se abre la Tarea del asistente, y solo si esa
    /// escritura está autorizada (roles de escritura, ninguna Sesión Privilegiada) el
    /// texto llega al proveedor: sin autorización para guardar el plan, no hay plan que
    /// pedir. Si el motor no propone nada (error o no entendido), la Tarea se descarta:
    /// no queda un borrador sin plan en el historial.
    /// </summary>
    private async Task EnviarOrdenAsync(string texto, Guid? tenant, int conversacion)
    {
        var creada = await Mediator.Send(new CrearTareaAsistenteCommand(texto, EnmascaradorIdentificadores.Enmascarar(texto).Texto));
        if (creada.EsFallido)
        {
            if (conversacion == AsistenteIaService.VersionConversacion)
                _mensajeError = creada.Error.Mensaje;
            return;
        }

        // Cada vuelta de una llamada que tarda puede encontrar otro Tenant efectivo: entonces no
        // se pide el plan al proveedor ni se pinta nada (la Tarea, del Tenant anterior, queda
        // como borrador de ese Tenant, donde el servidor la sigue protegiendo por RLS).
        if (VolvioDeOtroTenant(tenant)) return;

        // La orden ya enviada termina de guardarse o descartarse como borrador.
        // Solo la conversación que la inició recibe el plan, los avisos o los errores.
        var tareaId = creada.Valor;
        var propuesta = await Mediator.Send(new ProponerPlanDeTareaAsistenteCommand(tareaId));

        if (VolvioDeOtroTenant(tenant)) return;

        if (propuesta.EsFallido)
        {
            await Mediator.Send(new DescartarTareaAsistenteCommand(tareaId));
            if (conversacion == AsistenteIaService.VersionConversacion)
                _mensajeError = propuesta.Error.Mensaje;
            return;
        }

        if (propuesta.Valor.Situacion != SituacionPlan.Propuesto)
        {
            await Mediator.Send(new DescartarTareaAsistenteCommand(tareaId));
            if (VolvioDeOtroTenant(tenant) || conversacion != AsistenteIaService.VersionConversacion) return;
            Hilo.Add(new EntradaHilo(TipoEntradaHilo.Aviso, TextoSinRespuestaSegura, Modo: ModoAsistente.Gestion));
            return;
        }

        var vista = new VistaPlanAsistente { TextoOrden = texto, Plan = propuesta.Valor, TareaId = tareaId };
        try
        {
            vista.Cartera = (await Mediator.Send(new ObtenerCandidatosAsistenteQuery([]))).Tenants;
        }
        catch (Exception excepcion) when (excepcion is not OperationCanceledException)
        {
            // La lista de Tenants solo sirve para cambiar el destino: sin ella el plan sigue siendo el que el motor propuso.
            vista.Cartera = [];
        }

        await GuardarPlanAsync(vista);
        if (VolvioDeOtroTenant(tenant) || conversacion != AsistenteIaService.VersionConversacion) return;
        Hilo.Add(new EntradaHilo(TipoEntradaHilo.Plan, texto, vista, ModoAsistente.Gestion));
    }

    private string MensajeErrorPlan(Error error) =>
        error.Codigo == ConcurrenciaOptimista.CodigoConflicto ? Textos["Plan_Conflicto"] : error.Mensaje;

    /// <summary>Guarda (o sustituye) el plan en la Tarea y lee la versión que la persona tiene delante.</summary>
    private async Task GuardarPlanAsync(VistaPlanAsistente vista)
    {
        vista.ErrorGuardado = null;
        vista.Version = null;

        var guardado = await Mediator.Send(new GuardarPlanTareaAsistenteCommand(
            vista.TareaId!.Value, PlanPropuestoATareaAsistente.APasos(vista.Plan), AsistidoPorIa: true));
        if (guardado.EsFallido)
        {
            vista.ErrorGuardado = MensajeErrorPlan(guardado.Error);
            return;
        }

        var tarea = await Mediator.Send(new ObtenerTareaAsistenteQuery(vista.TareaId.Value));
        if (tarea.EsFallido)
        {
            vista.ErrorGuardado = tarea.Error.Mensaje;
            return;
        }

        vista.Version = tarea.Valor.Version;
        await PrepararEdicionAsync(vista);
    }

    /// <summary>
    /// Deja el plan listo para completarlo a mano en el Tenant de la pantalla: carga las
    /// opciones de la cartera y se queda solo con los valores de Vega que están entre
    /// ellas. Si Vega no pudo decidir el Tenant (situación «Elegir»), el de la pantalla es
    /// el de serie y el plan se normaliza con él; uno mezclado, discrepante o distinto de
    /// la pantalla se resuelve primero con el selector de Tenant.
    /// </summary>
    private async Task PrepararEdicionAsync(VistaPlanAsistente vista)
    {
        vista.TenantPantalla = TenantActual.TenantId;
        vista.AvisoEdicion = null;
        vista.Opciones = null;
        vista.Valores.Clear();
        if (!vista.Plan.Ejecutable || vista.Plan.OrdenId is not { } ordenId) return;

        var destino = vista.Plan.Destino;
        var porElegir = destino is { Situacion: SituacionTenantDestino.Elegir };
        if (!porElegir && !(destino is { Situacion: SituacionTenantDestino.Unico } && vista.Plan.DestinoEsLaPantalla)) return;

        var opciones = await Mediator.Send(new ObtenerOpcionesPlanAsistenteQuery(ordenId));
        if (opciones.Tenant is null)
        {
            vista.AvisoEdicion = Textos["Plan_SinEmpresaGestionada"];
            return;
        }

        vista.Opciones = opciones;
        var descartado = false;
        foreach (var valor in PlanPropuestoATareaAsistente.Valores(vista.Plan))
        {
            var deLaCartera = valor switch
            {
                { Id: { } id } => opciones.Buscar(valor.Campo, id) is not null,
                { Ids: { } ids } => ids.All(i => opciones.Buscar(valor.Campo, i) is not null),
                _ => true,
            };
            if (deLaCartera) vista.Valores[valor.Campo] = valor;
            else descartado = true;
        }

        if (porElegir || descartado)
            await CompletarAsync(vista, valorNuevo: null);
    }

    /// <summary>
    /// La persona cambia un dato del plan. Se revisa y se guarda en el servidor
    /// (<see cref="CompletarPlanTareaAsistenteCommand"/>, sin IA); el plan que vuelve es el
    /// que manda, con sus avisos. Si se rechaza, el dato se queda como estaba.
    /// </summary>
    private async Task CompletarAsync(VistaPlanAsistente vista, ValorDatoPlanDto? valorNuevo)
    {
        if (vista.TareaId is null || vista.Version is null || TenantEfectivoCambiado()) return;

        var valores = new Dictionary<string, ValorDatoPlanDto>(vista.Valores, StringComparer.Ordinal);
        if (valorNuevo is not null)
        {
            if (valorNuevo.Completo || valorNuevo.Trabajador is not null) valores[valorNuevo.Campo] = valorNuevo;
            else valores.Remove(valorNuevo.Campo);
        }

        vista.ErrorGuardado = null;
        var resultado = await Mediator.Send(new CompletarPlanTareaAsistenteCommand(
            vista.TareaId.Value, vista.Version.Value, vista.Plan.ConfianzaOrden, valores.Values.ToList()));
        if (resultado.EsFallido)
        {
            vista.ErrorGuardado = MensajeErrorPlan(resultado.Error);
            if (valorNuevo is not null) vista.Rechazar(valorNuevo.Campo);
            return;
        }

        vista.Plan = resultado.Valor.Plan;
        vista.Version = resultado.Valor.Version;
        vista.Valores.Clear();
        foreach (var dato in vista.Plan.Datos.Where(d => d.Valor is not null))
            vista.Valores[dato.Campo] = dato.Valor!;
    }

    /// <summary>
    /// Reserva el plan para una operación de esta instancia (<see cref="VistaPlanAsistente.EmpezarOperacion"/>) y avisa
    /// a la otra, que enseña el mismo plan, para que deshabilite sus controles.
    /// </summary>
    private bool EmpezarOperacion(VistaPlanAsistente vista, EstadoVistaPlan estadoRequerido)
    {
        if (_enviando || !vista.EmpezarOperacion(estadoRequerido)) return false;

        _enviando = true;
        AsistenteIaService.Notificar();
        return true;
    }

    /// <summary>Libera el plan y avisa a la otra instancia, que lo pinta como ha quedado.</summary>
    private void TerminarOperacion(VistaPlanAsistente vista)
    {
        _enviando = false;
        vista.TerminarOperacion();
        AsistenteIaService.Notificar();
    }

    private async Task CambiarDatoAsync(VistaPlanAsistente vista, ValorDatoPlanDto valor)
    {
        if (!vista.Editable || !EmpezarOperacion(vista, EstadoVistaPlan.Propuesto))
        {
            vista.DescartarCambio(valor.Campo);
            return;
        }

        try
        {
            await CompletarAsync(vista, valor);
        }
        finally
        {
            TerminarOperacion(vista);
        }
    }

    /// <summary>
    /// El Enter. Confirma el plan en la Tarea del asistente y, a continuación, Vega lo
    /// ejecuta paso a paso por los Commands del catálogo, con su autorización
    /// (<see cref="EjecutarPlanTareaAsistenteCommand"/>).
    /// </summary>
    private async Task ConfirmarAsync(VistaPlanAsistente vista)
    {
        if (!vista.PuedeConfirmar || TenantEfectivoCambiado() || !EmpezarOperacion(vista, EstadoVistaPlan.Propuesto)) return;

        try
        {
            vista.ErrorGuardado = null;
            var resultado = await Mediator.Send(new ConfirmarPlanTareaAsistenteCommand(vista.TareaId!.Value, vista.Version!.Value));
            if (resultado.EsFallido)
            {
                vista.ErrorGuardado = MensajeErrorPlan(resultado.Error);
                return;
            }

            vista.Estado = EstadoVistaPlan.Confirmado;
            await EjecutarPlanAsync(vista);
        }
        finally
        {
            TerminarOperacion(vista);
        }
    }

    private async Task EjecutarPlanAsync(VistaPlanAsistente vista)
    {
        if (vista.TareaId is null || TenantEfectivoCambiado()) return;

        vista.ErrorGuardado = null;
        var ejecucion = await Mediator.Send(new EjecutarPlanTareaAsistenteCommand(vista.TareaId.Value));
        if (ejecucion.EsFallido)
            vista.ErrorGuardado = ejecucion.Error.Mensaje;
        else
            vista.Ejecucion = ejecucion.Valor;
    }

    /// <summary>Vuelve a ejecutar los pasos que fallaron o quedaron sin hacer; los hechos no se repiten.</summary>
    private async Task ReintentarAsync(VistaPlanAsistente vista)
    {
        if (!EmpezarOperacion(vista, EstadoVistaPlan.Confirmado)) return;

        try
        {
            await EjecutarPlanAsync(vista);
        }
        finally
        {
            TerminarOperacion(vista);
        }
    }

    private async Task DescartarPlanAsync(VistaPlanAsistente vista)
    {
        if (!vista.PuedeDescartar || TenantEfectivoCambiado() || !EmpezarOperacion(vista, EstadoVistaPlan.Propuesto)) return;

        try
        {
            var resultado = await Mediator.Send(new DescartarTareaAsistenteCommand(vista.TareaId!.Value, VersionVista: vista.Version));
            if (resultado.EsExitoso)
                vista.Estado = EstadoVistaPlan.Descartado;
            else
                vista.ErrorGuardado = MensajeErrorPlan(resultado.Error);
        }
        finally
        {
            TerminarOperacion(vista);
        }
    }

    /// <summary>
    /// El Gestor CAE fija a mano el Tenant en el que se ejecutaría. Es una coordenada:
    /// el motor vuelve a comprobar que sea de su cartera y con instrucción de IA vigente
    /// antes de proponer, y el plan nuevo sustituye al anterior en la misma Tarea. Si no
    /// puede proponerlo, el plan anterior se queda como estaba y se dice por qué.
    /// </summary>
    private async Task ElegirTenantAsync(VistaPlanAsistente vista, Guid tenantId)
    {
        if (TenantEfectivoCambiado()) return;
        if (vista.TareaId is null || !EmpezarOperacion(vista, EstadoVistaPlan.Propuesto))
        {
            vista.DescartarCambio(VistaPlanAsistente.ControlTenant);
            return;
        }

        try
        {
            vista.ErrorGuardado = null;
            var propuesta = await Mediator.Send(new ProponerPlanDeTareaAsistenteCommand(vista.TareaId.Value, tenantId));
            if (propuesta.EsFallido)
            {
                vista.ErrorGuardado = propuesta.Error.Mensaje;
                vista.Rechazar(VistaPlanAsistente.ControlTenant);
            }
            else if (propuesta.Valor.Situacion != SituacionPlan.Propuesto)
            {
                vista.ErrorGuardado = Textos["OrdenNoEntendida"];
                vista.Rechazar(VistaPlanAsistente.ControlTenant);
            }
            else
            {
                vista.Plan = propuesta.Valor;
                // El plan nuevo puede no quedar en el Tenant elegido (mezcla, discrepancia): el desplegable se
                // vuelve a crear para marcar lo que dice el plan y no lo que se eligió.
                if (propuesta.Valor.Destino?.Tenant?.TenantId != tenantId)
                    vista.Rechazar(VistaPlanAsistente.ControlTenant);
                await GuardarPlanAsync(vista);
            }
        }
        finally
        {
            TerminarOperacion(vista);
        }
    }

    private async Task ManejarTeclaAsync(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs e)
    {
        if (e.Key != "Enter" || e.ShiftKey) return;

        // Con la caja vacía, Enter confirma el plan que espera al final del hilo.
        if (_pregunta.Trim().Length == 0
            && Hilo.LastOrDefault() is { Tipo: TipoEntradaHilo.Plan, Plan: { } pendiente }
            && pendiente.PuedeConfirmar)
        {
            await ConfirmarAsync(pendiente);
            return;
        }

        await EnviarAsync();
    }

    private async Task AlternarBorradoresAsync()
    {
        _verBorradores = !_verBorradores;
        _mensajeError = null;
        if (_verBorradores)
            await CargarBorradoresAsync();
        else
            _valorMostrado = _pregunta; // el campo vuelve a crearse: con el borrador a la vista
    }

    private async Task CargarBorradoresAsync()
    {
        _borradores = null;
        if (TenantEfectivoCambiado()) return;
        var tenant = TenantActual.TenantId;
        var conversacion = AsistenteIaService.VersionConversacion;

        var resultado = await Mediator.Send(new ListarTareasAsistenteQuery());
        if (conversacion != AsistenteIaService.VersionConversacion) return;

        // La lista es del Tenant en el que se pidió: si cambió mientras tanto, no se pinta.
        if (VolvioDeOtroTenant(tenant))
        {
            _borradores = null;
            _verBorradores = false;
            return;
        }

        if (resultado.EsExitoso)
            _borradores = resultado.Valor;
        else
        {
            _borradores = [];
            _mensajeError = resultado.Error.Mensaje;
        }
    }

    private bool _ejecutandoBorrador;

    /// <summary>
    /// Vuelve a ejecutar los pasos pendientes de un plan confirmado que ya no está en el hilo
    /// (recarga, otra conversación). El Command salta lo ya hecho y comprueba otra vez la
    /// cartera y el Tenant efectivo.
    /// </summary>
    private async Task ReintentarBorradorAsync(Guid tareaId)
    {
        if (_ejecutandoBorrador || TenantEfectivoCambiado()) return;
        _ejecutandoBorrador = true;
        _mensajeError = null;
        var conversacion = AsistenteIaService.VersionConversacion;
        try
        {
            var resultado = await Mediator.Send(new EjecutarPlanTareaAsistenteCommand(tareaId));
            if (conversacion != AsistenteIaService.VersionConversacion) return;
            if (resultado.EsFallido)
                _mensajeError = resultado.Error.Mensaje;
            else if (!resultado.Valor.Terminada)
                _mensajeError = resultado.Valor.Pasos.FirstOrDefault(p => p.Motivo is not null)?.Motivo
                    ?? Textos["Plan_EjecucionIncompleta"];
            await CargarBorradoresAsync();
        }
        finally
        {
            _ejecutandoBorrador = false;
        }
    }

    private bool _descartandoBorrador;

    private async Task DescartarBorradorAsync(ResumenTareaAsistenteDto borrador)
    {
        if (_descartandoBorrador || TenantEfectivoCambiado()) return;
        _descartandoBorrador = true;
        _mensajeError = null;
        var conversacion = AsistenteIaService.VersionConversacion;
        try
        {
            var resultado = await Mediator.Send(new DescartarTareaAsistenteCommand(borrador.Id, VersionVista: borrador.Version));
            if (conversacion != AsistenteIaService.VersionConversacion) return;
            if (resultado.EsFallido && resultado.Error.Codigo != ConcurrenciaOptimista.CodigoConflicto)
            {
                _mensajeError = resultado.Error.Mensaje;
                return;
            }

            if (resultado.EsFallido)
                _mensajeError = Textos["BorradoresConflicto"];
            else if (Hilo.FirstOrDefault(e => e.Plan?.TareaId == borrador.Id)?.Plan is { Estado: EstadoVistaPlan.Propuesto } vista)
            {
                vista.Estado = EstadoVistaPlan.Descartado;
                AsistenteIaService.Notificar();
            }
            await CargarBorradoresAsync();
        }
        finally
        {
            _descartandoBorrador = false;
        }
    }

    /// <summary>
    /// Markdown → HTML → sanitizador (esquemas http, https y mailto; sin
    /// img, script ni manejadores on*; enlaces con target=_blank y
    /// rel=noopener). Sin img a propósito: una imagen que el modelo pinte a
    /// instancias de una inyección de instrucciones es un canal de
    /// exfiltración (la URL de la imagen lleva lo que el atacante quiera).
    /// </summary>
    private MarkupString RenderizarMarkdown(string texto) =>
        new(Sanitizador.Sanear(Markdown.ToHtml(texto, PipelineMarkdown)));

    public void Dispose()
    {
        _desechado = true;
        AsistenteIaService.Cambio -= AlCambiarVega;
        NavigationManager.LocationChanged -= AlCambiarDeRuta;
        _ = DesecharJsAsync();
    }

    private async Task DesecharJsAsync()
    {
        try
        {
            if (_suscripcionAtajo is not null) await _suscripcionAtajo.InvokeVoidAsync("dispose");
            if (_campoJs is not null)
            {
                await _campoJs.InvokeVoidAsync("dispose");
                await _campoJs.DisposeAsync();
            }
            if (_modulo is not null) await _modulo.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
            // Circuito cerrado: el navegador ya soltó los manejadores.
        }
        _referenciaDotNet?.Dispose();
    }
}
