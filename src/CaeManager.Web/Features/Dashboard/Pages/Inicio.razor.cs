using CaeManager.Domain.Common;
using System.Globalization;
using System.Security.Claims;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaAgrupada;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Common;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionesSinRespuesta;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Features.Bandeja;
using CaeManager.Web.Features.Comunicaciones;
using CaeManager.Web.Features.Documentos.Recursos;
using CaeManager.Web.Services;
using CaeManager.Web.Services.Autorizacion;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Dashboard.Pages;

/// <summary>
/// Inicio (SCREEN 01 de la auditoría de producto 2026-08-16, Parte XV) —
/// sustituye al Dashboard anterior en "/" (Dashboard.razor(.cs/.css)
/// eliminados). Trae dos piezas que el Dashboard antiguo no tenía:
/// "Requiere atención" agrupado por situación
/// (<see cref="ObtenerBandejaAgrupadaQuery"/>, hallazgo P-03) y "Pendiente
/// por plataforma" (<see cref="ObtenerPendientePorPlataformaQuery"/>,
/// hallazgo P-04).
/// </summary>
public partial class Inicio : CaeManager.Web.Components.PaginaInteractiva, IDisposable
{
    private const int MaximoGruposAtencion = 5;
    private const int MaximoVisitasProximas = 3;

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthenticationStateProvider { get; set; } = default!;
    [Inject] private IAuthorizationService AutorizacionDePaginas { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ActividadUsuarioService ActividadUsuario { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = default!;
    [Inject] private IServiceProvider ServiciosMiTrabajo { get; set; } = default!;
    [Inject] private IEnumerable<ComponenteDeInicio> ComponentesRegistrados { get; set; } = default!;

    /// <summary>
    /// Mi trabajo oculto para la demo (<see cref="MiTrabajoVisibilidad"/>): Inicio no ofrece ninguna de sus
    /// salidas hacia Mi trabajo («Ver todo en Mi trabajo», el enlace del Inicio de cartera y el del aviso de
    /// «sin cartera en este contexto»).
    /// </summary>
    private bool MiTrabajoOculto => CaeManager.Web.Components.Layout.MiTrabajoVisibilidad.EstaOculto(ServiciosMiTrabajo);

    /// <summary>
    /// La cola agregada de toda la cartera (Mi trabajo con más de un Tenant
    /// autorizado). Ya no es un destino de aterrizaje: desde 2026-10-21 la
    /// pantalla al entrar es Inicio para todos (antes D-2 llevaba aquí al Gestor
    /// CAE de un Operador CAE externo tras iniciar sesión). Solo es la salida
    /// «Ver todo en Mi trabajo» y la del Inicio de cartera.
    /// </summary>
    public const string RutaMiTrabajo = "/mi-trabajo";

    /// <summary>
    /// Roles de cuenta que autoriza la página Mi trabajo (<c>MiTrabajo.razor</c>,
    /// atributo <c>Authorize</c>). Solo se lleva allí a quien puede abrirla: un
    /// rol Consulta con cartera en otro Tenant acabaría en «acceso denegado».
    /// </summary>
    private static readonly string[] RolesMiTrabajo =
        [Roles.Administrador, Roles.DireccionCae, Roles.CoordinadorCae, Roles.GestorCae];

    private KpisDashboardDto? _kpis;

    /// <summary>D-15: el aviso de alcance cero no remite al Coordinador CAE a «tu Coordinador CAE» (es él).</summary>
    private bool _esCoordinadorCae;

    /// <summary>
    /// El Context Workspace activo no tiene cartera del usuario, pero algún otro
    /// Tenant propietario autorizado sí. Solo se calcula cuando Inicio iba a
    /// decir «Sin cartera asignada».
    /// </summary>
    private bool _carteraEnOtroTenant;

    /// <summary>
    /// El Context Workspace activo es el Tenant de origen del Operador CAE (su
    /// propia organización). Con <see cref="_carteraEnOtroTenant"/>, Inicio no
    /// dice «sin cartera»: enseña la cartera (<see cref="_empresasGestionadas"/>).
    /// </summary>
    private bool _activoEsOrigen;

    /// <summary>
    /// Empresas gestionadas con Asignación de Cartera de quien mira, fuera del
    /// Tenant de origen y del activo: las filas del Inicio de cartera. Salen de la
    /// visión de cartera (<see cref="ObtenerKpisGlobalesQuery"/>), calculada
    /// Tenant a Tenant con su propio alcance y su RLS.
    /// </summary>
    private IReadOnlyList<ClienteRiesgoDto> _empresasGestionadas = [];
    private BandejaAgrupadaDto? _bandejaAgrupada;

    /// <summary>
    /// Destino de «Ver todo en Mi trabajo»: el mismo que el enlace «Mi trabajo» del
    /// menú lateral (<c>CatalogoMenuLateral</c>, <c>RutaPorContexto</c>) — la cola
    /// agregada de toda la cartera con más de un Tenant autorizado, <c>/bandeja</c>
    /// con uno solo. Antes apuntaba fijo a <c>/bandeja</c> y el Gestor CAE
    /// multi-Tenant salía de Inicio a una cola distinta de la del menú.
    /// </summary>
    private string _rutaVerTodoMiTrabajo = RutaBandeja;
    private const string RutaBandeja = "/bandeja";

    /// <summary>
    /// Destino de cada fila de «Próximamente»: la página de esa Visita
    /// (<c>VisitaDetalle.razor</c>). El enlace de la celda y el clic de la fila
    /// leen el mismo método para que no puedan divergir.
    /// </summary>
    private static string RutaVisita(Guid visitaId) => $"/visitas/{visitaId}";

    /// <summary>
    /// Quien mira cumple la política de la página de la Visita
    /// (<see cref="PoliticasFichas360.Visita"/>). Sin ella, la fila no enlaza: un
    /// rol Cliente acabaría en «acceso denegado».
    /// </summary>
    private bool _abreFichaDeVisita;

    private void AbrirVisita(Guid visitaId)
    {
        if (_abreFichaDeVisita)
            NavigationManager.NavigateTo(RutaVisita(visitaId));
    }
    private IReadOnlyList<PendientePorPlataformaDto> _pendientePorPlataforma = [];
    private bool _hayTrabajoPendiente;

    // El porcentaje documental no acredita que se haya terminado el trabajo pendiente (decisión Outbound 3).
    // Se oculta el 100 %, en vez de inventar un porcentaje, si hay trabajo por atender. Un vencimiento próximo no lo es: la
    // cola lo deja fuera a propósito (ObtenerBandejaGestorQuery), el anillo lo cuenta como al día y el cierre de «Requiere
    // atención» lo anuncia como «Próximo vencimiento» bajo «Nada pendiente ahora mismo»; contarlo aquí hacía que el anillo
    // dijera «Hay pendientes» justo debajo, en un Tenant beneficiario con todo al día.
    private bool CumplimientoCompletoConPendientes => _kpis is { TasaCumplimientoDocumental: 100 } k
        && (k.TienePendientesDocumentales || k.CentrosBloqueados > 0 || k.TrabajadoresBloqueados > 0
            || k.DocumentosVencidos > 0 || k.DocumentosUrgentes > 0
            || k.DocumentosSinConfirmar > 0 || k.VisitasUrgentes > 0
            || _pendientePorPlataforma.Any(p => p.PendientesDeSubir > 0 || p.Rechazadas > 0)
            || _hayTrabajoPendiente
            || _sinRespuesta.Count > 0);
    private IReadOnlyList<ItemBandejaDto> _queLlegoSinVer = [];
    private IReadOnlyList<VisitaListaDto> _proximamente = [];
    private ProximoVencimientoDto? _proximoVencimiento;
    private PulsoEquipoDto? _pulso;
    private IReadOnlyList<ReclamacionSinRespuestaDto> _sinRespuesta = [];
    private string? _nombrePila;
    private bool _error;
    private PerfilVocabularioTenant _perfilVocabulario = PerfilVocabularioTenant.ClienteDirecto;

    /// <summary>
    /// Instante en que terminó la carga que pintó lo que se está viendo. El
    /// mockup pone «Última actualización 09:12» junto a «Pendiente por
    /// plataforma»; aquí sube a la cabecera porque la pantalla entera se carga
    /// de una vez y el mismo minuto repetido por sección no es información
    /// nueva. Local, no UTC: es una hora que el Gestor CAE compara con su reloj.
    /// </summary>
    private DateTime? _actualizadoA;

    /// <summary>
    /// Corte de «qué llegó sin ver» (<see cref="ActividadUsuarioService"/>):
    /// la última actividad registrada ANTES de esta interacción. Se guarda para
    /// poder decir desde cuándo se cuenta, en vez de un «desde ayer» que el dato
    /// no sostiene — la ausencia puede ser de una hora o de una semana.
    /// </summary>
    private DateTime? _sinVerDesdeUtc;

    /// <summary>
    /// Se cancela al salir de la pantalla: las consultas en curso dejan de
    /// trabajar para nadie y ninguna respuesta tardía repinta un componente ya
    /// retirado. Mismo patrón que «Mi trabajo» (<c>/bandeja</c>), Empresas y
    /// DeteccionTrabajadores.
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    /// <summary>
    /// Número de la última carga. Cada carga captura el suyo ANTES del
    /// <c>await</c> y, al volver, solo escribe estado si sigue siendo la
    /// vigente. Sin esto, dos «Reintentar» seguidos dejaban que la respuesta
    /// lenta de la carga superada pisara el dashboard ya pintado, y que su fallo
    /// encendiera el estado de error de una carga que había ido bien.
    /// </summary>
    private int _cargaVigente;

    public void Dispose()
    {
        if (_desechado)
            return;

        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();
    }

    /// <summary>La respuesta es de la pregunta vigente y la pantalla sigue viva.</summary>
    private bool EsVigente(int carga) => !_desechado && carga == _cargaVigente;

    /// <summary>
    /// Consultora gestiona la CAE de varias Empresas contratistas bajo un
    /// mismo Cliente titular — "Requiere atención" necesita el nivel
    /// Empresa→Trabajador para no mezclarlas en una sola lista. ClienteDirecto
    /// ("empresa final", DDL-072) ES la Empresa: ese nivel sería redundante,
    /// solo Trabajador.
    /// </summary>
    private bool AgruparPorEmpresa => _perfilVocabulario == PerfilVocabularioTenant.Consultora;

    // "Requiere atención" reutiliza la Bandeja del gestor — visible a todos
    // los roles salvo Cliente.
    private bool _mostrarRequiereAtencion;

    // «Reclamado y sin respuesta» es historial de reclamaciones: solo lo leen los roles de
    // RolesComunicaciones.LecturaReclamaciones (decisión 2026-11-14). Consulta conserva el resto
    // de «Requiere atención»; ni se le pinta el bloque ni se le pregunta al servidor, que además
    // le devuelve vacío.
    private bool _mostrarReclamadoSinRespuesta;

    /// <summary>
    /// Marca de un solo uso que añade el inicio de sesión
    /// (<c>RedireccionLocal.DestinoTrasLogin</c>). Desde 2026-10-21 no cambia lo
    /// que se ve —la pantalla al entrar es Inicio para todos, ya no Mi trabajo
    /// (D-2 retirado)—: Inicio solo la consume y la quita de la URL.
    /// </summary>
    [SupplyParameterFromQuery(Name = CaeManager.Web.Components.Account.RedireccionLocal.ParametroAterrizaje)]
    private string? Desde { get; set; }

    private bool _aterrizaTrasLogin;

    protected override Task OnInitializedAsync()
    {
        _aterrizaTrasLogin = string.Equals(Desde,
            CaeManager.Web.Components.Account.RedireccionLocal.ValorAterrizajeLogin, StringComparison.Ordinal);
        return CargarAsync();
    }

    /// <summary>
    /// El nombre de pila se resuelve aparte, tras el primer render, y NO
    /// dentro de CargarAsync. La consulta entra por MediatR y comparte la
    /// puerta de acceso a datos con los demás componentes del circuito.
    /// </summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _desechado) return;

        // El token se lee ANTES del await, como en CargarAsync. Si la pantalla
        // se retira mientras se resuelve la autenticación, Dispose ya desechó
        // el CancellationTokenSource y leer _ciclo.Token después lanzaría
        // ObjectDisposedException, que aquí no recoge nadie: salir de Inicio
        // durante la carga del saludo dejaba un error en el circuito. Cancel()
        // corre antes que Dispose(), así que el token capturado llega ya
        // cancelado y la puerta corta sola.
        var token = _ciclo.Token;

        try
        {
            await ResolverSaludoAsync(token);
        }
        catch (OperationCanceledException)
        {
            // La pantalla se retiró mientras se resolvía el saludo. No hay nada
            // que pintar ni nada que avisar: el saludo sin nombre de pila es un
            // estado válido, no un fallo.
        }
    }

    private async Task ResolverSaludoAsync(CancellationToken token)
    {
        var estadoAutenticacion = await AuthenticationStateProvider.GetAuthenticationStateAsync();

        // Primero el nombre que ya trae la sesión (TenantClaimsPrincipalFactory): no lee la base, así que no depende de la
        // carrera con el resto del shell por el DbContext del circuito. La cuenta solo se relee para un ticket emitido antes
        // de que existiera ese claim.
        var nombreDelTicket = estadoAutenticacion.User.FindFirst(
            CaeManager.Infrastructure.Identity.TenantClaimsPrincipalFactory.TipoClaimNombreCompleto)?.Value;
        var nombrePila = nombreDelTicket is { Length: > 0 } ? NombreDePila(nombreDelTicket) : await ResolverNombreDeCuentaAsync();

        async Task<string?> ResolverNombreDeCuentaAsync()
        {
            var id = estadoAutenticacion.User.FindFirstValue(ClaimTypes.NameIdentifier);
            NombreCuentaDto? usuario;
            try
            {
                usuario = id is null ? null : await Mediator.Send(new ObtenerNombreCuentaQuery(Guid.Parse(id)), token);
            }
            catch (LecturaPrivilegiadaNoRegistradaException)
            {
                // Bajo una Sesión Privilegiada cuya lectura no quedó registrada (issue #2001) el
                // nombre no se sirve: el saludo sin nombre de pila es un estado válido, y el
                // circuito no se rompe por un saludo.
                usuario = null;
            }
            // Identity.Name es el email de acceso (mismo dato que usa el enlace "Mi
            // firma" del topbar), no un nombre para mostrar; NombreCompleto es el
            // campo real (mismo origen que PestanaHistorial usa para "quién hizo
            // esto"). Sin NombreCompleto, se omite el nombre del saludo en vez de
            // caer en el email — "Buenos días, refri.gestorcae1@..." es peor que no
            // personalizar. Solo el nombre de pila, como en el mockup ("Buenos días,
            // Marta") — el nombre completo en un saludo de cabecera lee como un formulario.
            return usuario?.NombreCompleto is { Length: > 0 } nombreCompleto ? NombreDePila(nombreCompleto) : null;
        }

        if (_desechado)
            return;

        if (nombrePila != _nombrePila)
        {
            _nombrePila = nombrePila;
            StateHasChanged();
        }
    }

    private static string? NombreDePila(string nombreCompleto) =>
        nombreCompleto.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

    private string Saludo => _nombrePila is { Length: > 0 }
        ? $"{SaludoBase}, {_nombrePila}"
        : SaludoBase;

    private static string SaludoBase => DiaDeNegocio.AhoraEnHoraPeninsular().Hour switch
    {
        < 12 => "Buenos días",
        < 20 => "Buenas tardes",
        _ => "Buenas noches"
    };

    private async Task CargarAsync()
    {
        if (_desechado)
            return;

        var carga = ++_cargaVigente;

        _error = false;
        _kpis = null;
        StateHasChanged();

        // Estado local de esta carga: nada se publica en los campos de la
        // pantalla hasta comprobar que esta sigue siendo la carga vigente. Una
        // carga superada que escribiera a medida que avanza dejaría el
        // dashboard mezclando dos respuestas distintas.
        var token = _ciclo.Token;
        BandejaAgrupadaDto? bandeja = null;
        IReadOnlyList<PendientePorPlataformaDto> plataformas = [];
        var hayTrabajoPendiente = false;
        IReadOnlyList<ItemBandejaDto> sinVer = [];
        DateTime? sinVerDesde = null;
        IReadOnlyList<VisitaListaDto> proximamente = [];
        var abreFichaDeVisita = false;
        ProximoVencimientoDto? proximoVencimiento = null;
        PulsoEquipoDto? pulso = null;
        IReadOnlyList<ReclamacionSinRespuestaDto> sinRespuesta = [];
        var carteraEnOtroTenant = false;
        var activoEsOrigen = false;
        IReadOnlyList<ClienteRiesgoDto> empresasGestionadas = [];
        var rutaVerTodoMiTrabajo = RutaBandeja;

        try
        {
            var estadoAutenticacion = await AuthenticationStateProvider.GetAuthenticationStateAsync();
            var mostrarRequiereAtencion = !estadoAutenticacion.User.IsInRole(Roles.Cliente);
            var mostrarReclamadoSinRespuesta = mostrarRequiereAtencion
                && RolesComunicaciones.LecturaReclamaciones.Split(',').Any(estadoAutenticacion.User.IsInRole);
            _esCoordinadorCae = estadoAutenticacion.User.IsInRole(Roles.CoordinadorCae);
            var perfilVocabulario = await Mediator.Send(new ObtenerPerfilVocabularioActualQuery(), token);

            var kpis = await Mediator.Send(new ObtenerKpisDashboardQuery(), token);

            if (kpis.SinCarteraAsignada && RolesMiTrabajo.Any(estadoAutenticacion.User.IsInRole))
            {
                // Decisión 2026-10-21: la pantalla al entrar es Inicio, también para el
                // Gestor CAE (o Coordinador CAE) de un Operador CAE externo. Ya no se
                // salta a Mi trabajo (D-2 retirado): en su propia organización, Inicio
                // enseña la cartera que opera en vez de un «sin cartera» vacío.
                (empresasGestionadas, activoEsOrigen) = await ResolverCarteraEnOtrosTenantsAsync(token);
                carteraEnOtroTenant = empresasGestionadas.Count > 0;
            }

            if (!kpis.SinCarteraAsignada)
            {
                var visitas = await Mediator.Send(new ObtenerVisitasQuery(
                    Busqueda: null, SoloActivas: true, NotificadoCliente: null, TamanoPagina: MaximoVisitasProximas), token);
                proximamente = visitas.Elementos;
                abreFichaDeVisita = proximamente.Count > 0
                    && (await AutorizacionDePaginas.AuthorizeAsync(estadoAutenticacion.User, PoliticasFichas360.Visita)).Succeeded;

                plataformas = await Mediator.Send(new ObtenerPendientePorPlataformaQuery(), token);

                if (mostrarRequiereAtencion)
                {
                    bandeja = await Mediator.Send(new ObtenerBandejaAgrupadaQuery(), token);
                    var todosLosItems = bandeja.Grupos.SelectMany(g => g.Items).Concat(bandeja.SinGrupo).ToList();
                    hayTrabajoPendiente = todosLosItems.Count > 0;

                    // Resuelto una única vez por circuito en MainLayout — aquí solo se lee el
                    // resultado ya cacheado (Project-Hydra-Negocio/tecnico/docs/blueprints/OPERATIONAL-HOME.md § 6, DDL-068).
                    var (ausente, desde) = await ActividadUsuario.RegistrarYEvaluarAsync(RendererInfo.IsInteractive, token);
                    if (ausente && desde is { } desdeValor)
                    {
                        sinVer = [.. todosLosItems.Where(i => i.CreadaEnUtc > desdeValor)];
                        sinVerDesde = desdeValor;
                    }

                    // El próximo vencimiento solo aporta algo cuando la cola ya está vacía.
                    if (todosLosItems.Count == 0)
                        proximoVencimiento = await Mediator.Send(new ObtenerProximoVencimientoQuery(), token);

                    // Solo si el enlace se va a pintar (hay cola) y la cuenta puede abrir
                    // Mi trabajo: un rol sin acceso a /mi-trabajo acabaría en «acceso denegado».
                    if (todosLosItems.Count > 0 && RolesMiTrabajo.Any(estadoAutenticacion.User.IsInRole))
                    {
                        var autorizados = await Mediator.Send(new ObtenerClientesAutorizadosQuery(), token);
                        if (autorizados.Count > 1)
                            rutaVerTodoMiTrabajo = RutaMiTrabajo;
                    }

                    pulso = await Mediator.Send(new ObtenerPulsoEquipoQuery(), token);
                    if (mostrarReclamadoSinRespuesta)
                        sinRespuesta = await Mediator.Send(new ObtenerReclamacionesSinRespuestaQuery(), token);
                }
            }

            if (!EsVigente(carga))
                return;

            _mostrarRequiereAtencion = mostrarRequiereAtencion;
            _mostrarReclamadoSinRespuesta = mostrarReclamadoSinRespuesta;
            _perfilVocabulario = perfilVocabulario;
            _kpis = kpis;
            _carteraEnOtroTenant = carteraEnOtroTenant;
            _activoEsOrigen = activoEsOrigen;
            _empresasGestionadas = empresasGestionadas;
            _bandejaAgrupada = bandeja;
            _rutaVerTodoMiTrabajo = rutaVerTodoMiTrabajo;
            _pendientePorPlataforma = plataformas;
            _hayTrabajoPendiente = hayTrabajoPendiente;
            _queLlegoSinVer = sinVer;
            _sinVerDesdeUtc = sinVerDesde;
            _proximamente = proximamente;
            _abreFichaDeVisita = abreFichaDeVisita;
            _proximoVencimiento = proximoVencimiento;
            _pulso = pulso;
            _sinRespuesta = sinRespuesta;
            _actualizadoA = DiaDeNegocio.AhoraEnHoraPeninsular();
        }
        catch (Exception) when (!EsVigente(carga))
        {
            // Una carga superada que falla no es un error de la vigente: no
            // puede tapar su resultado con el estado de error.
        }
        catch (Exception)
        {
            _error = true;
        }
        finally
        {
            // Fuera del catch a propósito: la limpieza de la URL no puede acabar
            // convertida en el estado de error de la pantalla.
            if (EsVigente(carga))
            {
                StateHasChanged();

                // La marca es de un solo uso: se quita de la URL. Solo en
                // interactivo: durante el prerenderizado no hay JS y la URL aún la
                // necesita el circuito interactivo.
                if (_aterrizaTrasLogin && RendererInfo.IsInteractive)
                {
                    // Antes del await: otra carga (Reintentar, cambio de Tenant)
                    // no repite la limpieza.
                    _aterrizaTrasLogin = false;
                    await QuitarMarcaDeLaUrlAsync(token);
                }
            }
        }
    }

    /// <summary>
    /// Quita la marca <c>?desde=login</c> de la URL visible con
    /// <c>history.replaceState</c>, NO con <c>NavigationManager.NavigateTo</c>: esa
    /// navegación emitía un <c>LocationChanged</c> tardío que cerraba el selector de
    /// empresa (<c>SelectorClienteActivo</c> cierra su panel en cada cambio de
    /// ubicación) y podía pisar el envío de su formulario. Consecuencia: el
    /// <c>NavigationManager.Uri</c> del circuito conserva <c>/?desde=login</c> hasta la
    /// siguiente navegación real. Para <see cref="Desde"/> es inocuo (solo se lee al
    /// inicializar), pero no para quien más lea ese <c>Uri</c>: los selectores de idioma
    /// y de vista de MainLayout lo toman al inicializarse como <c>returnUrl</c> de su
    /// POST, y por eso los endpoints de esos POST redirigen con
    /// <c>RedireccionLocal.SanearParaVolver</c>, que descarta la marca. Quitarla de la
    /// barra es cosmético: si el JS no está (circuito cerrado, sin interactividad,
    /// módulo no servido), la marca simplemente se queda en la URL.
    /// </summary>
    private async Task QuitarMarcaDeLaUrlAsync(CancellationToken token)
    {
        try
        {
            await using var modulo = await JsRuntime.InvokeAsync<IJSObjectReference>(
                "import", token, "./js/marca-aterrizaje.js");
            await modulo.InvokeVoidAsync("quitarMarca", token,
                CaeManager.Web.Components.Account.RedireccionLocal.ParametroAterrizaje,
                CaeManager.Web.Components.Account.RedireccionLocal.ValorAterrizajeLogin);
        }
        catch (Exception ex) when (ex is JSDisconnectedException or OperationCanceledException
                                       or InvalidOperationException or JSException)
        {
            // El circuito se cerró, la pantalla se retiró o el JS no está disponible
            // en este punto del ciclo de vida: no hay nada que limpiar ni a quién avisar.
        }
    }

    /// <summary>
    /// Las Empresas gestionadas (Tenants propietarios autorizados distintos del de
    /// origen y del activo) donde el usuario tiene Asignación de Cartera, y si el
    /// Context Workspace activo es su Tenant de origen. Sin consulta nueva ni cruce
    /// de Tenants propio: la lista de Tenants autorizados es
    /// <see cref="ObtenerClientesAutorizadosQuery"/> (la misma que recorre Mi
    /// trabajo Gen2) y las cifras y el «sin cartera» por Tenant son los de
    /// <see cref="ObtenerKpisGlobalesQuery"/>, que calcula cada Tenant con su
    /// propio alcance y su RLS, sellado por <c>AmbitoTenantExplicito</c>. El
    /// Tenant de origen no cuenta: Mi trabajo no lo enseña
    /// (<c>MiTrabajoVista</c>), y la cartera es lo que el Operador CAE opera
    /// fuera de su organización. Lo caro (la visión de cartera entera) solo corre
    /// si hay algún Tenant además del de origen.
    /// </summary>
    private async Task<(IReadOnlyList<ClienteRiesgoDto> Empresas, bool ActivoEsOrigen)> ResolverCarteraEnOtrosTenantsAsync(
        CancellationToken token)
    {
        var autorizados = await Mediator.Send(new ObtenerClientesAutorizadosQuery(), token);
        var origen = autorizados.Where(t => t.EsOrigen).Select(t => t.TenantId).ToHashSet();
        var activoEsOrigen = TenantActual.TenantId is { } activo && origen.Contains(activo);

        if (autorizados.All(t => t.EsOrigen))
            return ([], activoEsOrigen);

        var vision = await Mediator.Send(new ObtenerKpisGlobalesQuery(), token);
        var empresas = vision.ClientesConMasRiesgo
            .Where(t => !origen.Contains(t.TenantId) && t.TenantId != TenantActual.TenantId && !t.SinCarteraAsignada)
            .ToList();

        return (empresas, activoEsOrigen);
    }

    /// <summary>
    /// Pista de «Vigentes»: reparte el resto de los Documentos de Trabajador medidos por conformidad, con la única definición
    /// de <see cref="CaeManager.Domain.Documentos.CumplimientoDocumental"/>. Vigentes + «por vencer o sin caducidad» = el «al día»
    /// del anillo, y + «no al día» = su denominador (<see cref="KpisDashboardDto.Fraccion"/>). La pista escribe la suma y el
    /// total («+7 … = 18 al día · 15 de 33 no al día»): con solo los sumandos, «Vigentes 11 · 7 más al día · 15 no al día» no
    /// se leía como una cuenta (revisión 1:1 del 2026-11-09). Antes
    /// se repartía por cercanía a la fecha («vencidos o por vencer», «sin confirmar o sin caducidad») y cada parte mezclaba
    /// documentos al día con otros que no lo están.
    /// </summary>
    private string? PistaVigentes
    {
        get
        {
            if (_kpis is null) return null;
            var fraccion = _kpis.Fraccion;
            var masAlDia = fraccion.AlDia - _kpis.DocumentosVigentes;
            var noAlDia = fraccion.Requeridos - fraccion.AlDia;
            var partes = new List<string>();
            if (masAlDia > 0)
                partes.Add(Textos["KpiVigentesAlDia", masAlDia.ToString("N0"), fraccion.AlDia.ToString("N0")].Value);
            if (noAlDia > 0)
                partes.Add(Textos["KpiVigentesNoAlDia", noAlDia.ToString("N0"), fraccion.Requeridos.ToString("N0")].Value);
            return partes.Count == 0 ? null : string.Join(" · ", partes);
        }
    }

    /// <summary>
    /// «Desglosar por Cliente» solo con más de un Cliente empresarial en el alcance: con uno —siempre el caso del usuario de
    /// Cliente empresarial— el desglose repetiría la misma cifra y además lleva a un informe que ese rol no puede abrir.
    /// </summary>
    private bool MostrarDesglosePorCliente => _kpis is { ClientesEmpresarialesEnAlcance: > 1 };

    /// <summary>
    /// Todo lo que el panel resume está a cero <b>y</b> nada espera en las colas:
    /// ni trabajadores, centros, documentos ni visitas, ni cola de atención, ni
    /// plataformas pendientes, ni reclamaciones sin respuesta. Solo entonces se
    /// cambia el panel por una explicación; si cualquiera de esas fuentes trae
    /// algo, el panel se pinta entero aunque el resto sea cero — decir «no hay
    /// datos» sobre un contexto que sí los tiene sería peor que los ceros.
    /// Es lo que ve, p. ej., un Operador CAE en su propio Tenant, donde todo el
    /// contenido vive en los Tenants propietarios que opera por delegación.
    /// Un pendiente declarado por un módulo también es algo que enseñar.
    /// </summary>
    private bool SinNingunDatoEnEsteContexto =>
        _kpis is { } k
        && PendientesDeModulos.Declarados.Count == 0
        && k.TrabajadoresActivos == 0 && k.Centros == 0
        && k.DocumentosVigentes == 0 && k.DocumentosVencidos == 0
        && k.DocumentosUrgentes == 0 && k.DocumentosProximos == 0
        && !k.TienePendientesDocumentales && k.DocumentosEmpresaProximos == 0
        && k.VisitasProgramadas == 0 && k.VisitasUrgentes == 0
        && _queLlegoSinVer.Count == 0 && _pendientePorPlataforma.Count == 0
        && _sinRespuesta.Count == 0 && _proximamente.Count == 0
        && (_bandejaAgrupada is null
            || (_bandejaAgrupada.Grupos.Count == 0 && _bandejaAgrupada.SinGrupo.Count == 0));

    /// <summary>
    /// Aviso bajo el anillo cuando la consulta de KPI cuenta Trabajadores bloqueados
    /// (<see cref="KpisDashboardDto.TrabajadoresBloqueados"/>, regla de acceso por Centro): «Bloqueado» es un estado del
    /// Trabajador, y el porcentaje mide documentos vigentes, no acceso.
    /// </summary>
    private string TextoTrabajadoresBloqueadosKpi => _kpis is not { TrabajadoresBloqueados: > 0 } k ? string.Empty
        : k.TrabajadoresBloqueados == 1
            ? Textos["TrabajadoresBloqueadosKpiUno"]
            : Textos["TrabajadoresBloqueadosKpiVarios", k.TrabajadoresBloqueados];

    /// <summary>
    /// Aviso bajo el anillo cuando la consulta de KPI cuenta Centros de Trabajo con bloqueo de la plataforma del Cliente
    /// empresarial (<see cref="KpisDashboardDto.CentrosBloqueados"/>, D-7): es lo único que aún marca «Bloqueado» al Centro.
    /// </summary>
    private string TextoCentrosBloqueadosKpi => _kpis is not { CentrosBloqueados: > 0 } k ? string.Empty
        : k.CentrosBloqueados == 1
            ? Textos["CentrosBloqueadosKpiUno"]
            : Textos["CentrosBloqueadosKpiVarios", k.CentrosBloqueados];

    private PendientesDeInicio? _pendientesDeModulos;

    /// <summary>Lo que declaran los componentes de los módulos (<see cref="ComponenteDeInicio"/>) a partir de su propia lectura.</summary>
    private PendientesDeInicio PendientesDeModulos => _pendientesDeModulos ??= new(() => _ = InvokeAsync(StateHasChanged));

    /// <summary>
    /// Un módulo puede tener trabajo que la cola no cuenta y todavía no lo ha dicho: sin circuito interactivo sus componentes no
    /// se montan, y con él tardan en responder. Mientras tanto el Inicio no afirma ni «nada pendiente» ni «sin datos».
    /// </summary>
    private bool ModulosSinResponder =>
        PendientesDeModulos.SinRespuesta || !RendererInfo.IsInteractive && ComponentesRegistrados.Any();

    private string TextoCierreAtencion => ConProximoVencimiento("Nada pendiente ahora mismo.");

    private string ConProximoVencimiento(string texto) =>
        _proximoVencimiento is { } proximo
            ? $"{texto} Próximo vencimiento: {proximo.TipoDocumentoNombre} de {proximo.TrabajadorNombre}, el {proximo.FechaVencimiento:dd/MM/yyyy}{TextoCentros(proximo)} ({TextoDias(proximo.DiasRestantes)})."
            : texto;

    // Si la fecha la pone un Centro de Trabajo, la frase lo nombra: no es la que está escrita en el documento.
    private static string TextoCentros(ProximoVencimientoDto proximo) =>
        proximo.Adelanto is { } adelanto ? $" {TextosVencimientoEnCentros.Resumen(adelanto)}" : string.Empty;

    private static string TextoDias(int dias) => dias switch
    {
        0 => "hoy",
        1 => "en 1 día",
        _ => $"en {dias} días"
    };

    // ------------------------------------------------ cabecera y subtítulos

    private string? PistaVisitas
    {
        get
        {
            if (_proximamente.Count == 0) return null;
            // SoloActivas incluye las que terminan hoy y las que empiezan más adelante.
            var inicio = _proximamente[0].FechaInicio;
            var fecha = inicio.ToString("dd/MM", CultureInfo.CurrentCulture);
            return inicio <= DiaDeNegocio.Hoy()
                ? Textos["VisitaEnCursoDesde", fecha].Value
                : Textos["VisitaProximaEl", fecha].Value;
        }
    }

    /// <summary>
    /// «Viernes, 16 de agosto» del mockup. La aplicación fija es-ES en
    /// Program.cs, así que el nombre del día sale ya en español; solo hay que
    /// subir la inicial, porque el formato de la cultura lo escribe en
    /// minúscula.
    /// </summary>
    private static string FechaDeHoy
    {
        get
        {
            var texto = DiaDeNegocio.Hoy().ToString("dddd, d 'de' MMMM", CultureInfo.CurrentCulture);
            return texto.Length == 0 ? texto : char.ToUpper(texto[0], CultureInfo.CurrentCulture) + texto[1..];
        }
    }

    /// <summary>
    /// El mockup pone en la cabecera «Recuentos calculados en tiempo real». No
    /// se copia: esta pantalla no refresca sola, lee una vez al entrar, y
    /// prometer tiempo real haría que un dashboard de hace media hora pareciera
    /// de ahora. Se dice la hora de la lectura, que es lo que el propio mockup
    /// afirma unas secciones más abajo («Última actualización 09:12») y lo único
    /// que el código sostiene.
    /// </summary>
    private string? TextoActualizado =>
        _actualizadoA is { } instante ? $"Actualizado a las {instante:HH:mm}" : null;

    /// <summary>
    /// «3 nuevos desde ayer» del mockup, dicho sobre el corte real: el punto de
    /// corte lo fija la última actividad registrada del usuario
    /// (<see cref="ActividadUsuarioService"/>), que pudo ser hace una hora o
    /// hace una semana — «desde ayer» sería una afirmación que el dato no
    /// sostiene.
    /// </summary>
    private string ResumenQueLlegoSinVer
    {
        get
        {
            var cuantos = _queLlegoSinVer.Count;
            var cabeza = cuantos == 1 ? "1 nuevo" : $"{cuantos} nuevos";
            return _sinVerDesdeUtc is { } desde
                ? $"{cabeza} desde el {DiaDeNegocio.EnHoraPeninsular(desde):dd/MM} a las {DiaDeNegocio.EnHoraPeninsular(desde):HH:mm}"
                : cabeza;
        }
    }

    /// <summary>
    /// «5 grupos · 2 bloquean acceso» del mockup. Cuenta sobre los grupos que
    /// devuelve la consulta, no sobre los <see cref="MaximoGruposAtencion"/> que
    /// caben en pantalla: la consulta trae la cola entera, así que el número es
    /// el de verdad y el enlace «Ver todo en Mi trabajo» es la salida al resto.
    /// El «bloquean acceso» usa el mismo criterio que el badge de cada tarjeta
    /// (<see cref="TipoItemBandejaUi.BloqueaAccesoDeVerdad"/>) — si contara todo
    /// <c>BloqueaAcceso</c>, la cabecera diría que hay Centros cerrados mientras
    /// ninguna tarjeta de debajo lo dice.
    /// </summary>
    private string? ResumenAtencion
    {
        get
        {
            if (_bandejaAgrupada is not { } bandeja) return null;

            var grupos = bandeja.Grupos.Count;
            if (grupos == 0) return null;

            var bloquean = bandeja.Grupos.Count(TipoItemBandejaUi.BloqueaAccesoDeVerdad);
            var textoGrupos = grupos == 1 ? "1 grupo" : $"{grupos} grupos";

            return bloquean == 0
                ? textoGrupos
                : $"{textoGrupos} · {(bloquean == 1 ? "1 bloquea acceso" : $"{bloquean} bloquean acceso")}";
        }
    }
}
