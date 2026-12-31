using System.Globalization;
using System.Security.Claims;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Empresas.Queries.BuscarEmpresaPorCif;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones.ApoyoCartera;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Commands.DesignarGestorCaePrincipal;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.CorregirCorreoCuentaPendiente;
using CaeManager.Application.Usuarios.Commands.CrearUsuario;
using CaeManager.Application.Usuarios.Commands.DesbloquearCuentaUsuario;
using CaeManager.Application.Usuarios.Commands.EditarUsuario;
using CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.RestablecerSegundoFactor;
using CaeManager.Application.Usuarios.Queries.ObtenerCarteraDeGestorCae;
using CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;
using CaeManager.Application.Usuarios.Queries.ObtenerResponsabilidadesDeGestorCae;
using CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;
using CaeManager.Application.Usuarios.Queries.ObtenerEmpresasAsignablesEnAlta;
using CaeManager.Application.Usuarios.Queries.ObtenerRolesNoAsignables;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Web.Features.Usuarios.Recursos;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace CaeManager.Web.Features.Usuarios.Pages;

/// <summary>
/// <paramref name="EsOperadorDelegado"/> no es un dato nuevo: sale del mismo
/// diccionario que ya decide qué rol se muestra (ver CargarAsync). Se expone
/// aparte porque la lista necesita distinguir visualmente "este rol es el de
/// una asignación de otra organización" de "este es su rol propio" — sin él,
/// las dos filas se ven idénticas y el rol delegado parece nativo.
/// </summary>
/// <param name="PendienteActivacion">
/// Sin contraseña todavía: nunca llegó a usar el enlace de activación (o el
/// correo no llegó — ver <see cref="Usuarios.ReenviarCredencialesAsync"/>).
/// Distinta de <paramref name="Activo"/>: una cuenta puede estar activa
/// (sin bloquear) y aun así pendiente de que alguien complete el alta.
/// </param>
/// <param name="DosFactoresActivo">
/// Si la cuenta tiene la verificación en dos pasos activada. Solo decide si se
/// ofrece «Restablecer verificación en dos pasos» (P0-8); quién puede hacerlo lo
/// decide <c>RestablecerSegundoFactorCommand</c>.
/// </param>
/// <param name="Avatar">Clave del avatar elegido por esa persona (<c>CatalogoAvatares</c>), o <c>null</c>: iniciales.</param>
/// <param name="UltimaActividadUtc">
/// Última interacción autenticada de la cuenta (<c>ApplicationUser.UltimaActividadUtc</c>), que la cabecera de la ficha de
/// edición enseña como «Último acceso». <c>null</c>: nunca ha entrado.
/// </param>
/// <param name="BloqueadaTemporalmente">
/// Bloqueada unos minutos por intentos fallidos (contraseña o código de verificación) al cargar la lista; la cuenta sigue <paramref name="Activo"/>. Solo de
/// cuentas propias: la de un Operador Delegado se gobierna en su organización.
/// </param>
public record UsuarioListaDto(
    Guid Id, string Email, string NombreCompleto, string Rol, bool Activo, bool EsOperadorDelegado,
    bool PendienteActivacion, AlcanceUsuarioDto Alcance, Guid Version, bool DosFactoresActivo = false, string? Avatar = null,
    DateTime? UltimaActividadUtc = null, bool BloqueadaTemporalmente = false);

/// <summary>
/// Qué alcanza una cuenta, ya resuelto a texto. Es presentación y por eso vive
/// aquí y no en el directorio: la misma cartera se lee distinto según el rol
/// —un Coordinador CAE alcanza lo de sus gestores, un usuario de portal solo su
/// propia empresa— y quien mira la lista necesita la respuesta, no los datos
/// para calcularla.
/// </summary>
/// <param name="EsAviso">
/// Alcance cero. No es un error de configuración necesariamente —una cuenta
/// recién creada todavía no tiene cartera— pero sí la explicación de por qué
/// esa persona abre el producto y no ve nada, que sin esta columna no está
/// escrita en ningún sitio.
/// </param>
public record AlcanceUsuarioDto(string Texto, bool EsAviso, string Explicacion);

public record CoordinadorDto(Guid Id, string NombreCompleto, string Email);

public partial class Usuarios : CaeManager.Web.Components.PaginaIntegrableConfiguracionBase, IDisposable
{
    public static readonly IReadOnlyList<string> ParametrosDeVista = ["q", "rol", "estado", "agrupar"];

    [Inject] private CaeManager.Web.Services.EnlacesPublicos EnlacesPublicos { get; set; } = default!;
    [Inject] private PuertaAccesoDatos PuertaAccesoDatos { get; set; } = default!;
    [Inject] private DirectorioUsuariosTenant DirectorioUsuarios { get; set; } = default!;
    [Inject] private ITenantActual TenantActual { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthenticationStateProvider { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosUsuarios> TextosUsuarios { get; set; } = default!;
    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IEmailService EmailService { get; set; } = default!;
    [Inject] private TimeProvider Reloj { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private ILogger<Usuarios> Logger { get; set; } = default!;
    [Inject] private Microsoft.JSInterop.IJSRuntime Js { get; set; } = default!;

    private int _tamanoPagina = 20;

    private IReadOnlyList<UsuarioListaDto> _usuarios = [];
    private bool _cargando = true;
    private bool _errorCarga;
    private Guid? _usuarioActualId;
    private UsuarioListaDto? _cuentaDerechos;

    /// <summary>
    /// Retirada de la pantalla. Cancela lo que esté en vuelo —la carga de la
    /// lista, la búsqueda de empresa por CIF— para que ninguna respuesta
    /// intente pintar sobre un componente que ya no está.
    /// </summary>
    private readonly CancellationTokenSource _ciclo = new();
    private bool _desechado;

    /// <summary>
    /// Qué carga es la vigente. Se captura antes del primer <c>await</c>: si
    /// mientras viajaba se pidió otra (reintento, recarga tras guardar), la
    /// respuesta vieja ya no describe lo que se ve y se descarta en vez de
    /// pisar la nueva. Mismo criterio que <see cref="_versionBusquedaCif"/>.
    /// </summary>
    private int _versionCarga;

    public void Dispose()
    {
        // Idempotente: Cancel() sobre un CancellationTokenSource ya desechado
        // lanza, y una segunda llamada a Dispose no es una hipótesis (el
        // anfitrión de pruebas de componente desecha además de quien lo pida
        // explícitamente).
        if (_desechado) return;

        _desechado = true;
        _ciclo.Cancel();
        _ciclo.Dispose();
        _busquedaCifCts?.Dispose();
        _busquedaCifCts = null;
    }

    /// <summary>
    /// El actor que edita, no el rol que se le asigna al usuario editado —
    /// esta página también la abre DireccionCae (mismo nivel de "ve todo el
    /// negocio"), pero DEC-36 (REC-099) dice específicamente "concedido
    /// explícitamente por otro Administrador". Decide además si el selector
    /// ofrece Administrador (<see cref="RolesOfrecidos"/>): desde el 2026-10-30
    /// solo un Administrador lo concede.
    /// </summary>
    private bool _usuarioActualEsAdministrador;
    private bool _mostrarGestionDeDerechos;

    /// <summary>
    /// Un Coordinador CAE (sin rol de Propiedad) abre /usuarios solo para «Asignar empresas» a su
    /// equipo. Presentación: lo que puede hacer lo decide Application, que le niega el resto.
    /// </summary>
    private bool _modoEquipo;

    private int _pagina = 1;

    private string _busqueda = string.Empty;
    private string _rolFiltro = string.Empty;
    private string _activacionFiltro = string.Empty;

    private static readonly IReadOnlyList<OpcionEstado> OpcionesRol =
        Roles.Todos.Select(rol => new OpcionEstado(rol, Roles.NombreVisible(rol))).ToList();

    private const string ActivacionActivos = "activos";
    private const string ActivacionDesactivados = "desactivados";

    /// <summary>
    /// El filtrado es en memoria a propósito: <see cref="CargarAsync"/> ya trae
    /// la lista entera de usuarios del tenant —son decenas, no miles— y la
    /// paginación también es de cliente. Llevarlo a consulta obligaría a
    /// rehacer una carga que no pasa por MediatR sino por el directorio de
    /// tenant, y no ganaría nada.
    ///
    /// <para>
    /// El rol que se compara es el de <see cref="UsuarioListaDto"/>, que para
    /// un Operador Delegado es el de su asignación aquí y no el de su
    /// organización de origen — filtrar por "Gestor CAE" tiene que devolver a
    /// quien opera como tal en esta organización, que es lo que la fila dice.
    /// </para>
    /// </summary>
    private IReadOnlyList<UsuarioListaDto> UsuariosFiltrados
    {
        get
        {
            IEnumerable<UsuarioListaDto> filtrados = _usuarios;

            if (!string.IsNullOrWhiteSpace(_busqueda))
            {
                var termino = _busqueda.Trim();
                filtrados = filtrados.Where(u => Contiene(u.NombreCompleto, termino) || Contiene(u.Email, termino));
            }

            if (!string.IsNullOrWhiteSpace(_rolFiltro))
                filtrados = filtrados.Where(u => u.Rol == _rolFiltro);

            if (!string.IsNullOrEmpty(_activacionFiltro))
                filtrados = filtrados.Where(u => _activacionFiltro.Split(',').Any(estado => PerteneceAlEstado(u, estado)));
            return filtrados.ToList();
        }
    }

    /// <summary>
    /// Ignora mayúsculas <b>y</b> acentos: quien teclea "martinez" espera
    /// encontrar a "Martínez". Con <c>OrdinalIgnoreCase</c> no lo encontraría y
    /// el fallo sería mudo — la lista sale vacía y parece que esa persona no
    /// existe, que es exactamente el error que lleva a crearla dos veces.
    ///
    /// <para>
    /// Público solo para poder probarlo: montar la página entera en bUnit
    /// exigiría registrar MediatR, Identity y el directorio de tenant para
    /// comprobar una función pura de dos cadenas.
    /// </para>
    /// </summary>
    public static bool Contiene(string texto, string termino) =>
        !string.IsNullOrEmpty(texto)
        && CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            texto, termino, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    /// <summary>
    /// DEC-36 (REC-099) dice "solo otro Administrador puede concederlo o
    /// revocarlo" — no "solo otro puede concederlo" con la revocación propia
    /// permitida. Un Administrador que se edita a sí mismo no puede cambiar
    /// su propio <see cref="ApplicationUser.PermisoConsultarAccesoDocumentosSensibles"/>
    /// en ninguna dirección, aunque técnicamente tenga el rol que la política
    /// exige: el permiso existe justamente para que nadie se audite a sí
    /// mismo sin que otro Administrador lo sepa, y permitir la autoconcesión
    /// —o la autorrevocación silenciosa, que borra el rastro de quién lo
    /// tenía— rompe esa separación de funciones por la vía más simple.
    ///
    /// <para>
    /// Solo se compara mientras <paramref name="rolNuevo"/> sigue siendo
    /// Administrador: si el rol cambia a otro distinto, el permiso se retira
    /// como consecuencia automática de dejar de ser Administrador (ver
    /// EditarUsuarioAsync), no como una revocación decidida por nadie —
    /// bloquear eso impediría a un Administrador cambiar su propio rol.
    /// </para>
    ///
    /// <para>
    /// Público solo para poder probarlo sin montar el componente entero —
    /// mismo motivo que <see cref="Contiene"/>.
    /// </para>
    /// </summary>
    public static bool EsAutogestionDelPermisoSensible(
        Guid idEditado, Guid? idActor, string rolNuevo, bool valorNuevo, bool valorActual) =>
        AutoridadSobreCuentas.EsAutogestionDelPermisoSensible(idEditado, idActor, rolNuevo, valorNuevo, valorActual);


    // Todo cambio de filtro vuelve a la página 1: si no, filtrar estando en la
    // página 3 deja la lista en una página que ya no existe y se ve vacía.
    private Task BuscarAsync(string valor)
    {
        _busqueda = valor;
        _pagina = 1;
        _idEnfocado = null;
        return ActualizarVistaListaAsync();
    }

    private Task FiltrarPorRolAsync(string valor)
    {
        _rolFiltro = valor;
        _pagina = 1;
        _idEnfocado = null;
        return ActualizarVistaListaAsync();
    }

    private Task LimpiarFiltrosAsync()
    {
        _busqueda = string.Empty;
        _rolFiltro = string.Empty;
        _activacionFiltro = string.Empty;
        _pagina = 1;
        _idEnfocado = null;
        return ActualizarVistaListaAsync();
    }

    private Task IrAPaginaAsync(int pagina)
    {
        _pagina = pagina;
        _idEnfocado = null;
        return Task.CompletedTask;
    }

    // H5 (docs/ux-audit/05-trabajadores-vehiculos.md): selector de tamaño de página, compartido por PaginadorSimple.razor.
    private Task CambiarTamanoPaginaAsync(int tamano)
    {
        _tamanoPagina = tamano;
        _pagina = 1;
        _idEnfocado = null;
        return Task.CompletedTask;
    }

    // ---- Atajos de lista j/k/Enter (I-13 de AUDITORIA-USUARIO-AVANZADO-POST-GEN2) ----

    /// <summary>
    /// Fila enfocada por teclado, dentro de la página visible. Todo cambio de
    /// vista —filtro o paginación— lo descarta: conservarlo devolvería el foco
    /// a una fila que el usuario ya no tiene delante.
    /// </summary>
    private Guid? _idEnfocado;

    private string ClaseFila(Guid id) => _idEnfocado == id ? "fila-enfocada" : string.Empty;

    /// <summary>
    /// "j"/"k" recorren la página visible y "Enter" abre la edición del usuario
    /// enfocado — la misma acción que "Editar" en su menú. No hay acciones en bloque.
    /// </summary>
    private async Task ManejarAtajoAsync(string tecla)
    {
        var visibles = UsuariosVisibles;
        if (visibles.Count == 0) return;

        var indice = -1;
        if (_idEnfocado is not null)
            for (var i = 0; i < visibles.Count; i++)
                if (visibles[i].Id == _idEnfocado) indice = i;

        switch (tecla)
        {
            case "j":
                _idEnfocado = visibles[Math.Min(indice + 1, visibles.Count - 1)].Id;
                break;
            case "k":
                _idEnfocado = visibles[indice <= 0 ? 0 : indice - 1].Id;
                break;
            case "Enter":
                if (indice >= 0)
                {
                    await AbrirEditarAsync(visibles[indice].Id);
                    return;
                }
                break;
        }

        StateHasChanged();
    }

    private bool _drawerVisible;
    private Guid? _editandoId;
    private string _email = string.Empty;
    private string _nombreCompleto = string.Empty;
    /// <summary>
    /// Debe coincidir con la vigencia configurada para
    /// DataProtectionTokenProviderOptions en AddInfrastructure: el correo se
    /// lo promete al usuario, y prometer una caducidad distinta de la real es
    /// peor que no prometer ninguna.
    /// </summary>
    private const int MinutosCaducidadActivacion = 60;

    /// <summary>
    /// El enlace del alta recién hecha, para que quien la hizo pueda
    /// entregarlo por otra vía si el correo no llega. Se limpia al cerrar o
    /// reabrir el formulario: no tiene por qué sobrevivir a la operación.
    /// </summary>
    private string? _enlaceActivacion;
    /// <summary>
    /// El rol elegido en el formulario. Un alta propone Consulta; la ficha de
    /// una cuenta sin rol abre vacía y no se guarda hasta que se elige uno.
    /// </summary>
    private string _rol = Roles.Consulta;

    /// <summary>
    /// El rol que la cuenta ya tenía al abrir su ficha; <c>null</c> en un alta y
    /// en una cuenta sin rol. Sirve para que el selector siga mostrando ese rol
    /// aunque ya no se pueda conceder en este Context Workspace (conservarlo no
    /// es concederlo) y, al editar, para saber si la cuenta no tenía ninguno.
    /// </summary>
    private string? _rolCargado;
    private Guid _versionCuenta;

    /// <summary>Mensaje del campo Rol: se guardó una cuenta sin elegirlo.</summary>
    private string? _errorRol;

    /// <summary>
    /// Roles que el selector no ofrece en el Context Workspace activo
    /// (<see cref="ObtenerRolesNoAsignablesQuery"/>): Administrador y Dirección
    /// CAE cuando el Context Workspace no es el Tenant de origen de quien
    /// actúa. Comodidad, no autoridad: la autoridad son
    /// <see cref="CrearUsuarioCommand"/> y <see cref="EditarUsuarioCommand"/>.
    /// </summary>
    private IReadOnlyList<string> _rolesNoAsignables = [];

    /// <summary>
    /// Además de <see cref="_rolesNoAsignables"/>, el selector no ofrece Administrador a
    /// quien no es Administrador (decisión del 2026-10-30: Dirección CAE no lo concede, ni
    /// a otra cuenta ni a sí misma). Salvo como rol que la cuenta ya tenía: conservarlo no
    /// es concederlo. Comodidad, no autoridad:
    /// <see cref="AutoridadSobreCuentas.VerificarConcesionDeAdministradorAsync"/> decide.
    /// </summary>
    private IEnumerable<string> RolesOfrecidos =>
        Roles.Todos.Where(rol => rol == _rolCargado
            || (!_rolesNoAsignables.Contains(rol) && (rol != Roles.Administrador || _usuarioActualEsAdministrador)));

    /// <summary>
    /// DEC-36 (REC-099): «permiso específico», no el rol Administrador a
    /// secas — solo se conserva al guardar si <see cref="_rol"/> sigue siendo
    /// Administrador (ver EditarUsuarioAsync/CrearUsuarioAsync), así que
    /// cambiar el rol de alguien lo retira automáticamente.
    /// </summary>
    private bool _permisoConsultarAccesoDocumentosSensibles;

    private bool _guardando;
    private string? _mensajeErrorFormulario;

    private IReadOnlyList<CoordinadorDto> _coordinadoresDisponibles = [];
    private string _coordinadorUsuarioId = string.Empty;

    /// <summary>
    /// Tenants beneficiarios que el alta de un Gestor CAE puede poner en su cartera
    /// (<see cref="ObtenerEmpresasAsignablesEnAltaQuery"/>) y los marcados. Comodidad:
    /// <see cref="CrearUsuarioCommand"/> vuelve a decidir cuáles son asignables.
    /// </summary>
    private IReadOnlyList<EmpresaAsignableEnAlta> _empresasAsignables = [];
    private readonly HashSet<Guid> _empresasCartera = [];

    private string _clienteCif = string.Empty;
    private EmpresaPorCifDto? _clienteEncontrado;
    private bool _buscandoCliente;

    protected override Task OnInitializedAsync() => CargarAsync();

    /// <summary>
    /// <c>protected</c> y no <c>private</c> para que una prueba de componente
    /// pueda pedir una segunda carga mientras la primera sigue en vuelo — la
    /// carrera que <see cref="_versionCarga"/> existe para resolver y que
    /// desde la interfaz no es alcanzable, porque durante la primera carga la
    /// pantalla solo muestra el esqueleto y no hay ningún control que pulsar.
    /// </summary>
    protected async Task CargarAsync()
    {
        var version = ++_versionCarga;
        var token = _ciclo.Token;

        _cargando = true;
        _errorCarga = false;
        StateHasChanged();

        try
        {
            var estadoAutenticacion = await AuthenticationStateProvider.GetAuthenticationStateAsync();
            var idClaim = estadoAutenticacion.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            _usuarioActualId = Guid.TryParse(idClaim, out var id) ? id : null;
            _usuarioActualEsAdministrador = estadoAutenticacion.User.IsInRole(Roles.Administrador);
            // Un Administrador del Operador CAE externo puede administrar cuentas por encargo.
            // D-3 reserva las concesiones al Administrador del Tenant propietario. La consulta y
            // los comandos vuelven a comprobar la autoridad en base de datos.
            _mostrarGestionDeDerechos = _usuarioActualEsAdministrador
                && Guid.TryParse(estadoAutenticacion.User.FindFirst(TenantClaimsPrincipalFactory.TipoClaimTenantId)?.Value, out var origen)
                && !RolesReservadosAlTenantDeOrigen.EsContextoCruzado(origen, TenantActual.TenantId);
            _modoEquipo = estadoAutenticacion.User.IsInRole(Roles.CoordinadorCae)
                && !estadoAutenticacion.User.IsInRole(Roles.Administrador)
                && !estadoAutenticacion.User.IsInRole(Roles.DireccionCae);

            if (_modoEquipo)
            {
                // Un Coordinador CAE solo ve a su equipo, y la lista sale ya filtrada de
                // Application: esta rama no lee a ningún otro usuario.
                var equipo = await Mediator.Send(new ObtenerEquipoDeCoordinadorQuery(), token);
                if (version != _versionCarga) return;
                _usuarios = equipo
                    .Select(m => new UsuarioListaDto(
                        m.Id, m.Email, m.NombreCompleto, Roles.GestorCae, m.Activo, false, m.PendienteActivacion,
                        new AlcanceUsuarioDto("—", false, string.Empty), Guid.Empty,
                        Avatar: m.Avatar))
                    .ToList();
                _pagina = 1;
                return;
            }

            _rolesNoAsignables = await Mediator.Send(new ObtenerRolesNoAsignablesQuery(), token) ?? [];

            var usuarios = new List<UsuarioListaDto>();
            // Acotado al tenant activo por DirectorioUsuariosTenant: AspNetUsers
            // no tiene filtro global, y esta pantalla llegó a listar los usuarios
            // de todas las organizaciones con nombre y correo.
            // Por la puerta: el directorio no pasa por MediatR y esta carga corre
            // en paralelo con los componentes del layout (ver PuertaAccesoDatos).
            await PuertaAccesoDatos.EjecutarAsync(async () =>
            {
                // Para un Operador Delegado se muestra el rol que ejerce aquí, con la
                // misma regla que /delegaciones (TenantsBeneficiariosAutorizados.
                // RolEjercidoEnTenantBeneficiario, decisión Chris 2026-10-20): su perfil de
                // origen si su organización opera el Tenant entero; si no, el rol de la
                // asignación; en Soporte TALVEG, siempre Consulta. Lo decide DirectorioUsuariosTenant.
                var rolesDelegados = await ObtenerRolesDelegadosAsync(token);

                // Dos consultas para toda la página, no una por fila: las
                // carteras vigentes del tenant, y los usuarios visibles (de
                // donde sale también qué gestores cuelga de cada coordinador,
                // sin volver a la base).
                var carteras = await ObtenerCarterasVigentesAsync(token);
                var visibles = await ObtenerUsuariosVisiblesAsync(token);

                // Y las Empresas gestionadas de cada persona del Operador CAE: sin ellas,
                // mirada desde el Operador CAE externo, toda su plantilla salía «Sin cartera».
                var empresasGestionadas = await ObtenerEmpresasGestionadasAsync(token);

                // Tercera consulta de lote (revisión de Codex, 2026-09-18): qué
                // cuentas de este lote inician sesión por SSO, para no repetir
                // GetLoginsAsync una vez por fila — ver
                // DirectorioUsuariosTenant.ObtenerIdsConLoginExternoAsync.
                var idsConLoginExterno = await ObtenerIdsConLoginExternoAsync(
                    visibles.Select(u => u.Id).ToList(), token);

                // Cuarta consulta de lote (P1-I2): el rol de cada cuenta, en vez de
                // UserManager.GetRolesAsync fila a fila.
                var rolesPorCuenta = await ObtenerRolesDeCuentasAsync(
                    visibles.Select(u => u.Id).ToList(), token);

                var gestoresPorCoordinador = visibles
                    .Where(u => u.CoordinadorUsuarioId is not null)
                    .ToLookup(u => u.CoordinadorUsuarioId!.Value, u => u.Id);

                foreach (var usuario in visibles)
                {
                    // El bloqueo de unos minutos por intentos fallidos (contraseña o código de verificación) no desactiva la cuenta.
                    var activo = !usuario.EstaDesactivada(DateTimeOffset.UtcNow);
                    string rol;
                    var esOperadorDelegado = rolesDelegados.TryGetValue(usuario.Id, out var rolDelegado);
                    if (esOperadorDelegado)
                        rol = rolDelegado!;
                    else
                        rol = rolesPorCuenta.GetValueOrDefault(usuario.Id) ?? "—";

                    usuarios.Add(new UsuarioListaDto(
                        usuario.Id, usuario.Email ?? string.Empty, usuario.NombreCompleto, rol, activo, esOperadorDelegado,
                        EsPendienteActivacion(usuario, idsConLoginExterno),
                        CalcularAlcance(usuario, rol, carteras, empresasGestionadas, gestoresPorCoordinador),
                        VersionCuenta.DesdeSello(usuario.ConcurrencyStamp),
                        usuario.TwoFactorEnabled,
                        usuario.Avatar,
                        usuario.UltimaActividadUtc,
                        BloqueadaTemporalmente: !esOperadorDelegado && usuario.EstaBloqueadaTemporalmente(DateTimeOffset.UtcNow)));
                }
            }, token);

            // Otra carga tomó el relevo mientras esta viajaba: la lista que se
            // ve es la suya, y pintar esta la haría retroceder.
            //
            // ALCANZABLE, pero hoy sin efecto observable, y conviene decir
            // exactamente cuál de las dos cosas es (revisión de Codex,
            // 2026-09-12): con dos cargas en vuelo esta comparación SÍ se
            // evalúa —PuertaAccesoDatos serializa las lecturas, pero no ordena
            // las continuaciones posteriores a su Release—. Lo que se midió
            // por mutación es más estrecho: quitar el return no deja una lista
            // obsoleta EN PANTALLA, porque la carga vigente la reasigna
            // después. Se queda porque es lo único que lo impide el día que
            // una de las cuatro lecturas deje de pasar por la puerta, o que
            // una respuesta vieja llegue después de la nueva. Lo observable
            // del sello hoy es el trato del error y del esqueleto, más abajo.
            if (version != _versionCarga) return;

            _usuarios = usuarios;
            _pagina = 1;
        }
        catch (OperationCanceledException)
        {
            // Retirarse de la pantalla no es un error de carga: pintar
            // "No pudimos cargar los usuarios" al navegar a otro sitio sería
            // mentir sobre un fallo que no hubo.
            return;
        }
        catch (Exception)
        {
            if (version == _versionCarga)
                _errorCarga = true;
        }
        finally
        {
            if (version == _versionCarga && !_desechado)
            {
                _cargando = false;

                // Explícito y no confiado al repintado que Blazor hace tras un
                // manejador de evento: CargarAsync también se llama desde
                // sitios que no son un manejador (la inicialización, y una
                // recarga encadenada tras una escritura), y ahí nadie repinta
                // por nosotros — la pantalla se quedaría en el esqueleto con
                // la lista ya cargada detrás.
                StateHasChanged();
            }
        }
    }

    /// <summary>
    /// Las cuatro lecturas del directorio, en métodos propios para poder
    /// sustituirlas en pruebas de componente sin base de datos — mismo
    /// mecanismo que <c>Roles.razor.cs</c>. Lo que hacen es exactamente lo que
    /// hacía la llamada directa: <see cref="DirectorioUsuariosTenant"/> sigue
    /// siendo quien acota al tenant activo, y esa acotación no se prueba aquí
    /// (ver <c>CarterasVigentesDelDirectorioAcotadasAlTenantTests</c>).
    /// </summary>
    protected virtual Task<IReadOnlyDictionary<Guid, string>> ObtenerRolesDelegadosAsync(CancellationToken cancellationToken) =>
        DirectorioUsuarios.ObtenerRolesDeOperadoresDelegadosAsync(cancellationToken);

    /// <inheritdoc cref="ObtenerRolesDelegadosAsync"/>
    protected virtual Task<IReadOnlyDictionary<Guid, CarteraDeUsuario>> ObtenerCarterasVigentesAsync(CancellationToken cancellationToken) =>
        DirectorioUsuarios.ObtenerCarterasVigentesAsync(cancellationToken);

    /// <inheritdoc cref="ObtenerRolesDelegadosAsync"/>
    protected virtual Task<EmpresasGestionadasDeLaOrganizacion> ObtenerEmpresasGestionadasAsync(CancellationToken cancellationToken) =>
        DirectorioUsuarios.ObtenerEmpresasGestionadasAsync(cancellationToken);

    /// <inheritdoc cref="ObtenerRolesDelegadosAsync"/>
    protected virtual Task<IReadOnlyList<ApplicationUser>> ObtenerUsuariosVisiblesAsync(CancellationToken cancellationToken) =>
        DirectorioUsuarios.ObtenerVisiblesAsync(cancellationToken);

    /// <inheritdoc cref="ObtenerRolesDelegadosAsync"/>
    protected virtual Task<IReadOnlyList<CuentaVisibleEnRol>> ObtenerVisiblesEnRolAsync(string rol, CancellationToken cancellationToken) =>
        DirectorioUsuarios.ObtenerVisiblesEnRolAsync(rol, cancellationToken);

    /// <inheritdoc cref="ObtenerRolesDelegadosAsync"/>
    protected virtual Task<IReadOnlySet<Guid>> ObtenerIdsConLoginExternoAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken) =>
        DirectorioUsuarios.ObtenerIdsConLoginExternoAsync(usuarioIds, cancellationToken);

    /// <inheritdoc cref="ObtenerRolesDelegadosAsync"/>
    protected virtual Task<IReadOnlyDictionary<Guid, string>> ObtenerRolesDeCuentasAsync(
        IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken) =>
        DirectorioUsuarios.ObtenerRolesDeCuentasAsync(usuarioIds, cancellationToken);

    /// <summary>
    /// Misma regla que <c>CuentaUsuario.PendienteActivacion</c> de Application, pero contra un
    /// conjunto de logins ya resuelto en lote (revisión de Codex, 2026-09-18):
    /// para pintar la lista completa, N llamadas a <c>GetLoginsAsync</c> —una
    /// por fila— serializaban N viajes a <c>AspNetUserLogins</c>. Usar
    /// <c>GetLoginsAsync</c> sigue siendo correcto para las operaciones que
    /// actúan sobre una sola cuenta (reenviar, eliminar): ahí no hay N+1 que
    /// evitar.
    /// </summary>
    private static bool EsPendienteActivacion(ApplicationUser usuario, IReadOnlySet<Guid> idsConLoginExterno) =>
        string.IsNullOrEmpty(usuario.PasswordHash) && !idsConLoginExterno.Contains(usuario.Id);

    /// <summary>
    /// El rol que entra aquí es el <b>efectivo en esta organización</b>: para
    /// un Operador Delegado, el que ejerce aquí
    /// (<c>DirectorioUsuariosTenant.ObtenerRolesDeOperadoresDelegadosAsync</c>). Es el mismo que se pinta en la columna Rol, y tiene que serlo —
    /// decir "Administrador" en una columna y calcular el alcance con otra
    /// cosa sería peor que no decir nada.
    /// </summary>
    private AlcanceUsuarioDto CalcularAlcance(
        ApplicationUser usuario,
        string rol,
        IReadOnlyDictionary<Guid, CarteraDeUsuario> carteras,
        EmpresasGestionadasDeLaOrganizacion empresasGestionadas,
        ILookup<Guid, Guid> gestoresPorCoordinador)
    {
        // El mismo predicado que usa AlcanceDatosService para decidirlo de
        // verdad, no una copia: si allí un rol pasa a ver todo y aquí no, la
        // columna diría "sin cartera" de alguien que ve toda la organización.
        if (Roles.AlcanzaTodaLaOrganizacion(rol))
            return new("Todos los Clientes", false,
                "Su rol alcanza toda la organización; no depende de ninguna Asignación de Cartera.");

        // Control de acceso (AF-01): ni cartera ni Tenant entero; opera solo los Centros que se le asignan.
        if (rol == Roles.ControlAcceso)
            return new("Centros asignados", false,
                "Portería: solo abre los Centros que se le asignan; no depende de ninguna Asignación de Cartera.");

        if (rol == Roles.Cliente)
            return usuario.ClienteId is not null
                ? new("1 Cliente", false,
                    "Usuario de portal: solo ve la documentación relacionada con la empresa a la que está vinculado.")
                : new("Sin empresa vinculada", true,
                    "Un usuario de portal sin empresa vinculada no ve nada. Se vincula por CIF al editar la cuenta.");

        if (rol == Roles.CoordinadorCae)
        {
            // Un Coordinador CAE alcanza la unión de las carteras de los Gestores CAE
            // que tiene asignados más la suya propia, si la tiene (ver
            // AlcanceDatosService.ObtenerCarteraParaCoordinadorAsync y ADR-011 § 2.7,
            // enmienda 2026-10-08, punto 2).
            //
            // En las Empresas gestionadas que su organización opera enteras entra sin cartera
            // (decisión Chris 2026-10-20; AlcanceDatosService le da alcance universal en ellas):
            // es lo que cuentan su selector y su Mi trabajo, no la cartera de su equipo.
            var gestores = gestoresPorCoordinador[usuario.Id].ToList();
            var tienePropia = carteras.ContainsKey(usuario.Id);
            var porOperacion = empresasGestionadas.DelTenantEntero;
            if (gestores.Count == 0 && !tienePropia && porOperacion.Count == 0)
                return new("Sin gestores asignados", true,
                    "Un Coordinador CAE alcanza lo que alcanzan los Gestores CAE que tiene asignados y su propia Asignación de Cartera. Sin ninguna de las dos, no ve nada.");

            var porSuEquipo = $"A través de {DescribirCantidad(gestores.Count, "Gestor CAE", "Gestores CAE")} que tiene asignados.";
            var porSuCartera = TextosUsuarios["AlcanceCoordinadorCarteraPropia"].Value;
            var explicacion = !tienePropia ? porSuEquipo : gestores.Count == 0 ? porSuCartera : string.Join(' ', porSuCartera, porSuEquipo);
            if (porOperacion.Count > 0)
                // Sin equipo ni cartera propia, la frase del equipo sería un «0 Gestores CAE» y el «Además» no tendría antecedente.
                explicacion = gestores.Count == 0 && !tienePropia
                    ? TextosUsuarios["AlcanceCoordinadorSoloPorOperacion"].Value
                    : string.Join(' ', explicacion, TextosUsuarios["AlcanceCoordinadorPorOperacion"].Value);
            return DesdeCarteras(
                gestores.Prepend(usuario.Id).Where(carteras.ContainsKey).Select(id => carteras[id]).ToList(),
                porOperacion,
                explicacion,
                explicacionSinAlcance: "Sus Gestores CAE no tienen ninguna cartera vigente, así que tampoco él alcanza nada.");
        }

        if (rol == Roles.GestorCae)
            return DesdeCarteras(
                carteras.TryGetValue(usuario.Id, out var propia) ? [propia] : [],
                empresasGestionadas.PorCartera.GetValueOrDefault(usuario.Id) ?? [],
                // «en esta organización» ya no es cierto: las Empresas gestionadas son Tenants beneficiarios.
                explicacion: TextosUsuarios["AlcanceGestorPorCartera"].Value,
                explicacionSinAlcance: "Sin empresas asignadas no ve ninguna empresa gestionada, y toda lista le sale vacía.");

        return new("—", false, "Esta cuenta todavía no tiene rol, así que no alcanza nada.");
    }

    private AlcanceUsuarioDto DesdeCarteras(
        IReadOnlyList<CarteraDeUsuario> carteras, IReadOnlyList<EmpresaGestionada> empresasGestionadas,
        string explicacion, string explicacionSinAlcance)
    {
        var partes = new List<string>();

        // Universal es "toda la operación de este tenant", no "todos los
        // tenants" — el ámbito nunca se lee fuera de su propietario.
        if (carteras.Any(c => c.EsUniversal))
            partes.Add("Toda la operación");
        else if (carteras.SelectMany(c => c.ClienteIds).Distinct().Count() is > 0 and var clientes)
            partes.Add(DescribirCantidad(clientes, "cliente", "clientes"));

        // Las Empresas gestionadas (Tenants beneficiarios): el recuento de «Mi cartera · N empresas» de
        // Mi trabajo, salvo las carteras con dimensiones diferidas, que no conceden alcance (ver
        // DirectorioUsuariosTenant.ObtenerEmpresasGestionadasAsync), y sus nombres en la explicación,
        // con tope para un Gestor CAE con decenas.
        var empresas = empresasGestionadas
            .GroupBy(e => e.TenantBeneficiarioId)
            .Select(g => g.First() with { Parcial = g.All(e => e.Parcial) })
            .OrderBy(e => e.Nombre, StringComparer.CurrentCulture)
            .ToList();
        if (empresas.Count > 0)
        {
            partes.Add(DescribirCantidad(empresas.Count,
                TextosUsuarios["AlcanceEmpresaGestionada"].Value, TextosUsuarios["AlcanceEmpresasGestionadas"].Value));
            var nombres = empresas.Take(MaxNombresEnExplicacion)
                .Select(e => e.Parcial ? TextosUsuarios["AlcanceEmpresaGestionadaParcial", e.Nombre].Value : e.Nombre);
            var resto = empresas.Count > MaxNombresEnExplicacion
                ? TextosUsuarios["AlcanceEmpresasGestionadasResto", empresas.Count - MaxNombresEnExplicacion].Value
                : string.Empty;
            explicacion = string.Join(' ', explicacion,
                TextosUsuarios["AlcanceEmpresasGestionadasNombres", string.Join(", ", nombres), resto].Value);
        }

        return partes.Count == 0
            ? new("Sin cartera", true, explicacionSinAlcance)
            : new(string.Join(" · ", partes), false, explicacion);
    }

    private const int MaxNombresEnExplicacion = 8;

    private static string DescribirCantidad(int cantidad, string singular, string plural) =>
        $"{cantidad} {(cantidad == 1 ? singular : plural)}";

    private async Task CambiarRolAsync(string valor)
    {
        _rol = valor;
        _errorRol = null;

        // En el alta, cartera y coordinador se eligen para el rol que se ve: al cambiarlo se empieza de cero.
        // Al editar no, porque el coordinador es el que ya tiene la cuenta.
        if (_editandoId is null)
        {
            _empresasAsignables = [];
            _empresasCartera.Clear();
            _coordinadoresDisponibles = [];
            _coordinadorUsuarioId = string.Empty;
        }

        if (_rol == Roles.GestorCae)
        {
            await CargarCoordinadoresAsync();
            if (_editandoId is null)
                await CargarEmpresasAsignablesAsync();
        }
    }

    private async Task CargarEmpresasAsignablesAsync()
    {
        var version = _versionApertura;
        var token = _ciclo.Token;

        try
        {
            var asignables = await Mediator.Send(new ObtenerEmpresasAsignablesEnAltaQuery(), token);
            if (version != _versionApertura) return;
            _empresasAsignables = asignables;
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está; no hay lista que rellenar.
        }
        catch (Exception)
        {
            // Sin la lista el alta sigue siendo válida sin cartera, que se puede
            // asignar después: no se bloquea el formulario entero por esto.
            if (version != _versionApertura) return;
            _empresasAsignables = [];
            ToastService.Mostrar(TextosUsuarios["CarteraAltaErrorCarga"], TonoToast.Error);
        }
    }

    private void AlternarEmpresaCartera(Guid tenantId, bool marcada)
    {
        if (marcada)
            _empresasCartera.Add(tenantId);
        else
            _empresasCartera.Remove(tenantId);
    }

    private static string Iniciales(string nombre) => string.Concat(nombre
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Where(p => char.IsLetter(p[0]))
        .Take(2)
        .Select(p => char.ToUpperInvariant(p[0])));

    private async Task CargarCoordinadoresAsync()
    {
        var version = _versionApertura;
        var token = _ciclo.Token;

        try
        {
            var coordinadores = await ObtenerVisiblesEnRolAsync(Roles.CoordinadorCae, token);
            if (version != _versionApertura) return;
            _coordinadoresDisponibles = coordinadores
                .Select(u => new CoordinadorDto(u.Id, u.NombreCompleto, u.Email ?? string.Empty))
                .ToList();
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está; no hay desplegable que rellenar.
        }
        catch (Exception)
        {
            // El desplegable se queda sin opciones, pero "Sin asignar por
            // ahora" sigue siendo una respuesta válida y el alta puede
            // completarse: no se bloquea el formulario entero por esto.
            if (version != _versionApertura) return;
            _coordinadoresDisponibles = [];
            ToastService.Mostrar(
                "No pudimos cargar los Coordinadores CAE. Puedes guardar sin asignar ninguno y hacerlo después.",
                TonoToast.Error);
        }
    }

    /// <summary>
    /// Qué respuesta del servidor describe lo último tecleado en el CIF.
    /// <c>CampoTexto</c> ya reboté las pulsaciones (300 ms), pero el rebote no
    /// ordena respuestas: dos búsquedas en vuelo pueden volver al revés y la
    /// vieja dejaría en pantalla —y en <see cref="_clienteEncontrado"/>, que es
    /// lo que se guarda— una empresa que no corresponde al CIF escrito.
    /// </summary>
    private int _versionBusquedaCif;

    /// <summary>
    /// La búsqueda falló, que no es lo mismo que "no hay ninguna empresa con
    /// este CIF". Decir lo segundo cuando pasó lo primero manda a crear una
    /// empresa que ya existe.
    /// </summary>
    private bool _errorBusquedaCif;

    /// <summary>
    /// Cuánto se espera a la comprobación del CIF. «Buscando…» no puede ser un
    /// estado sin salida: <c>WaitAsync</c> suelta la espera al cumplirse el tope
    /// aunque el handler no respete el token (cancelar es una petición, no una
    /// garantía), y el fallo se pinta como error con la misma vía que cualquier
    /// otro. Se inyecta para que los tests no esperen 10 s.
    /// </summary>
    [Parameter] public TimeSpan TiempoMaximoBusquedaCif { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Búsqueda de CIF en vuelo, enlazada a <see cref="_ciclo"/>. Se cancela al
    /// teclear de nuevo, al abrir otra ficha y al cerrar el drawer, y es la
    /// única cancelación que se ignora en silencio junto con la de la retirada
    /// de la pantalla: cualquier otra es un fallo y se dice.
    /// </summary>
    private CancellationTokenSource? _busquedaCifCts;

    /// <summary>Retira la búsqueda de CIF en vuelo y la deja obsoleta para quien la espere.</summary>
    private void InvalidarBusquedaCif()
    {
        _versionBusquedaCif++;

        var vigente = _busquedaCifCts;
        _busquedaCifCts = null;
        if (vigente is null) return;

        vigente.Cancel();
        vigente.Dispose();
    }

    private async Task BuscarClientePorCifAsync(string valor)
    {
        InvalidarBusquedaCif();
        var version = _versionBusquedaCif;

        _clienteCif = valor;
        _clienteEncontrado = null;
        _errorBusquedaCif = false;

        if (string.IsNullOrWhiteSpace(valor))
        {
            _buscandoCliente = false;
            return;
        }

        if (_desechado) return;

        var enlazado = CancellationTokenSource.CreateLinkedTokenSource(_ciclo.Token);
        _busquedaCifCts = enlazado;
        var token = enlazado.Token;

        _buscandoCliente = true;
        StateHasChanged();

        EmpresaPorCifDto? encontrada = null;
        var fallo = false;

        Task<EmpresaPorCifDto?>? consulta = null;

        try
        {
            consulta = Mediator.Send(new BuscarEmpresaPorCifQuery(valor), token);
            encontrada = await consulta.WaitAsync(TiempoMaximoBusquedaCif, token);
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
            // La pantalla se retira: no hay dónde pintar.
            return;
        }
        catch (Exception)
        {
            // Incluye el tope de espera y cualquier cancelación que no venga de
            // la retirada de la pantalla: sin respuesta no hay "empresa no
            // encontrada" que decir, hay un fallo.
            fallo = true;
            if (!token.IsCancellationRequested) enlazado.Cancel();

            // Una consulta soltada por el tope o por una cancelación ajena puede
            // fallar más tarde: ese fallo ya no interesa, pero no queda sin observar.
            _ = consulta?.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        finally
        {
            // Solo apaga «Buscando…» la búsqueda que lo encendió: si otra tomó
            // el relevo, ese estado es suyo.
            if (version == _versionBusquedaCif && !_ciclo.IsCancellationRequested)
            {
                _buscandoCliente = false;

                if (ReferenceEquals(_busquedaCifCts, enlazado))
                {
                    _busquedaCifCts = null;
                    enlazado.Dispose();
                }
            }
        }

        // Una respuesta vieja no puede pisar a la del CIF que se ve escrito.
        if (version != _versionBusquedaCif) return;

        _clienteEncontrado = encontrada;
        _errorBusquedaCif = fallo;
    }

    /// <summary>
    /// Qué apertura de formulario es la vigente. Dos clics seguidos en
    /// «Editar» de filas distintas lanzan dos lecturas: sin esto, la que
    /// vuelve antes deja sus datos y la que vuelve después los pisa, y el
    /// formulario acabaría mostrando el nombre de una cuenta con el
    /// <see cref="_editandoId"/> de otra — es decir, guardando sobre quien no
    /// se está viendo.
    /// </summary>
    private int _versionApertura;

    private void AbrirCrear()
    {
        if (_modoEquipo) return;
        _versionApertura++;
        InvalidarBusquedaCif();
        _editandoId = null;
        _email = string.Empty;
        _nombreCompleto = string.Empty;
        _enlaceActivacion = null;
        _rol = Roles.Consulta;
        _rolCargado = null;
        _versionCuenta = Guid.Empty;
        _errorRol = null;
        _coordinadorUsuarioId = string.Empty;
        _clienteCif = string.Empty;
        _clienteEncontrado = null;
        _errorBusquedaCif = false;
        _buscandoCliente = false;
        _permisoConsultarAccesoDocumentosSensibles = false;
        _empresasAsignables = [];
        _empresasCartera.Clear();
        _mensajeErrorFormulario = null;
        _guardando = false;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    private async Task AbrirEditarAsync(Guid id)
    {
        if (_modoEquipo) return;
        var version = ++_versionApertura;
        var token = _ciclo.Token;

        CuentaUsuario usuario;
        try
        {
            // Autoridad y propiedad en Application (P1-I2): la fila de un Operador
            // Delegado aparece en esta lista, pero su ficha es la cuenta de otra
            // organización (Usuarios.NoEncontrado). Una que ya no existe pide
            // recargar la lista (Usuarios.CuentaInexistente).
            var cuenta = await Mediator.Send(new ObtenerCuentaUsuarioQuery(id), token);
            if (cuenta.EsFallido)
            {
                if (version != _versionApertura) return;

                ToastService.Mostrar("No encontramos este usuario.", TonoToast.Error);
                if (cuenta.Error.Codigo == AutoridadSobreCuentas.CuentaInexistente.Codigo)
                    await CargarAsync();
                return;
            }

            usuario = cuenta.Valor;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            if (version != _versionApertura) return;

            ToastService.Mostrar("No pudimos abrir esta ficha. Vuelve a intentarlo.", TonoToast.Error);
            return;
        }

        // Otra apertura tomó el relevo mientras esta leía.
        if (version != _versionApertura) return;

        InvalidarBusquedaCif();
        _guardando = false;
        _buscandoCliente = false;
        _errorBusquedaCif = false;
        _editandoId = usuario.Id;
        _email = usuario.Email;
        _nombreCompleto = usuario.NombreCompleto;
        _enlaceActivacion = null;
        _rolCargado = usuario.Roles.FirstOrDefault();
        _versionCuenta = usuario.Version;
        _rol = _rolCargado ?? string.Empty;
        _errorRol = null;
        _coordinadorUsuarioId = usuario.CoordinadorUsuarioId?.ToString() ?? string.Empty;
        _clienteCif = string.Empty;
        _clienteEncontrado = null;
        _permisoConsultarAccesoDocumentosSensibles = usuario.PermisoConsultarAccesoDocumentosSensibles;

        if (_rol == Roles.GestorCae)
            await CargarCoordinadoresAsync();

        if (_rol == Roles.Cliente && usuario.ClienteId is not null)
        {
            try
            {
                var cliente = await Mediator.Send(new ObtenerClientePorIdQuery(usuario.ClienteId.Value), token);

                // Sin esta guarda, la empresa vinculada de una ficha abierta y
                // abandonada acabaría escrita en la ficha que se ve ahora.
                if (version != _versionApertura) return;

                if (cliente is not null)
                {
                    _clienteCif = cliente.Cif;
                    _clienteEncontrado = new EmpresaPorCifDto(cliente.Id, cliente.RazonSocial, cliente.Cif);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                if (version != _versionApertura) return;

                // El campo queda vacío y el guardado lo exigirá antes de
                // continuar (ver GuardarAsync): no se deja pasar un vínculo
                // silenciosamente perdido.
                ToastService.Mostrar(
                    "No pudimos recuperar la empresa vinculada a esta cuenta. Vuelve a buscarla por CIF antes de guardar.",
                    TonoToast.Error);
            }
        }

        _mensajeErrorFormulario = null;
        _drawerVisible = true;
        FijarInstantaneaFormulario();
    }

    private readonly InstantaneaFormulario _instantanea = new();

    /// <summary>
    /// P1-E2b: único punto de verdad de «hay cambios» en la página: el drawer de alta y
    /// edición de Usuario comparado con cómo se abrió (con la ficha ya cargada). Lo
    /// lee el DrawerFormulario (que lleva su aviso de navegación); cerrado (también tras guardar)
    /// nunca hay nada que perder. El diálogo de desactivar pasa su propio HayCambios: solo hay elección que perder si el Gestor CAE tiene Tenants beneficiarios enteros en su cartera.
    /// </summary>
    private bool HayCambiosSinGuardar =>
        _drawerVisible && _instantanea.Difiere(ValoresFormulario());

    private object?[] ValoresFormulario() =>
        [_email, _nombreCompleto, _rol, _permisoConsultarAccesoDocumentosSensibles, _coordinadorUsuarioId, _clienteCif,
         string.Join(",", _empresasCartera.Order())];

    private void FijarInstantaneaFormulario() => _instantanea.Fijar(ValoresFormulario());

    private async Task CerrarFormulariosDescartandoAsync()
    {
        await CerrarDrawerAsync(false);
        _usuarioADesactivar = null;
    }

    private Task CerrarDrawerAsync(bool visible)
    {
        if (!visible)
        {
            // Al cerrar se retira el formulario: una apertura o una búsqueda
            // de CIF que siguieran en vuelo ya no tienen dónde escribir, y sin
            // estas dos versiones repoblarían el formulario de la SIGUIENTE
            // ficha que se abriera.
            _versionApertura++;
            InvalidarBusquedaCif();
            _buscandoCliente = false;
            _mensajeErrorFormulario = null;
        }

        _drawerVisible = visible;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Tres desenlaces distintos, y se distinguen:
    /// <list type="bullet">
    /// <item><b>Validación</b>: falta un campo o el vínculo por CIF. Mensaje en
    /// el formulario, que sigue abierto con todo lo tecleado.</item>
    /// <item><b>Fallo</b>: la escritura no llegó a completarse. Mensaje propio
    /// —distinto del de validación, porque la acción del usuario es otra: no
    /// hay nada que corregir, hay que reintentar— y tampoco se pierde nada de
    /// lo escrito.</item>
    /// <item><b>Éxito</b>: toast, cierre del formulario y recarga.</item>
    /// </list>
    ///
    /// <para>
    /// A prueba de doble clic: el segundo clic no vuelve a entrar mientras el
    /// primero está en vuelo. Sin esto, dos clics sobre «Guardar» en un alta
    /// crean dos cuentas —<c>CrearUsuarioCommand</c> no es idempotente— y
    /// el segundo alta se lleva el enlace de activación del modal, dejando la
    /// primera cuenta sin forma de activarse.
    /// </para>
    /// </summary>
    private async Task GuardarAsync()
    {
        if (_guardando) return;

        _guardando = true;
        _mensajeErrorFormulario = null;
        _errorRol = null;
        StateHasChanged();

        try
        {
            if (_rol.Length == 0)
            {
                _errorRol = TextosUsuarios["EditarRolObligatorio"];
                return;
            }

            if (_rol == Roles.Cliente && _clienteEncontrado is null)
            {
                _mensajeErrorFormulario = "Busca y confirma la identificación fiscal de la empresa a vincular antes de guardar.";
                return;
            }

            if (_editandoId is null)
                await CrearUsuarioAsync();
            else
                await EditarUsuarioAsync(_editandoId.Value);
        }
        catch (OperationCanceledException)
        {
            // La pantalla se retiró mientras se guardaba; no hay formulario en
            // el que escribir nada.
        }
        catch (Exception excepcion)
        {
            Logger.LogError("Fallo al guardar el usuario {UsuarioId}. {Diagnostico}", _editandoId, DiagnosticoExcepcion.Describir(excepcion));
            _mensajeErrorFormulario =
                "No pudimos guardar los cambios. Vuelve a intentarlo — no hemos perdido nada de lo que has escrito.";
        }
        finally
        {
            _guardando = false;
        }
    }

    /// <summary>
    /// Alta en Application (P1-I2): <see cref="CrearUsuarioCommand"/> decide quién
    /// puede, qué rol se concede y con qué permiso, y crea la cuenta sin
    /// contraseña. La página solo arma el enlace y envía el correo.
    /// </summary>
    private async Task CrearUsuarioAsync()
    {
        // Antes de crear la cuenta: sin base pública no hay enlace que entregar, ni ahora ni
        // generándolo después desde su ficha, y no se crea nada.
        if (!HayBasePublica)
        {
            _mensajeErrorFormulario = TextosUsuarios["AltaSinUrlPublica"];
            return;
        }

        // El formulario sigue editable mientras se guarda: el correo, el saludo y el aviso
        // salen de lo que se envió, no de lo que haya escrito al volver.
        var (email, nombreCompleto, rol) = (_email, _nombreCompleto, _rol);

        var resultado = await Mediator.Send(new CrearUsuarioCommand(
            email,
            nombreCompleto,
            rol,
            // Coordinador y cartera: solo lo elegido que sigue en la lista que se ve.
            Guid.TryParse(_coordinadorUsuarioId, out var coordId) && _coordinadoresDisponibles.Any(c => c.Id == coordId) ? coordId : null,
            _clienteEncontrado?.Id,
            _permisoConsultarAccesoDocumentosSensibles,
            // Marcadas y luego cambiado el rol: no se envían, la cartera es solo de Gestor CAE.
            rol == Roles.GestorCae
                ? _empresasAsignables.Select(e => e.TenantId).Where(_empresasCartera.Contains).ToList()
                : null));
        if (resultado.EsFallido)
        {
            _mensajeErrorFormulario = resultado.Error.Mensaje;
            return;
        }

        var creado = resultado.Valor;
        _reenvioEnCurso = false;
        _enlaceNuevoGenerado = false;
        _reenvioFallido = false;
        _enlaceActivacion = creado.TokenActivacion is { } token ? EnlaceActivacion(creado.UsuarioId, token) : null;

        // La cuenta ya quedó creada —el alta sí tuvo éxito—, así que un fallo del
        // rol no la deshace: se dice tal cual, nunca como "creado correctamente",
        // porque sin rol la cuenta no da acceso a nada y nadie lo sabría por el toast.
        // Lo mismo si no hay enlace: repetir el alta no lo arregla, generarlo desde su ficha sí.
        if (creado.FalloAlAsignarRol is null && _enlaceActivacion is not null)
            ToastService.Mostrar("Usuario creado correctamente.", TonoToast.Exito);
        if (creado.FalloAlAsignarRol is not null)
            ToastService.Mostrar(
                $"Usuario creado, pero no pudimos asignarle el rol {rol}: {creado.FalloAlAsignarRol.Mensaje} Ábrelo y vuelve a intentarlo.",
                TonoToast.Error);

        // El envío no se espera: con el servidor SMTP lento, el formulario se
        // quedaba en «Guardando…» minutos aunque la cuenta ya existía. El drawer
        // se cierra y el modal con el enlace sale ya; el resultado del envío llega
        // después como aviso y actualiza el modal.
        // Sin enlace no hay correo que enviar.
        if (_enlaceActivacion is not null)
            IniciarEnvioCorreoActivacion(creado.UsuarioId, email, nombreCompleto, _enlaceActivacion, textoExito: null);
        else
            // Sin rol, la ficha no ofrece el enlace a todo el que da altas: primero el rol.
            ToastService.Mostrar(
                TextosUsuarios[creado.FalloAlAsignarRol is null ? "AltaSinEnlace" : "AltaSinRolNiEnlace"], TonoToast.Error);
        _drawerVisible = false;
        await CargarAsync();
    }

    /// <summary>
    /// Tope de espera de la página al envío del correo de activación. Es la red
    /// de seguridad por encima del tope propio de <c>SmtpEmailService</c>: si
    /// otro <see cref="IEmailService"/> no contesta, el modal no se queda
    /// «enviando» para siempre. Sobrescribible para poder probarlo.
    /// </summary>
    protected virtual TimeSpan TopeEnvioCorreoActivacion => TimeSpan.FromSeconds(30);

    /// <summary>Hay un correo de activación en vuelo para el enlace que muestra el modal.</summary>
    private bool _envioCorreoEnVuelo;

    /// <summary>
    /// Lanza el envío sin esperarlo (Blazor Server no tiene cola de correo
    /// propia; el envío corre en la tarea del circuito, sin bloquear al
    /// llamador). Al terminar, si el modal sigue enseñando <paramref name="enlace"/>
    /// actualiza su estado, y siempre avisa con un toast: éxito
    /// (<paramref name="textoExito"/>, si lo hay) o «no se pudo enviar; usa el enlace».
    /// </summary>
    private void IniciarEnvioCorreoActivacion(
        Guid usuarioId, string email, string nombreCompleto, string? enlace, string? textoExito)
    {
        _envioCorreoEnVuelo = true;
        _reenvioFallido = false;
        _ = EnviarCorreoActivacionYAvisarAsync(usuarioId, email, nombreCompleto, enlace, textoExito);
    }

    private async Task EnviarCorreoActivacionYAvisarAsync(
        Guid usuarioId, string email, string nombreCompleto, string? enlace, string? textoExito)
    {
        Result resultado;
        try
        {
            using var tope = new CancellationTokenSource(TopeEnvioCorreoActivacion, Reloj);
            resultado = await EnviarCorreoActivacionAsync(usuarioId, email, nombreCompleto, enlace, tope.Token)
                .WaitAsync(tope.Token);
        }
        catch (Exception excepcion)
        {
            // Tope vencido o servicio roto: el alta ya está hecha; solo falla el aviso por correo.
            // ASVS 4.0.3 V7.1.1: solo el tipo de la excepción; su mensaje (o el de su causa) puede citar la dirección.
            Logger.LogWarning("El envío del correo de activación a {UsuarioId} no terminó ({TipoExcepcion}).",
                usuarioId, excepcion.GetType().Name);
            resultado = Result.Fallo(Error.Crear("Email.ErrorRed", TextosUsuarios["ReenvioCorreoFallido"].Value));
        }

        try
        {
            if (_desechado)
            {
                // La pantalla se retiró mientras el correo viajaba: no hay modal que actualizar,
                // pero el fallo se avisa igual — el alta ya está hecha y la persona no recibió nada.
                if (resultado.EsFallido)
                    ToastService.MostrarError(TextosUsuarios["ReenvioCorreoFallido"], resultado.Error);
                return;
            }

            await InvokeAsync(() =>
            {
                if (_desechado) return;

                // Solo el envío del enlace que el modal sigue enseñando toca su estado:
                // otro alta o reenvío posterior ya lo cambió.
                var modalSigueConElEnlace = string.Equals(_enlaceActivacion, enlace, StringComparison.Ordinal);
                if (modalSigueConElEnlace)
                {
                    _envioCorreoEnVuelo = false;
                    _reenvioFallido = resultado.EsFallido;
                }

                if (resultado.EsFallido)
                    // «El enlace queda abajo» solo si el modal sigue enseñándolo.
                    ToastService.MostrarError(
                        TextosUsuarios["ReenvioCorreoFallido"], resultado.Error,
                        modalSigueConElEnlace ? TextosUsuarios["ReenvioCorreoFallidoEnlaceAbajo"].Value : null);
                else if (textoExito is not null)
                    ToastService.Mostrar(textoExito, TonoToast.Exito);

                StateHasChanged();
            });
        }
        catch (Exception excepcion)
        {
            // Tarea sin esperar: nada la observa, así que no puede escapar nada. Incluye
            // la pantalla retirada entre la comprobación y el despacho.
            // ASVS 4.0.3 V7.1.1: solo el tipo de la excepción; el aviso lleva el resultado del envío y su mensaje puede citar la dirección.
            Logger.LogWarning("No se pudo avisar del resultado del correo de activación a {UsuarioId} ({TipoExcepcion}).",
                usuarioId, excepcion.GetType().Name);
        }
    }

    /// <summary>
    /// Token de un solo uso de Identity —el mismo <c>DataProtectorTokenProvider</c>
    /// que usa "olvidé mi contraseña", ya codificado por Application— sobre la
    /// página que ya sabe consumirlo.
    /// </summary>
    private string? EnlaceActivacion(Guid usuarioId, string tokenCodificado) =>
        EnlacesPublicos.Activacion(usuarioId, tokenCodificado, NavigationManager.BaseUri);

    /// <summary>
    /// Se comprueba antes de cualquier acción que emita un token (alta, reenvío, corrección de
    /// correo): emitirlo invalida los enlaces anteriores y sin base pública no se puede entregar.
    /// </summary>
    private bool HayBasePublica => EnlacesPublicos.ObtenerBase(NavigationManager.BaseUri) is not null;

    /// <summary>
    /// El correo lleva un ENLACE de activación, nunca una contraseña.
    ///
    /// <para>
    /// Antes viajaba en el cuerpo la contraseña temporal que acababa de
    /// escribir el Administrador: una credencial válida, sin caducidad propia,
    /// que quedaba almacenada en dos buzones indefinidamente y que además una
    /// segunda persona conocía. El correo no es un canal para credenciales —
    /// se reenvía, se archiva, se sincroniza y sobrevive a la cuenta.
    /// </para>
    ///
    /// <para>
    /// El enlace es de un solo uso y caduca (<c>DataProtectorTokenProvider</c>,
    /// con la vigencia configurada en <c>AddInfrastructure</c>), así que un
    /// correo viejo no sirve para entrar. Y si nunca llega, el Administrador
    /// tiene el mismo enlace en pantalla para entregarlo por otra vía, en vez
    /// de tener que dar de alta a la persona otra vez.
    /// </para>
    ///
    /// <para>
    /// Best-effort (Issue #2): un fallo de envío no deshace el alta, que ya se
    /// guardó — y ahora además no deja al usuario sin salida, porque el enlace
    /// sigue visible para quien acaba de crearlo.
    /// </para>
    /// </summary>
    private async Task<Result> EnviarCorreoActivacionAsync(
        Guid usuarioId, string email, string nombreCompleto, string? enlaceActivacion, CancellationToken cancellationToken = default)
    {
        if (enlaceActivacion is null)
            return Result.Fallo(Error.Crear("Activacion.UrlPublicaNoConfigurada", TextosUsuarios["ActivacionUrlPublicaNoConfigurada"]));

        var cuerpo = $"""
            <p>Hola {System.Net.WebUtility.HtmlEncode(nombreCompleto)},</p>
            <p>Se ha creado tu acceso a {Marca.Nombre}. Para entrar, establece tu contraseña:</p>
            {BotonCorreo.Html("Establecer mi contraseña", enlaceActivacion)}
            <p>El enlace caduca en {MinutosCaducidadActivacion} minutos y solo puede usarse una vez. Si caduca, pide a quien te dio de alta que te envíe uno nuevo.</p>
            """;

        var resultado = await EmailService.EnviarAsync(
            email, $"Activa tu acceso a {Marca.Nombre}", cuerpo, tipo: TipoAvisoCorreo.Seguridad,
            cancellationToken: cancellationToken);
        if (resultado.EsFallido)
            Logger.LogWarning("No se pudo enviar el correo de activación a {UsuarioId}.", usuarioId);
        return resultado;
    }

    /// <summary>
    /// Regenera el enlace y reenvía el correo de alta. El enlace anterior deja de
    /// valer: Application cambia el sello de seguridad de la cuenta al emitir el
    /// nuevo, y la emisión queda en su auditoría. Solo tiene sentido para una cuenta
    /// <see cref="UsuarioListaDto.PendienteActivacion"/>: si ya tiene
    /// contraseña, esto no es el canal — es "olvidé mi contraseña".
    /// </summary>
    private async Task ReenviarCredencialesAsync(UsuarioListaDto usuarioLista)
    {
        if (_reenviandoCredencialesDe.Contains(usuarioLista.Id)) return;
        // Antes de emitir el enlace: emitirlo invalida el anterior, y sin base pública no hay
        // enlace nuevo que entregar (ni "queda abajo" que decir).
        if (!HayBasePublica)
        {
            ToastService.MostrarError(Error.Crear("Activacion.UrlPublicaNoConfigurada", TextosUsuarios["EnlaceSinUrlPublica"]));
            return;
        }

        _reenviandoCredencialesDe.Add(usuarioLista.Id);

        var token = _ciclo.Token;
        try
        {
            // Application revalida contra la cuenta recién leída, no contra el DTO
            // con el que se pulsó el menú: si la persona completó su activación
            // entretanto, no se emite un token válido para una cuenta con contraseña.
            var activacion = await Mediator.Send(new GenerarActivacionUsuarioCommand(usuarioLista.Id), token);
            if (activacion.EsFallido)
            {
                ToastService.MostrarError(activacion.Error);
                if (activacion.Error.Codigo == GenerarActivacionUsuarioCommandHandler.YaActivada.Codigo)
                    await CargarAsync();
                return;
            }

            ActualizarVersionTrasEmision(usuarioLista.Id, activacion.Valor);

            // El destino es el correo que la cuenta tiene AHORA, leído después de emitir
            // el enlace, no el de la fila con la que se pulsó el menú: si otra persona
            // corrigió el correo entretanto, la fila aún enseña la dirección equivocada
            // y el enlace recién emitido —válido— saldría hacia ella. Leerlo después y no
            // antes cierra la carrera: una corrección posterior a esta lectura cambia el
            // sello y deja sin valor el enlace que aquí se envía.
            var cuenta = await Mediator.Send(new ObtenerCuentaUsuarioQuery(usuarioLista.Id), token);
            if (cuenta.EsFallido)
            {
                ToastService.MostrarError(cuenta.Error);
                await CargarAsync();
                return;
            }

            var enlace = EnlaceActivacion(usuarioLista.Id, activacion.Valor.TokenCodificado);
            // El modal con el enlace sale ya; el correo se envía sin bloquear (ver
            // IniciarEnvioCorreoActivacion) y su resultado llega después como aviso.
            _reenvioEnCurso = true;
            _reenvioTrasCorregirCorreo = false;
            _enlaceNuevoGenerado = false;
            _enlaceActivacion = enlace;
            IniciarEnvioCorreoActivacion(
                usuarioLista.Id, cuenta.Valor.Email, cuenta.Valor.NombreCompleto, enlace, "Correo de activación reenviado.");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _reenviandoCredencialesDe.Remove(usuarioLista.Id);
        }
    }

    // ── Corregir el correo de una cuenta pendiente de activación (H9) ──

    private UsuarioListaDto? _usuarioACorregirCorreo;
    private string _correoCorregido = string.Empty;
    private bool _corrigiendoCorreo;
    private string? _errorCorregirCorreo;

    /// <summary>
    /// El diálogo del enlace viene de una corrección de correo, no de un reenvío a
    /// secas: su título dice que el correo se corrigió.
    /// </summary>
    private bool _reenvioTrasCorregirCorreo;

    private bool HayCambiosEnCorreoCorregido =>
        _usuarioACorregirCorreo is { } usuario
        && !string.Equals(_correoCorregido.Trim(), usuario.Email, StringComparison.OrdinalIgnoreCase);

    private void AbrirCorregirCorreo(UsuarioListaDto usuario)
    {
        _usuarioACorregirCorreo = usuario;
        _correoCorregido = usuario.Email;
        _errorCorregirCorreo = null;
    }

    private void CerrarCorregirCorreo()
    {
        if (!_corrigiendoCorreo)
            _usuarioACorregirCorreo = null;
    }

    /// <summary>
    /// Cambia el correo de una cuenta que sigue pendiente y le envía un enlace nuevo a
    /// la dirección corregida. La autoridad, que la cuenta siga pendiente y la unicidad
    /// del correo las decide Application (<see cref="CorregirCorreoCuentaPendienteCommand"/>),
    /// que en la misma escritura deja sin valor los enlaces enviados a la dirección
    /// anterior y lo anota en la auditoría de la cuenta con ambos correos. Aquí solo se
    /// envía el correo y se enseña el enlace, igual que en <see cref="ReenviarCredencialesAsync"/>.
    /// </summary>
    private async Task GuardarCorreoCorregidoAsync()
    {
        if (_usuarioACorregirCorreo is not { } usuario || _corrigiendoCorreo) return;
        _errorCorregirCorreo = null;
        if (!HayBasePublica)
        {
            _errorCorregirCorreo = TextosUsuarios["EnlaceSinUrlPublica"];
            return;
        }

        _corrigiendoCorreo = true;

        var token = _ciclo.Token;
        try
        {
            var correo = _correoCorregido.Trim();
            var correccion = await Mediator.Send(new CorregirCorreoCuentaPendienteCommand(usuario.Id, correo), token);
            if (correccion.EsFallido)
            {
                // La persona se activó entretanto: el diálogo ya no tiene sentido y la
                // fila debe dejar de ofrecer la acción.
                if (correccion.Error.Codigo == GenerarActivacionUsuarioCommandHandler.YaActivada.Codigo)
                {
                    _usuarioACorregirCorreo = null;
                    ToastService.MostrarError(correccion.Error);
                    await CargarAsync();
                    return;
                }

                _errorCorregirCorreo = correccion.Error.Mensaje;
                return;
            }

            var enlace = EnlaceActivacion(usuario.Id, correccion.Valor);
            _usuarioACorregirCorreo = null;
            _reenvioTrasCorregirCorreo = true;
            _reenvioEnCurso = true;
            _enlaceNuevoGenerado = false;
            _enlaceActivacion = enlace;
            IniciarEnvioCorreoActivacion(
                usuario.Id, correo, usuario.NombreCompleto, enlace, TextosUsuarios["CorregirCorreoHecho", correo].Value);
            await CargarAsync();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _corrigiendoCorreo = false;
        }
    }

    private void PedirEliminacion(UsuarioListaDto usuario)
    {
        if (!_eliminandoUsuario) _usuarioAEliminar = usuario;
    }

    private void CerrarEliminacion(bool visible)
    {
        if (!visible && !_eliminandoUsuario) _usuarioAEliminar = null;
    }

    /// <summary>
    /// Restringida a cuentas <see cref="UsuarioListaDto.PendienteActivacion"/>:
    /// sin contraseña nunca hubo sesión, así que no hay historial de la
    /// persona que perder. Una cuenta ya activada no se ofrece a borrar desde
    /// aquí — eso es una decisión de producto distinta (qué pasa con lo que
    /// ya creó, firmó o le asignaron) que esta pantalla no resuelve; para esa
    /// sigue existiendo Desactivar. La comprobación se repite en el servidor
    /// (nunca solo en la UI: <c>EliminarUsuarioPendienteCommand</c>): alcance no
    /// es autorización.
    /// </summary>
    private async Task EliminarUsuarioAsync()
    {
        if (_usuarioAEliminar is not { } usuarioLista) return;

        if (usuarioLista.Id == _usuarioActualId)
        {
            ToastService.Mostrar("No puedes eliminar tu propia cuenta.", TonoToast.Error);
            _usuarioAEliminar = null;
            return;
        }

        _eliminandoUsuario = true;
        var token = _ciclo.Token;

        try
        {
            // Propiedad, pendiente de activación y cartera vigente los decide
            // Application (P1-I2), contra la cuenta recién leída.
            var resultado = await Mediator.Send(new EliminarUsuarioPendienteCommand(usuarioLista.Id, usuarioLista.Version), token);

            if (resultado.EsExitoso)
            {
                ToastService.Mostrar("Usuario eliminado.", TonoToast.Exito);
                _usuarioAEliminar = null;
                await CargarAsync();
            }
            else if (resultado.Error.Codigo == EliminarUsuarioPendienteCommandHandler.NoPendiente.Codigo
                     || resultado.Error.Codigo == VersionCuenta.Modificada.Codigo)
            {
                // La confirmación pertenecía a una versión anterior de la fila.
                ToastService.MostrarError(resultado.Error);
                _usuarioAEliminar = null;
                await CargarAsync();
            }
            else if (resultado.Error.Codigo == EliminarUsuarioPendienteCommandHandler.CarteraVigente.Codigo)
            {
                ToastService.MostrarError(resultado.Error);
                _usuarioAEliminar = null;
            }
            else
            {
                // Incluye el fallo de Identity al borrar, con su motivo: la cuenta
                // sigue ahí y quien administra lo necesita para reintentar.
                ToastService.MostrarError(resultado.Error);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _eliminandoUsuario = false;
        }
    }

    private async Task EditarUsuarioAsync(Guid id)
    {
        if (string.IsNullOrWhiteSpace(_nombreCompleto))
        {
            _mensajeErrorFormulario = "El nombre es obligatorio.";
            return;
        }

        // Propiedad, rol asignable, permiso sensible y el orden de las dos
        // escrituras de Identity los decide Application (P1-I2). Sus errores
        // traen ya el mensaje, con el motivo de Identity cuando es suyo.
        var resultado = await Mediator.Send(new EditarUsuarioCommand(
            id,
            _nombreCompleto,
            _rol,
            Guid.TryParse(_coordinadorUsuarioId, out var coordId) ? coordId : null,
            _clienteEncontrado?.Id,
            _permisoConsultarAccesoDocumentosSensibles,
            _versionCuenta));

        if (resultado.EsFallido)
        {
            _mensajeErrorFormulario = resultado.Error.Mensaje;
            return;
        }

        ToastService.Mostrar("Usuario actualizado correctamente.", TonoToast.Exito);
        _drawerVisible = false;
        await CargarAsync();
    }

    /// <summary>
    /// Nada cambia en pantalla hasta que responde el servidor: la fila no se
    /// pinta desactivada «por adelantado» para luego tener que retroceder.
    ///
    /// <para>
    /// Cada desenlace se dice. Antes, una cuenta que ya no existía salía por
    /// <c>return</c> sin toast ninguno: el menú se cerraba, la fila seguía
    /// igual y no había forma de saber si la orden se había ejecutado.
    /// </para>
    ///
    /// <para>
    /// La decisión sobre la cartera de un Gestor CAE (<paramref name="gestorCaeDestinoId"/> o
    /// <paramref name="sinDestinoConfirmado"/>) solo la manda el diálogo de desactivar. Si el Command rechaza esa
    /// decisión (<see cref="EsErrorDeDecisionDeCartera"/>: falta, es ambigua o el destino ya no vale) y el llamante
    /// dijo que la atiende (<paramref name="erroresDeDecisionALlamante"/>), no se muestra ningún toast y devuelve el
    /// error: el diálogo sigue abierto y quien decide elige de nuevo. En cualquier otro desenlace devuelve <c>null</c>.
    /// </para>
    /// </summary>
    private async Task<Error?> CambiarActivacionAsync(
        UsuarioListaDto usuarioLista, Guid? gestorCaeDestinoId = null, bool sinDestinoConfirmado = false,
        bool erroresDeDecisionALlamante = false)
    {
        if (usuarioLista.Id == _usuarioActualId)
        {
            ToastService.Mostrar("No puedes desactivar tu propia cuenta.", TonoToast.Error);
            return null;
        }

        if (_cambiandoActivacionDe.Contains(usuarioLista.Id)) return null;
        _cambiandoActivacionDe.Add(usuarioLista.Id);

        var token = _ciclo.Token;

        try
        {
            // Propiedad y la prohibición sobre la propia cuenta las decide
            // Application (P1-I2). Desactivar rota además el security stamp en
            // la misma escritura (ApplicationUser.Desactivar).
            var resultado = await Mediator.Send(
                new CambiarActivacionUsuarioCommand(
                    usuarioLista.Id, Activar: !usuarioLista.Activo, gestorCaeDestinoId, sinDestinoConfirmado), token);

            if (resultado.EsFallido)
            {
                if (erroresDeDecisionALlamante && EsErrorDeDecisionDeCartera(resultado.Error, gestorCaeDestinoId))
                    return resultado.Error;

                ToastService.MostrarError(resultado.Error);

                // Una cuenta que ya no existe pide recargar; la fila de otra
                // organización es legítima y no hay nada que recargar.
                if (resultado.Error.Codigo == AutoridadSobreCuentas.CuentaInexistente.Codigo)
                    await CargarAsync();
                return null;
            }

            ToastService.Mostrar(
                usuarioLista.Activo ? "Usuario desactivado." : "Usuario reactivado.",
                TonoToast.Exito);

            await CargarAsync();
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está.
        }
        catch (Exception excepcion)
        {
            Logger.LogError("Fallo al cambiar la activación del usuario {UsuarioId}. {Diagnostico}", usuarioLista.Id, DiagnosticoExcepcion.Describir(excepcion));
            ToastService.Mostrar(
                usuarioLista.Activo
                    ? "No pudimos desactivar esta cuenta. Vuelve a intentarlo."
                    : "No pudimos reactivar esta cuenta. Vuelve a intentarlo.",
                TonoToast.Error);
        }
        finally
        {
            _cambiandoActivacionDe.Remove(usuarioLista.Id);
        }

        return null;
    }

    /// <summary>
    /// Los rechazos de la decisión de cartera que el diálogo de desactivar atiende en el propio diálogo (es donde se
    /// elige de nuevo): falta la decisión, es ambigua o el destino ya no vale (desactivado, pendiente de activar, con
    /// cartera incompleta o fuera del alcance de quien actúa). Los demás errores siguen siendo un toast.
    /// </summary>
    private static bool EsErrorDeDecisionDeCartera(Error error, Guid? destinoElegido)
    {
        var codigo = error.Codigo;
        return codigo == CambiarActivacionUsuarioCommandHandler.DecisionDeCarteraRequerida.Codigo
               || codigo == CambiarActivacionUsuarioCommandHandler.DecisionDeCarteraAmbigua.Codigo
               || codigo == CambiarActivacionUsuarioCommandHandler.DestinoEsElDesactivado.Codigo
               || codigo == CambiarActivacionUsuarioCommandHandler.DestinoDesactivado.Codigo
               || codigo == CambiarActivacionUsuarioCommandHandler.DestinoPendienteDeActivar.Codigo
               || codigo == CambiarActivacionUsuarioCommandHandler.DestinoConCarteraIncompleta.Codigo
               || (destinoElegido is not null && codigo.StartsWith("Cartera.", StringComparison.Ordinal));
    }
    // --- Asignar empresas a un Gestor CAE que ya existe (2026-09-28) ---

    private UsuarioListaDto? _usuarioAAsignarEmpresas;
    private IReadOnlyList<EmpresaDeCarteraDeGestor> _empresasDelGestor = [];
    private readonly HashSet<Guid> _empresasMarcadasDelGestor = [];
    private bool _cargandoEmpresasDelGestor;
    private bool _guardandoEmpresasDelGestor;
    private string? _errorEmpresasDelGestor;

    /// <summary>
    /// Solo presentación: un Gestor CAE propio y activo. Quién puede asignar y qué Tenants
    /// son asignables lo decide <see cref="AsignarCarteraGestorCaeCommand"/>.
    /// </summary>
    private static bool PuedeAsignarEmpresas(UsuarioListaDto usuario) =>
        usuario.Rol == Roles.GestorCae && !usuario.EsOperadorDelegado && usuario.Activo && !usuario.PendienteActivacion;

    private async Task AbrirAsignarEmpresasAsync(UsuarioListaDto usuario)
    {
        _usuarioAAsignarEmpresas = usuario;
        _responsabilidades = [];
        _retiradaPendiente = null;
        _empresasDelGestor = [];
        _empresasMarcadasDelGestor.Clear();
        _carterasPorEmpresa = new Dictionary<Guid, CarterasDeOperacion>();
        _errorEmpresasDelGestor = null;
        _cargandoEmpresasDelGestor = true;

        try
        {
            var empresas = await Mediator.Send(new ObtenerCarteraDeGestorCaeQuery(usuario.Id), _ciclo.Token);
            var carteras = await Mediator.Send(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), _ciclo.Token);
            if (_usuarioAAsignarEmpresas?.Id != usuario.Id) return;
            _empresasDelGestor = empresas;
            // «Asignar empresas» asigna sobre una operación por empresa; si hubiera más de una
            // con carteras, se pinta la que tiene a esta persona.
            _carterasPorEmpresa = carteras
                .GroupBy(c => c.TenantId)
                .ToDictionary(g => g.Key, g => g.FirstOrDefault(c => TieneCartera(c, usuario.Id)) ?? g.First());
            foreach (var e in empresas.Where(e => e.EnCartera))
                _empresasMarcadasDelGestor.Add(e.TenantId);

            await CargarResponsabilidadesAsync(usuario.Id);
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está.
        }
        catch (Exception)
        {
            _errorEmpresasDelGestor = TextosUsuarios["AsignarEmpresasErrorCarga"];
        }
        finally
        {
            _cargandoEmpresasDelGestor = false;
        }
    }

    // --- Gestor CAE principal y de apoyo (ADR-011 § 2.7, enmienda 2026-10-08) ---

    private IReadOnlyDictionary<Guid, CarterasDeOperacion> _carterasPorEmpresa = new Dictionary<Guid, CarterasDeOperacion>();
    private Guid? _designandoPrincipalEn;

    /// <summary>Lo que se pinta junto a una empresa que la persona ya tiene en su cartera.</summary>
    private sealed record ResponsableEmpresa(string Rotulo, string? DeOtraPersona, bool SePuedeDesignar, string? MotivoSinDesignar = null, string? ClaveMotivo = null);

    private static bool TieneCartera(CarterasDeOperacion operacion, Guid usuarioId) =>
        operacion.Principal?.UsuarioId == usuarioId || operacion.Apoyos.Any(a => a.UsuarioId == usuarioId);

    private string RotuloPrincipal(PersonaConCartera principal) =>
        TextosUsuarios[principal.Rol == Roles.CoordinadorCae ? "PrincipalRotuloCoordinador" : "PrincipalRotuloGestor"];

    /// <summary>
    /// Solo presentación: si la persona del diálogo es la principal de la empresa o tiene una
    /// cartera de apoyo, y quién es el principal si es otra. <c>null</c> si la lectura no trae
    /// su cartera (quien mira no puede leerla, o cambió): no se pinta nada antes que algo falso.
    /// </summary>
    private ResponsableEmpresa? ResponsableDeEmpresa(Guid tenantId)
    {
        if (_usuarioAAsignarEmpresas is not { } usuario
            || !_carterasPorEmpresa.TryGetValue(tenantId, out var operacion)
            || !TieneCartera(operacion, usuario.Id))
            return null;

        if (operacion.Principal is { } principal && principal.UsuarioId == usuario.Id)
        {
            // Una marca anterior a la regla de «sin fecha de fin»: no se corrige sola, se dice cómo repararla.
            return principal.VigenciaHasta is { } fin
                ? new(RotuloPrincipal(principal), null, SePuedeDesignar: false,
                    MotivoSinDesignar: TextosUsuarios["PrincipalConFechaDeFin", VigenciaDeApoyo.UltimoDia(fin)].Value,
                    ClaveMotivo: "principal-con-fecha-de-fin")
                : new(RotuloPrincipal(principal), null, SePuedeDesignar: false);
        }

        var apoyo = operacion.Apoyos.First(a => a.UsuarioId == usuario.Id);
        var rotulo = apoyo.VigenciaHasta is { } hasta
            ? TextosUsuarios["PrincipalApoyoHasta", VigenciaDeApoyo.UltimoDia(hasta)].Value
            : TextosUsuarios["PrincipalApoyo"].Value;
        var deOtra = operacion.Principal is { } otro
            ? TextosUsuarios["PrincipalDeOtraPersona", RotuloPrincipal(otro), otro.Nombre].Value
            : TextosUsuarios["PrincipalSin"].Value;

        // D3, R1: sin principal y con Outbound cerrado, DesignarGestorCaePrincipalCommand lo deniega;
        // la acción no se ofrece y la fila dice por qué (la regla la calcula ObtenerPersonasConCarteraQuery;
        // quien está de baja no tiene motivo de Outbound que explicar: ahí la acción no cabe por otra razón).
        // Un acceso con fecha de fin tampoco puede ser el principal (decisión de Chris del 2026-12-25). Outbound va
        // antes: con él cerrado, retirar la empresa para reasignarla sin fecha dejaría a la persona sin acceso. Solo
        // llega aquí sin principal: con uno, la consulta no evalúa Outbound (designar sustituye y sigue permitido).
        var (clave, motivo) = !usuario.Activo ? (null, null)
            : !operacion.SePuedeDesignarPorOutbound
                ? ("outbound-cerrado", TextosUsuarios["PrincipalMotivoSinDesignarOutboundCerrado"].Value)
            : apoyo.VigenciaHasta is not null
                ? ("fecha-de-fin", TextosUsuarios["PrincipalMotivoSinDesignarFechaDeFin"].Value)
            : ((string?)null, (string?)null);
        return new(rotulo, TextosUsuarios["PrincipalJuntoAlRotulo", deOtra].Value,
            SePuedeDesignar: usuario.Activo && motivo is null, MotivoSinDesignar: motivo, ClaveMotivo: clave);
    }

    /// <summary>
    /// Acto propio, no parte de «Guardar»: pasa la marca de principal de esa empresa a la
    /// persona del diálogo y recarga quién responde de cada una. Las casillas no se tocan.
    /// </summary>
    private async Task DesignarPrincipalAsync(EmpresaDeCarteraDeGestor empresa)
    {
        if (_usuarioAAsignarEmpresas is not { } usuario || _designandoPrincipalEn is not null || _cambiandoResponsabilidad is not null
            || !_carterasPorEmpresa.TryGetValue(empresa.TenantId, out var operacion))
            return;

        _designandoPrincipalEn = empresa.TenantId;
        _errorEmpresasDelGestor = null;
        try
        {
            var resultado = await Mediator.Send(
                new DesignarGestorCaePrincipalCommand(operacion.AsignacionOperacionId, usuario.Id), _ciclo.Token);
            if (resultado.EsFallido)
            {
                _errorEmpresasDelGestor = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(TextosUsuarios["PrincipalDesignado", usuario.NombreCompleto, empresa.Nombre], TonoToast.Exito);
            var carteras = await Mediator.Send(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), _ciclo.Token);
            if (_usuarioAAsignarEmpresas?.Id != usuario.Id) return;
            _carterasPorEmpresa = carteras
                .GroupBy(c => c.TenantId)
                .ToDictionary(g => g.Key, g => g.FirstOrDefault(c => TieneCartera(c, usuario.Id)) ?? g.First());
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está.
        }
        finally
        {
            _designandoPrincipalEn = null;
        }
    }

    private void AlternarEmpresaDelGestor(Guid tenantId, bool marcada)
    {
        _errorEmpresasDelGestor = null;
        if (marcada)
            _empresasMarcadasDelGestor.Add(tenantId);
        else
            _empresasMarcadasDelGestor.Remove(tenantId);
    }

    private IReadOnlyList<ResponsabilidadDeGestorCae> _responsabilidades = [];
    private ResponsabilidadDeGestorCae? _retiradaPendiente;
    private Guid? _cambiandoResponsabilidad;

    private async Task CargarResponsabilidadesAsync(Guid usuarioId)
    {
        var filas = await Mediator.Send(new ObtenerResponsabilidadesDeGestorCaeQuery(usuarioId), _ciclo.Token);
        if (_usuarioAAsignarEmpresas?.Id == usuarioId)
            _responsabilidades = filas;
    }

    private async Task CambiarResponsabilidadAsync(ResponsabilidadDeGestorCae? fila, bool confirmar = false)
    {
        if (_usuarioAAsignarEmpresas is not { } usuario || fila is null || !_responsabilidades.Contains(fila)
            || _cambiandoResponsabilidad is not null || _guardandoEmpresasDelGestor || _designandoPrincipalEn is not null)
            return;

        if (fila.EsResponsable && !confirmar)
        {
            _retiradaPendiente = fila;
            return;
        }

        _cambiandoResponsabilidad = fila.TenantId;
        _errorEmpresasDelGestor = null;
        try
        {
            var resultado = fila.EsResponsable
                ? await Mediator.Send(new RetirarResponsabilidadInboundCommand(usuario.Id, fila.TenantId), _ciclo.Token)
                : await Mediator.Send(new AsignarResponsabilidadInboundCommand(usuario.Id, fila.TenantId), _ciclo.Token);
            if (resultado.EsFallido)
            {
                var mensaje = TextosUsuarios[resultado.Error.Codigo];
                _errorEmpresasDelGestor = mensaje.ResourceNotFound ? resultado.Error.Mensaje : mensaje.Value;
            }
            else
            {
                ToastService.Mostrar(fila.EsResponsable
                    ? TextosUsuarios["ResponsabilidadRetirada", usuario.NombreCompleto, fila.Nombre]
                    : TextosUsuarios["ResponsabilidadAsignada", usuario.NombreCompleto, fila.Nombre], TonoToast.Exito);
            }

            // Releer también tras un rechazo: la operación o la autoridad pueden haber cambiado.
            _responsabilidades = [];
            await CargarResponsabilidadesAsync(usuario.Id);
        }
        catch (OperationCanceledException) when (_ciclo.IsCancellationRequested)
        {
            // La pantalla ya no está.
        }
        catch (Exception)
        {
            _responsabilidades = [];
            _errorEmpresasDelGestor ??= TextosUsuarios["ResponsabilidadError"];
        }
        finally
        {
            _retiradaPendiente = null;
            _cambiandoResponsabilidad = null;
        }
    }

    private bool HayCambiosEnEmpresasDelGestor =>
        _empresasDelGestor.Any(e => e.EnCartera != _empresasMarcadasDelGestor.Contains(e.TenantId));

    /// <summary>Estado sin lista del ModalFormulario: si falló la carga, el motivo ya sale en su aviso fijo y aquí no se repite como «no hay empresas».</summary>
    private RenderFragment SinEmpresasAsignables => builder =>
    {
        if (_errorEmpresasDelGestor is not null) return;
        builder.OpenElement(0, "p");
        builder.AddContent(1, TextosUsuarios["AsignarEmpresasVacio"].Value);
        builder.CloseElement();
    };

    /// <summary>Por qué «Guardar» está deshabilitado (el kit lo exige: sin motivo no hay primario mudo). Cargando lo dice el propio kit.</summary>
    private string? MotivoGuardarEmpresasDeshabilitado =>
        _cargandoEmpresasDelGestor ? null
        : _empresasDelGestor.Count == 0 ? (_errorEmpresasDelGestor ?? TextosUsuarios["AsignarEmpresasVacio"].Value)
        : !HayCambiosEnEmpresasDelGestor ? TextosUsuarios["AsignarEmpresasSinCambios"].Value
        : null;

    private void CerrarAsignarEmpresas()
    {
        if (!_guardandoEmpresasDelGestor && _cambiandoResponsabilidad is null)
        {
            _retiradaPendiente = null;
            _usuarioAAsignarEmpresas = null;
        }
    }

    private async Task GuardarEmpresasDelGestorAsync()
    {
        if (_usuarioAAsignarEmpresas is not { } usuario || _guardandoEmpresasDelGestor || _cambiandoResponsabilidad is not null)
            return;

        var aAsignar = _empresasDelGestor
            .Where(e => !e.EnCartera && _empresasMarcadasDelGestor.Contains(e.TenantId)).Select(e => e.TenantId).ToList();
        var aRetirar = _empresasDelGestor
            .Where(e => e.EnCartera && !_empresasMarcadasDelGestor.Contains(e.TenantId)).Select(e => e.TenantId).ToList();
        if (aAsignar.Count == 0 && aRetirar.Count == 0)
        {
            _usuarioAAsignarEmpresas = null;
            return;
        }

        _guardandoEmpresasDelGestor = true;
        _errorEmpresasDelGestor = null;
        try
        {
            var resultado = await Mediator.Send(new AsignarCarteraGestorCaeCommand(usuario.Id, aAsignar, aRetirar), _ciclo.Token);
            if (resultado.EsFallido)
            {
                _errorEmpresasDelGestor = resultado.Error.Mensaje;
                return;
            }

            ToastService.Mostrar(TextosUsuarios["AsignarEmpresasGuardadas", usuario.NombreCompleto], TonoToast.Exito);
            _usuarioAAsignarEmpresas = null;
            await CargarAsync();
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está.
        }
        finally
        {
            _guardandoEmpresasDelGestor = false;
        }
    }

    // --- FS-25: desactivar con confirmación ---

    private UsuarioListaDto? _usuarioADesactivar;
    private CarteraDeUsuario? _carteraADesactivar;
    private bool _desactivando;
    private string? _errorDesactivar;

    /// <summary>
    /// Valor de «A nadie por ahora» en el selector de destino. No es un Guid: un destino se reconoce por
    /// <see cref="Guid.TryParse(string?, out Guid)"/>.
    /// </summary>
    private const string ValorANadiePorAhora = "nadie";

    /// <summary>Los Tenants beneficiarios enteros de la Asignación de Cartera del Gestor CAE a desactivar, por nombre.</summary>
    private IReadOnlyList<string> _organizacionesADesactivar = [];

    /// <summary>A quién se puede reasignar esa cartera: los demás Gestores CAE activos de la organización.</summary>
    private IReadOnlyList<UsuarioListaDto> _destinosDeCartera = [];

    /// <summary>
    /// La decisión del diálogo: vacío = sin elegir, <see cref="ValorANadiePorAhora"/> = «A nadie por ahora», o el Id del
    /// Gestor CAE de destino.
    /// </summary>
    private string _destinoDeCartera = string.Empty;

    /// <summary>El diálogo pregunta a quién pasan sus Tenants beneficiarios: se abrió con cartera.</summary>
    private bool DesactivarExigeDecision => _organizacionesADesactivar.Count > 0;

    private bool HayCambiosEnDesactivar => DesactivarExigeDecision && _destinoDeCartera.Length > 0;

    /// <summary>«Desactivar» deshabilitado hasta decidir, con el motivo a la vista (un primario mudo no existe, D-02 y D-06).</summary>
    private string? MotivoDesactivarDeshabilitado =>
        _carteraIlegible
            ? TextosUsuarios["DesactivarCarteraNoLegible"].Value
            : DesactivarExigeDecision && _destinoDeCartera.Length == 0 ? TextosUsuarios["DesactivarSinDecision"].Value : null;

    /// <summary>
    /// Tras un rechazo del Command la cartera no se pudo releer (falló, o volvió vacía cuando el Command dice que la
    /// hay): no se sabe qué decisión pedir, así que «Desactivar» solo podría fallar y queda deshabilitado con su motivo.
    /// </summary>
    private bool _carteraIlegible;

    /// <summary>Lo que el diálogo de desactivar enseña de la cartera de un Gestor CAE, leído en el momento.</summary>
    private sealed record CarteraParaDesactivar(
        CarteraDeUsuario? Interna, IReadOnlyList<string> Organizaciones, IReadOnlyList<UsuarioListaDto> Destinos);

    /// <summary>
    /// Lee en el momento (no la de la última carga de la lista) la cartera de un Gestor CAE: la Asignación de Cartera
    /// interna del Tenant activo, que el diálogo dice que se conserva, y sus Tenants beneficiarios enteros
    /// (<see cref="ObtenerCarteraDeGestorCaeQuery"/>), por los que el diálogo pregunta a qué Gestor CAE pasan (decisión
    /// de Chris del 2026-11-14). Ofrecer destinos es comodidad: quién vale como destino lo decide
    /// <see cref="CambiarActivacionUsuarioCommand"/> al confirmar. <paramref name="ignorarRolDeLaFila"/>: tras un
    /// <c>DecisionDeCarteraRequerida</c> el Command ya leyó el rol bajo el candado y la fila de la lista puede estar
    /// obsoleta, así que no se filtra por ella.
    /// </summary>
    private async Task<CarteraParaDesactivar> LeerCarteraADesactivarAsync(UsuarioListaDto usuarioLista, bool ignorarRolDeLaFila = false)
    {
        if (!ignorarRolDeLaFila && (usuarioLista.Rol != Roles.GestorCae || usuarioLista.EsOperadorDelegado))
            return new CarteraParaDesactivar(null, [], []);

        var carteras = await ObtenerCarterasVigentesAsync(_ciclo.Token);
        carteras.TryGetValue(usuarioLista.Id, out var interna);

        var organizaciones = await Mediator.Send(new ObtenerCarteraDeGestorCaeQuery(usuarioLista.Id), _ciclo.Token);
        var nombres = organizaciones.Where(o => o.EnCartera).Select(o => o.Nombre).ToList();
        var destinos = nombres.Count == 0
            ? []
            : _usuarios
                .Where(u => u.Id != usuarioLista.Id && u.Rol == Roles.GestorCae && u.Activo
                            && !u.PendienteActivacion && !u.EsOperadorDelegado)
                .OrderBy(u => u.NombreCompleto)
                .ToList();
        return new CarteraParaDesactivar(interna, nombres, destinos);
    }

    private void AplicarCarteraADesactivar(CarteraParaDesactivar cartera)
    {
        _carteraADesactivar = cartera.Interna;
        _organizacionesADesactivar = cartera.Organizaciones;
        _destinosDeCartera = cartera.Destinos;
    }

    /// <summary>Cada apertura del diálogo de desactivar: una lectura que llega tarde, de otra cuenta, no pisa a la actual.</summary>
    private int _aperturaDesactivar;

    /// <summary>
    /// Abre la confirmación de desactivar. Un Gestor CAE con Tenants beneficiarios enteros en su cartera obliga a
    /// decidir a quién pasan: sin elegir nada (ni «A nadie por ahora»), «Desactivar» no se puede pulsar.
    /// </summary>
    private async Task PedirDesactivacionAsync(UsuarioListaDto usuarioLista)
    {
        if (usuarioLista.Id == _usuarioActualId)
        {
            ToastService.Mostrar("No puedes desactivar tu propia cuenta.", TonoToast.Error);
            return;
        }

        var apertura = ++_aperturaDesactivar;
        try
        {
            var cartera = await LeerCarteraADesactivarAsync(usuarioLista);
            if (apertura != _aperturaDesactivar)
                return;

            AplicarCarteraADesactivar(cartera);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception excepcion)
        {
            Logger.LogError("Fallo al leer la cartera de {UsuarioId} para desactivarlo. {Diagnostico}", usuarioLista.Id, DiagnosticoExcepcion.Describir(excepcion));
            ToastService.Mostrar(TextosUsuarios["DesactivarErrorAlPreparar"].Value, TonoToast.Error);
            return;
        }

        _destinoDeCartera = string.Empty;
        _errorDesactivar = null;
        _carteraIlegible = false;
        _usuarioADesactivar = usuarioLista;
    }

    private void CerrarDesactivar()
    {
        _aperturaDesactivar++;
        _usuarioADesactivar = null;
        _carteraADesactivar = null;
        _organizacionesADesactivar = [];
        _destinosDeCartera = [];
        _destinoDeCartera = string.Empty;
        _errorDesactivar = null;
        _carteraIlegible = false;
    }

    /// <summary>
    /// Desactiva la cuenta y manda la decisión de cartera que el diálogo pidió: el Gestor CAE de destino, o
    /// <c>SinDestinoConfirmado</c> con «A nadie por ahora» (sus Tenants beneficiarios sin otro Gestor CAE quedan sin
    /// Gestor CAE y se avisa a los Administradores). Un diálogo abierto sin cartera no manda decisión. Si el Command
    /// rechaza la decisión (apareció una cartera mientras tanto, o el destino ya no vale) no desactiva nada: el diálogo
    /// sigue abierto con el motivo, relee la cartera y pide elegir de nuevo. La Asignación de Cartera interna se
    /// conserva (decisión del 2026-09-24 y 2026-11-16).
    /// </summary>
    private async Task ConfirmarDesactivacionAsync()
    {
        if (_usuarioADesactivar is not { } usuario || _desactivando)
            return;

        Guid? destino = null;
        var sinDestino = false;
        if (DesactivarExigeDecision)
        {
            if (_destinoDeCartera == ValorANadiePorAhora)
                sinDestino = true;
            else if (Guid.TryParse(_destinoDeCartera, out var elegido))
                destino = elegido;
            else
                return;
        }

        _desactivando = true;
        _errorDesactivar = null;
        try
        {
            var rechazo = await CambiarActivacionAsync(usuario, destino, sinDestino, erroresDeDecisionALlamante: true);
            if (rechazo is null)
            {
                CerrarDesactivar();
                return;
            }

            await ReabrirDecisionTrasRechazoAsync(usuario, rechazo, destino);
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está.
        }
        finally
        {
            _desactivando = false;
        }
    }

    /// <summary>
    /// El Command rechazó la decisión y no cambió nada. Se relee la cartera (sin fiarse del rol de la fila de la lista,
    /// que pudo cambiar), se descarta lo elegido y el diálogo dice por qué. Un destino que ya no vale deja de ofrecerse.
    /// </summary>
    private async Task ReabrirDecisionTrasRechazoAsync(UsuarioListaDto usuario, Error rechazo, Guid? destino)
    {
        _destinoDeCartera = string.Empty;
        Guid? destinoRechazado = destino is not null
            && (rechazo.Codigo == CambiarActivacionUsuarioCommandHandler.DestinoDesactivado.Codigo
                || rechazo.Codigo == CambiarActivacionUsuarioCommandHandler.DestinoPendienteDeActivar.Codigo)
            ? destino
            : null;
        try
        {
            AplicarCarteraADesactivar(await LeerCarteraADesactivarAsync(usuario, ignorarRolDeLaFila: true));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception excepcion)
        {
            Logger.LogError("Fallo al releer la cartera de {UsuarioId} para desactivarlo. {Diagnostico}", usuario.Id, DiagnosticoExcepcion.Describir(excepcion));
            QuitarDestinoRechazado(destinoRechazado);
            _carteraIlegible = true;
            _errorDesactivar = TextosUsuarios["DesactivarCarteraNoLegible"].Value;
            return;
        }

        QuitarDestinoRechazado(destinoRechazado);
        var pideDecision = rechazo.Codigo == CambiarActivacionUsuarioCommandHandler.DecisionDeCarteraRequerida.Codigo;
        _carteraIlegible = pideDecision && !DesactivarExigeDecision;
        _errorDesactivar = pideDecision
            ? (DesactivarExigeDecision
                ? TextosUsuarios["DesactivarDecisionRequerida"].Value
                : TextosUsuarios["DesactivarCarteraNoLegible"].Value)
            : rechazo.Mensaje;
    }

    /// <summary>Un destino que el Command rechazó por su estado (desactivado, pendiente de activar) deja de ofrecerse.</summary>
    private void QuitarDestinoRechazado(Guid? destino)
    {
        if (destino is { } descartado)
            _destinosDeCartera = _destinosDeCartera.Where(x => x.Id != descartado).ToList();
    }

    /// <summary>
    /// Las cuentas con un cambio de activación en vuelo. A prueba de doble
    /// clic por fila, no por pantalla: desactivar a una persona no debe
    /// impedir desactivar a otra mientras la primera viaja.
    /// </summary>
    private readonly HashSet<Guid> _cambiandoActivacionDe = [];

    /// <summary>A prueba de doble clic, mismo criterio que <see cref="_cambiandoActivacionDe"/>.</summary>
    private readonly HashSet<Guid> _reenviandoCredencialesDe = [];

    /// <summary>Distingue el modal reutilizado de "enlace de activación" entre alta y reenvío.</summary>
    private bool _reenvioEnCurso;

    /// <summary>
    /// Revisión de Codex (2026-09-18): el modal de reenvío no puede titularse
    /// "Correo reenviado" ni decir que el envío ocurrió cuando
    /// <c>EnviarCorreoActivacionAsync</c> falló — el toast de error ya lo dice,
    /// pero el modal repetía la afirmación contraria.
    /// </summary>
    private bool _reenvioFallido;

    // ── Ficha de edición (Flujos 14): cabecera, enlace nuevo y modal del enlace ──

    /// <summary>La fila de la lista que se está editando: de ella salen el estado, el último acceso y la 2FA de la cabecera.</summary>
    private UsuarioListaDto? FilaEnEdicion =>
        _editandoId is { } id ? _usuarios.FirstOrDefault(u => u.Id == id) : null;

    private bool _generandoEnlaceNuevo;

    /// <summary>
    /// El modal del enlace viene de «Generar enlace nuevo» en la ficha: no se ha enviado ningún correo, y lo que
    /// importa es que el enlace anterior ya no vale. Distinto del reenvío (que sí envía) y del alta.
    /// </summary>
    private bool _enlaceNuevoGenerado;

    private bool _enlaceCopiado;
    private int _versionCopia;

    private (TonoBadge Tono, string Texto) EstadoDeLaFicha(UsuarioListaDto fila) =>
        fila.BloqueadaTemporalmente ? (TonoBadge.Advertencia, TextosUsuarios["EstadoBloqueadaTemporalmente"].Value)
        : fila.PendienteActivacion ? (TonoBadge.Advertencia, TextosUsuarios["EstadoPendiente"].Value)
        : fila.Activo ? (TonoBadge.Exito, TextosUsuarios["EstadoActivo"].Value)
        : (TonoBadge.Peligro, TextosUsuarios["EstadoDesactivado"].Value);

    /// <summary>«Hoy 08:02», «Ayer 18:40» o la fecha completa, en hora peninsular; sin actividad registrada, «Aún no ha entrado».</summary>
    private string TextoUltimoAcceso(UsuarioListaDto fila)
    {
        if (fila.UltimaActividadUtc is not { } utc)
            return TextosUsuarios["UltimoAccesoNunca"].Value;

        var local = utc.EnHoraPeninsular();
        var hoy = DateTime.UtcNow.EnHoraPeninsular().Date;
        var hora = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == hoy) return TextosUsuarios["UltimoAccesoHoy", hora].Value;
        if (local.Date == hoy.AddDays(-1)) return TextosUsuarios["UltimoAccesoAyer", hora].Value;
        return local.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
    }

    private string TextoDosFactores(UsuarioListaDto fila) =>
        fila.DosFactoresActivo ? TextosUsuarios["DosFactoresActivado"].Value : TextosUsuarios["DosFactoresNoActivado"].Value;

    private string TituloEnlaceActivacion =>
        _enlaceNuevoGenerado ? TextosUsuarios["EnlaceTitulo"].Value
        : _envioCorreoEnVuelo ? TextosUsuarios["EnvioCorreoEnCursoTitulo"].Value
        : _reenvioEnCurso
            ? (_reenvioFallido ? TextosUsuarios["EnlaceTituloFallido"].Value
                : _reenvioTrasCorregirCorreo ? TextosUsuarios["CorregirCorreoTituloHecho"].Value
                : TextosUsuarios["EnlaceTituloReenviado"].Value)
        // Alta cuyo correo no salió: no es un reenvío, pero el enlace es la única vía.
        : _reenvioFallido ? TextosUsuarios["ReenvioCorreoFallido"].Value
        : TextosUsuarios["EnlaceTitulo"].Value;

    private string TextoGuardarUsuario =>
        _editandoId is null ? TextosUsuarios["AltaGuardar"].Value : TextosUsuarios["FormularioGuardar"].Value;

    /// <summary>
    /// Por qué «Crear y enviar enlace» no se puede pulsar todavía (estado «Vacío» de la maqueta): sin nombre y correo no hay
    /// a quién enviar el enlace. En la edición no aplica (el correo es el de la cuenta). Antes, la comprobación del CIF.
    /// </summary>
    private string? MotivoGuardarUsuarioDeshabilitado =>
        _buscandoCliente ? TextosUsuarios["GuardarComprobandoCif"].Value
        : _editandoId is null && (string.IsNullOrWhiteSpace(_email) || string.IsNullOrWhiteSpace(_nombreCompleto))
            ? TextosUsuarios["AltaGuardarSinDatos"].Value
        : null;

    /// <summary>
    /// «Generar enlace nuevo» desde la ficha de una cuenta pendiente. Mismo <see cref="GenerarActivacionUsuarioCommand"/>
    /// que «Reenviar correo de activación», sin enviar correo: el enlace anterior deja de valer (Application cambia el
    /// sello de seguridad) y el nuevo se enseña en el modal para entregarlo por otra vía. Application revalida que la
    /// cuenta siga pendiente y quién puede.
    /// </summary>
    private async Task GenerarEnlaceNuevoAsync()
    {
        if (_generandoEnlaceNuevo || _editandoId is not { } id) return;
        _generandoEnlaceNuevo = true;

        try
        {
            var activacion = await Mediator.Send(new GenerarActivacionUsuarioCommand(id), _ciclo.Token);
            if (activacion.EsFallido)
            {
                ToastService.MostrarError(activacion.Error);
                // La persona se activó entretanto: la ficha ya no tiene nada que ofrecer.
                if (activacion.Error.Codigo == GenerarActivacionUsuarioCommandHandler.YaActivada.Codigo)
                    await CargarAsync();
                return;
            }

            _reenvioEnCurso = false;
            _reenvioFallido = false;
            _reenvioTrasCorregirCorreo = false;
            // Un correo anterior aún en vuelo no habla de este enlace: su aviso ya no toca el modal.
            _envioCorreoEnVuelo = false;
            _enlaceNuevoGenerado = true;
            ActualizarVersionTrasEmision(id, activacion.Valor);
            _enlaceActivacion = EnlaceActivacion(id, activacion.Valor.TokenCodificado);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _generandoEnlaceNuevo = false;
        }
    }

    private void ActualizarVersionTrasEmision(Guid id, ActivacionEmitida emision)
    {
        // La ficha y la fila se leyeron por separado. Cada una solo puede incorporar
        // nuestra escritura si seguía al día justo antes de emitir el enlace.
        if (_editandoId == id && VersionCuenta.Coincide(_versionCuenta, emision.VersionAnterior))
            _versionCuenta = emision.VersionNueva;

        _usuarios = _usuarios.Select(fila =>
            fila.Id == id && VersionCuenta.Coincide(fila.Version, emision.VersionAnterior)
                ? fila with { Version = emision.VersionNueva }
                : fila).ToList();
    }

    private void CerrarEnlaceActivacion()
    {
        _enlaceActivacion = null;
        _enlaceNuevoGenerado = false;
        _envioCorreoEnVuelo = false;
        _enlaceCopiado = false;
        _versionCopia++;
    }

    /// <summary>
    /// «Copiar enlace»: portapapeles por el módulo común, aviso y el botón confirma «✓ Copiado» durante 2 s (maqueta).
    /// </summary>
    private async Task CopiarEnlaceAsync()
    {
        if (string.IsNullOrEmpty(_enlaceActivacion)) return;

        try
        {
            await using var modulo = await Js.InvokeAsync<Microsoft.JSInterop.IJSObjectReference>("import", "./js/clipboard.js");
            await modulo.InvokeVoidAsync("copiarAlPortapapeles", _enlaceActivacion);
        }
        catch (Exception)
        {
            ToastService.Mostrar(TextosUsuarios["EnlaceNoCopiado"], TonoToast.Error);
            return;
        }

        ToastService.Mostrar(TextosUsuarios["EnlaceCopiadoAviso"], TonoToast.Exito);
        _enlaceCopiado = true;
        _ = RestablecerCopiaAsync(++_versionCopia);
    }

    private async Task RestablecerCopiaAsync(int version)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _ciclo.Token);
            await InvokeAsync(() =>
            {
                if (version != _versionCopia) return;
                _enlaceCopiado = false;
                StateHasChanged();
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private UsuarioListaDto? _usuarioAEliminar;
    private bool _eliminandoUsuario;

    private UsuarioListaDto? _usuarioARestablecerSegundoFactor;
    private bool _restableciendoSegundoFactor;

    /// <summary>
    /// Solo presentación: un Operador Delegado es una cuenta de otro Tenant, y la
    /// propia se recupera con un código de recuperación. El servidor lo vuelve a
    /// comprobar todo, incluido que quien pulsa sea Administrador.
    /// </summary>
    private bool PuedeOfrecerRestablecerSegundoFactor(UsuarioListaDto usuario) =>
        _usuarioActualEsAdministrador && usuario.DosFactoresActivo && !usuario.EsOperadorDelegado
        && usuario.Id != _usuarioActualId;

    /// <summary>
    /// Solo presentación, espejo de
    /// <see cref="AutoridadSobreCuentas.VerificarActivacionDeCuentaAdministradorAsync"/>: el
    /// enlace de activación de una cuenta pendiente Administrador —o sin rol, que se lista
    /// con «—»— solo lo reenvía o corrige un Administrador. A Dirección CAE no se le ofrece
    /// un botón que el servidor iba a rechazar al pulsarlo.
    /// </summary>
    private bool PuedeOfrecerEnlaceDeActivacion(UsuarioListaDto usuario) =>
        _usuarioActualEsAdministrador
        || (usuario.Rol != Roles.Administrador && AutoridadSobreCuentas.RolesExistentes.Contains(usuario.Rol));

    /// <summary>
    /// Solo presentación, espejo de <see cref="DesbloquearCuentaUsuarioCommand"/>: nadie desbloquea su propia cuenta,
    /// y la de un Administrador solo la desbloquea otro Administrador.
    /// </summary>
    private bool PuedeOfrecerDesbloquear(UsuarioListaDto usuario) =>
        usuario.BloqueadaTemporalmente && usuario.Id != _usuarioActualId
        && (_usuarioActualEsAdministrador || usuario.Rol != Roles.Administrador);

    private bool _desbloqueando;

    private async Task DesbloquearAsync(UsuarioListaDto usuario)
    {
        if (_desbloqueando) return;

        _desbloqueando = true;
        try
        {
            var resultado = await Mediator.Send(new DesbloquearCuentaUsuarioCommand(usuario.Id), _ciclo.Token);
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);

                // El bloqueo venció o la cuenta cambió: la fila que se ve ya no es cierta.
                if (resultado.Error.Codigo == AutoridadSobreCuentas.SinBloqueoTemporal.Codigo
                    || resultado.Error.Codigo == AutoridadSobreCuentas.CuentaCambioMientrasDesbloqueabas.Codigo
                    || resultado.Error.Codigo == AutoridadSobreCuentas.CuentaInexistente.Codigo)
                    await CargarAsync();
                return;
            }

            ToastService.Mostrar(TextosUsuarios["DesbloquearHecho", usuario.NombreCompleto], TonoToast.Exito);
            await CargarAsync();
        }
        catch (OperationCanceledException)
        {
            // La pantalla ya no está.
        }
        catch (Exception excepcion)
        {
            Logger.LogError("Fallo al desbloquear al usuario {UsuarioId}. {Diagnostico}", usuario.Id, DiagnosticoExcepcion.Describir(excepcion));
            ToastService.Mostrar(TextosUsuarios["DesbloquearError"].Value, TonoToast.Error);
        }
        finally
        {
            _desbloqueando = false;
        }
    }

    private void PedirRestablecerSegundoFactor(UsuarioListaDto usuario)
    {
        if (!_restableciendoSegundoFactor) _usuarioARestablecerSegundoFactor = usuario;
    }

    private void CerrarRestablecerSegundoFactor(bool visible)
    {
        if (!visible && !_restableciendoSegundoFactor) _usuarioARestablecerSegundoFactor = null;
    }

    private async Task RestablecerSegundoFactorAsync()
    {
        if (_usuarioARestablecerSegundoFactor is not { } usuarioLista || _restableciendoSegundoFactor) return;

        _restableciendoSegundoFactor = true;
        try
        {
            var resultado = await Mediator.Send(new RestablecerSegundoFactorCommand(usuarioLista.Id), _ciclo.Token);
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar(TextosUsuarios["RestablecerSegundoFactorHecho", usuarioLista.Email], TonoToast.Exito);
            _usuarioARestablecerSegundoFactor = null;
            await CargarAsync();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _restableciendoSegundoFactor = false;
        }
    }

    private string MensajeRestablecerSegundoFactor => _usuarioARestablecerSegundoFactor is null
        ? string.Empty
        : TextosUsuarios["RestablecerSegundoFactorMensaje", _usuarioARestablecerSegundoFactor.Email];

    private string MensajeEliminacion => _usuarioAEliminar is null
        ? string.Empty
        : $"Se eliminará la cuenta «{_usuarioAEliminar.Email}». Nunca llegó a tener contraseña, así que no hay sesión ni historial que perder. No se puede deshacer.";
}
