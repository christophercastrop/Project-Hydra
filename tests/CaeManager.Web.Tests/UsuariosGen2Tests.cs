using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.BuscarEmpresaPorCif;
using CaeManager.Application.Tenants;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.CorregirCorreoCuentaPendiente;
using CaeManager.Application.Usuarios.Commands.CrearUsuario;
using CaeManager.Application.Usuarios.Commands.DesbloquearCuentaUsuario;
using CaeManager.Application.Usuarios.Commands.EditarUsuario;
using CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.RestablecerSegundoFactor;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Commands.DesignarGestorCaePrincipal;
using CaeManager.Application.Usuarios.Queries.ObtenerCarteraDeGestorCae;
using CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;
using CaeManager.Application.Usuarios.Queries.ObtenerResponsabilidadesDeGestorCae;
using CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;
using CaeManager.Application.Usuarios.Queries.ObtenerEmpresasAsignablesEnAlta;
using CaeManager.Application.Operaciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Application.Usuarios.Queries.ObtenerRolesNoAsignables;
using CaeManager.Domain.Common;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ApplicationUser = CaeManager.Infrastructure.Identity.ApplicationUser;
using PaginaUsuarios = CaeManager.Web.Features.Usuarios.Pages.Usuarios;
using RolesIdentidad = CaeManager.Infrastructure.Identity.Roles;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla de Usuarios contra su mockup Gen 2 («Usuarios TALVEG.dc.html»).
///
/// <para>
/// <b>Qué observa.</b> El marcado que el rediseño fija (cabecera integrable
/// por la primitiva, columnas y rótulo accesible de acciones, la marca «tú»,
/// el encuadre del permiso sobre documentos sensibles, las pistas del CIF) y,
/// sobre todo, el <b>efecto</b> de escribir: qué llega a Identity al crear y
/// al editar, qué NO llega cuando la regla de autoconcesión lo impide, y qué
/// pasa cuando el guardado falla o se hace doble clic.
/// </para>
///
/// <para>
/// <b>Qué NO observa.</b> El acotado al tenant de las cuatro lecturas del
/// directorio —eso lo decide <see cref="DirectorioUsuariosTenant"/> contra
/// PostgreSQL, y aquí se sustituyen por <see cref="FuenteUsuariosFalsa"/> a
/// través de los métodos virtuales de la página—, la política
/// <c>[Authorize(Roles = …)]</c> de la ruta, que bUnit no aplica, ni el envío
/// real del correo de activación.
/// </para>
/// </summary>
public partial class UsuariosGen2Tests : BunitContext
{
    /// <summary><see cref="Modal"/> y <see cref="MenuAcciones"/> mueven el foco por JS al abrirse.</summary>
    public UsuariosGen2Tests()
    {
        Services.AddSeguridadCuentaDePrueba();
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
    }

    private static readonly Guid TenantDelArnes = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid MartaId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid JonId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid AnderId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid IkerId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid EmpresaId = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private readonly FuenteUsuariosFalsa _fuente = new();
    private readonly ToastService _toasts = new();
    private readonly MediatorFalso _mediador = new();
    private readonly CatalogoCarteraFalso _catalogo = new();
    private readonly HashSet<Guid> _outboundCerrados = [];
    private readonly AvisoSinGestorCaeRegistrado _aviso = new();
    private readonly CorreoFalso _correo = new();
    private readonly UserManagerFalso _identidad = new();
    private bool _porEncargoPleno;

    // ---------------------------------------------------------------- dobles

    /// <summary>
    /// Las cuatro lecturas del directorio, controladas por el test. Cada una
    /// lleva su número de llamada (1, 2, 3…) para poder responder distinto a
    /// la carga inicial, al reintento y a la recarga posterior a una
    /// escritura, y para poder retener una respuesta y resolverla fuera de
    /// orden.
    /// </summary>
    public sealed class FuenteUsuariosFalsa
    {
        public Func<int, Task<IReadOnlyList<ApplicationUser>>> Visibles { get; set; } =
            _ => Task.FromResult<IReadOnlyList<ApplicationUser>>([]);

        public Error? FalloAlDesbloquear { get; set; }

        public Func<int, IReadOnlyDictionary<Guid, string>> RolesDelegados { get; set; } =
            _ => new Dictionary<Guid, string>();

        public Func<int, IReadOnlyDictionary<Guid, CarteraDeUsuario>> Carteras { get; set; } =
            _ => new Dictionary<Guid, CarteraDeUsuario>();

        /// <summary>Por defecto, la organización no opera ninguna Empresa gestionada.</summary>
        public Func<EmpresasGestionadasDeLaOrganizacion> EmpresasGestionadas { get; set; } =
            () => EmpresasGestionadasDeLaOrganizacion.Ninguna;

        public Func<string, IReadOnlyList<ApplicationUser>> EnRol { get; set; } = _ => [];

        /// <summary>El rol de cada cuenta: por defecto, el que tenga en el <see cref="UserManagerFalso"/> del arnés.</summary>
        public Func<IReadOnlyDictionary<Guid, string>> RolesDeCuentas { get; set; } = () => new Dictionary<Guid, string>();

        /// <summary>Por defecto, ninguna cuenta del arnés inicia sesión por SSO — ver <see cref="UsuariosControlados.ObtenerIdsConLoginExternoAsync"/>.</summary>
        public Func<IReadOnlySet<Guid>> IdsConLoginExterno { get; set; } = () => new HashSet<Guid>();

        /// <summary>Por defecto, ninguna cuenta del arnés tiene vínculo operativo — ver <see cref="GestionCuentasControlada"/>.</summary>
        public Func<Guid, bool> TieneVinculoOperativo { get; set; } = _ => false;

        /// <summary>Por defecto, toda cuenta es propia del tenant activo — ver <see cref="GestionCuentasControlada"/>.</summary>
        public Func<Guid, bool> EsPropia { get; set; } = _ => true;

        public int LlamadasVisibles { get; set; }
        public int LlamadasRolesDelegados { get; set; }
        public int LlamadasCarteras { get; set; }
        public List<string> RolesConsultados { get; } = [];

        /// <summary>Los tokens con los que la página pidió la lista, para poder comprobar que se cancelan al retirarse.</summary>
        public List<CancellationToken> TokensDeCarga { get; } = [];

        /// <summary>Cuánto espera la página al correo de activación antes de darlo por fallido.</summary>
        public TimeSpan TopeEnvioCorreo { get; set; } = TimeSpan.FromSeconds(30);
    }

    /// <summary>La página real con su directorio sustituido; el resto —marcado, reglas, escrituras— es el suyo.</summary>
    public sealed class UsuariosControlados : PaginaUsuarios
    {
        [Microsoft.AspNetCore.Components.Inject] private FuenteUsuariosFalsa Fuente { get; set; } = default!;

        protected override Task<IReadOnlyList<ApplicationUser>> ObtenerUsuariosVisiblesAsync(CancellationToken cancellationToken)
        {
            Fuente.TokensDeCarga.Add(cancellationToken);
            return Fuente.Visibles(++Fuente.LlamadasVisibles);
        }

        protected override Task<IReadOnlyDictionary<Guid, string>> ObtenerRolesDelegadosAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Fuente.RolesDelegados(++Fuente.LlamadasRolesDelegados));

        protected override Task<IReadOnlyDictionary<Guid, CarteraDeUsuario>> ObtenerCarterasVigentesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Fuente.Carteras(++Fuente.LlamadasCarteras));

        protected override Task<EmpresasGestionadasDeLaOrganizacion> ObtenerEmpresasGestionadasAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Fuente.EmpresasGestionadas());

        protected override Task<IReadOnlyList<CuentaVisibleEnRol>> ObtenerVisiblesEnRolAsync(string rol, CancellationToken cancellationToken)
        {
            Fuente.RolesConsultados.Add(rol);
            return Task.FromResult<IReadOnlyList<CuentaVisibleEnRol>>(Fuente.EnRol(rol)
                .Select(u => new CuentaVisibleEnRol(u.Id, u.NombreCompleto, u.Email, u.Avatar))
                .ToList());
        }

        protected override Task<IReadOnlySet<Guid>> ObtenerIdsConLoginExternoAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken) =>
            Task.FromResult(Fuente.IdsConLoginExterno());

        protected override Task<IReadOnlyDictionary<Guid, string>> ObtenerRolesDeCuentasAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken) =>
            Task.FromResult(Fuente.RolesDeCuentas());

        protected override TimeSpan TopeEnvioCorreoActivacion => Fuente.TopeEnvioCorreo;

        /// <summary>
        /// Una segunda carga mientras la primera sigue retenida. Desde la
        /// interfaz no se llega: durante una carga solo hay esqueleto.
        /// </summary>
        public Task RecargarAsync() => CargarAsync();
    }

    /// <summary>
    /// El adaptador de Identity real (<see cref="GestionCuentasUsuarioIdentity"/>)
    /// sobre el <see cref="UserManagerFalso"/> del arnés, con sus dos lecturas de
    /// directorio sustituidas por la fuente del test. Los Commands de
    /// <c>Usuarios/Commands</c> corren de verdad (ver <see cref="MediatorFalso.Despachar"/>):
    /// lo que se observa en <c>_identidad</c> es el efecto de la página, su
    /// Command y el adaptador juntos. Por defecto toda cuenta es propia: los
    /// Operadores Delegados los cubre <c>FronteraDeTenantEnGestionDeUsuariosTests</c>
    /// contra PostgreSQL real, que es la capa que garantiza esa propiedad.
    /// </summary>
    private sealed class GestionCuentasControlada(
        UserManager<ApplicationUser> userManager, DirectorioUsuariosTenant directorio, FuenteUsuariosFalsa fuente)
        : GestionCuentasUsuarioIdentity(userManager, new PuertaAccesoDatos(), directorio, ContextoSinProveedor()), IGestionCuentasUsuario
    {
        // Lo que responde el adaptador ante un choque lo cubre DesbloqueoDeCuentaBajoRuntimeTests: aquí se ve qué hace la página.
        Task<Result> IGestionCuentasUsuario.LevantarBloqueoTemporalAsync(Guid usuarioId, CancellationToken cancellationToken) =>
            fuente.FalloAlDesbloquear is { } fallo
                ? Task.FromResult(Result.Fallo(fallo))
                : LevantarBloqueoTemporalAsync(usuarioId, cancellationToken);

        // El contexto del arnés no tiene proveedor: no hay nada rastreado que soltar.
        protected override void DesengancharCuenta(Guid usuarioId) { }
        protected override Task<bool> TieneLoginExternoAsync(ApplicationUser usuario) => Task.FromResult(false);
        public override Task<bool> EsPropiaDelTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(fuente.EsPropia(usuarioId));

        public override Task<bool> TieneVinculoOperativoAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(fuente.TieneVinculoOperativo(usuarioId));
    }

    /// <summary>
    /// Quién envía los Commands: el mismo actor y rol que <see cref="AutenticacionFalsa"/>.
    /// El Tenant de origen es el del arnés salvo que el test declare roles no
    /// asignables o un encargo pleno de administración en otro Tenant propietario.
    /// </summary>
    private sealed class UsuarioActualFalso(Guid usuarioId, string rol, Func<bool> enWorkspaceAjeno) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Guid TenantOrigenId => enWorkspaceAjeno() ? Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb") : TenantDelArnes;
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(TenantOrigenId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    /// <summary>
    /// Registra lo que la página le pide a Identity: qué cuentas se crean, con
    /// qué permiso, a qué rol se asignan y qué se actualiza.
    /// </summary>
    private sealed class UserManagerFalso() : UserManager<ApplicationUser>(
        new AlmacenQueNadieDebeTocar(), null!, null!, null!, null!, null!, null!, null!, null!)
    {
        public Dictionary<Guid, ApplicationUser> Cuentas { get; } = [];
        public Dictionary<Guid, List<string>> RolesPorCuenta { get; } = [];

        public List<ApplicationUser> Creadas { get; } = [];
        public List<(Guid UsuarioId, string Rol)> Asignaciones { get; } = [];
        public List<Guid> Actualizadas { get; } = [];

        public IdentityResult ResultadoDeCrear { get; set; } = IdentityResult.Success;
        public IdentityResult ResultadoDeAsignarRol { get; set; } = IdentityResult.Success;
        public IdentityResult ResultadoDeQuitarRol { get; set; } = IdentityResult.Success;
        public IdentityResult ResultadoDeActualizar { get; set; } = IdentityResult.Success;
        public Exception? FalloAlActualizar { get; set; }

        /// <summary>Lo que deja en el contexto el guardado antes de fallar.</summary>
        public Action<ApplicationUser>? AlActualizar { get; set; }

        public override Task<ApplicationUser?> FindByIdAsync(string userId) =>
            Task.FromResult(Cuentas.GetValueOrDefault(Guid.Parse(userId)));

        public override Task<IList<string>> GetRolesAsync(ApplicationUser user) =>
            Task.FromResult<IList<string>>(RolesPorCuenta.GetValueOrDefault(user.Id, []).ToList());

        /// <summary>Mientras no se complete, el alta sigue en curso.</summary>
        public TaskCompletionSource? CreacionRetenida { get; set; }

        public override async Task<IdentityResult> CreateAsync(ApplicationUser user)
        {
            if (!ResultadoDeCrear.Succeeded) return ResultadoDeCrear;
            if (CreacionRetenida is not null) await CreacionRetenida.Task;

            Creadas.Add(user);
            Cuentas[user.Id] = user;
            return IdentityResult.Success;
        }

        public override Task<IdentityResult> AddToRoleAsync(ApplicationUser user, string role)
        {
            if (!ResultadoDeAsignarRol.Succeeded) return Task.FromResult(ResultadoDeAsignarRol);

            Asignaciones.Add((user.Id, role));
            RolesPorCuenta[user.Id] = [role];
            return Task.FromResult(IdentityResult.Success);
        }

        public override Task<IdentityResult> RemoveFromRolesAsync(ApplicationUser user, IEnumerable<string> roles)
        {
            if (!ResultadoDeQuitarRol.Succeeded) return Task.FromResult(ResultadoDeQuitarRol);

            RolesPorCuenta[user.Id] = [];
            return Task.FromResult(IdentityResult.Success);
        }

        public override Task<IdentityResult> UpdateAsync(ApplicationUser user)
        {
            AlActualizar?.Invoke(user);
            if (FalloAlActualizar is not null) throw FalloAlActualizar;
            if (!ResultadoDeActualizar.Succeeded) return Task.FromResult(ResultadoDeActualizar);

            Actualizadas.Add(user.Id);
            Cuentas[user.Id] = user;
            return Task.FromResult(IdentityResult.Success);
        }

        public List<Guid> Eliminadas { get; } = [];
        public IdentityResult ResultadoDeEliminar { get; set; } = IdentityResult.Success;

        public override Task<IdentityResult> DeleteAsync(ApplicationUser user)
        {
            if (!ResultadoDeEliminar.Succeeded) return Task.FromResult(ResultadoDeEliminar);

            Eliminadas.Add(user.Id);
            Cuentas.Remove(user.Id);
            return Task.FromResult(IdentityResult.Success);
        }

        /// <summary>
        /// Si está puesto, la generación del token de activación se queda
        /// retenida. Es el punto del alta que va DESPUÉS de crear la cuenta y
        /// ANTES de cerrar el formulario: justo donde tiene que llegar el
        /// segundo clic para que la prueba del doble clic mida algo.
        /// </summary>
        public TaskCompletionSource<string>? TokenRetenido { get; set; }

        public override Task<string> GeneratePasswordResetTokenAsync(ApplicationUser user) =>
            TokenRetenido?.Task ?? Task.FromResult("token-de-prueba");

        /// <summary>
        /// Sin este override, la base pide el <see cref="IUserLoginStore{TUser}"/>
        /// al almacén falso — que lo rechaza a propósito (<c>AlmacenQueNadieDebeTocar</c>)
        /// — y <c>EsPendienteActivacionAsync</c> revienta al comprobarlo, tumbando
        /// toda la carga de la lista. Ninguna cuenta de este arnés es SSO.
        /// </summary>
        public override Task<IList<UserLoginInfo>> GetLoginsAsync(ApplicationUser user) =>
            Task.FromResult<IList<UserLoginInfo>>([]);
    }

    /// <summary>Sin base de datos no hay transacción que abrir: ejecuta la operación tal cual.</summary>
    private sealed class TransaccionDirecta : CaeManager.Application.Common.ITransaccionDeComando
    {
        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            operacion(cancellationToken);
    }

    /// <summary>
    /// La regla del último Administrador se prueba en Application y contra PostgreSQL; aquí
    /// siempre hay otro.
    /// </summary>
    private sealed class OtroAdministradorSiempre : CaeManager.Application.Usuarios.IAdministradoresDelTenant
    {
        public Task BloquearAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EsElUltimoAdministradorAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    /// <summary>El candado de cartera se prueba contra PostgreSQL; aquí no protege nada.</summary>
    private sealed class SinBloqueoCartera : CaeManager.Application.Clientes.IBloqueoCarteraUsuario
    {
        public Task BloquearExclusivoAsync(Guid usuarioId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task BloquearCompartidoAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class CorreoFalso : IEmailService
    {
        public List<(string Destinatario, string Cuerpo)> Enviados { get; } = [];
        public Result? ResultadoForzado { get; set; }

        /// <summary>Un servidor que no contesta hasta que el test lo decide (o nunca).</summary>
        public TaskCompletionSource<Result>? Retenido { get; set; }

        /// <summary>Un servicio que revienta en vez de devolver un resultado.</summary>
        public Exception? Lanza { get; set; }

        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo, string? responderA = null, CancellationToken cancellationToken = default)
        {
            Enviados.Add((destinatarioEmail, cuerpoHtml));
            if (Lanza is not null) throw Lanza;
            return Retenido?.Task ?? Task.FromResult(ResultadoForzado ?? Result.Exito());
        }
    }

    private sealed class MediatorFalso : IMediator
    {
        public Dictionary<string, EmpresaPorCifDto> EmpresasPorCif { get; } = [];
        public ListaSegura<object> Enviadas { get; } = [];

        /// <summary>
        /// Lo que respondería Application en este Context Workspace: vacío en
        /// el Tenant de origen; Administrador y Dirección CAE en uno cruzado.
        /// </summary>
        public IReadOnlyList<string> RolesNoAsignables { get; set; } = [];

        /// <summary>Si devuelve una tarea para la petición, esa es la respuesta: permite retenerla y resolverla fuera de orden.</summary>
        public Func<object, Task<object?>?>? Retener { get; set; }

        /// <summary>
        /// Los Commands y la Query de cuentas de <c>Usuarios</c> no se simulan: se
        /// pasan a su handler real (lo monta <see cref="Renderizar"/>).
        /// </summary>
        public Func<object, CancellationToken, Task<object?>>? Despachar { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);

            if (Despachar is not null && request is CrearUsuarioCommand or EditarUsuarioCommand
                    or CambiarActivacionUsuarioCommand or EliminarUsuarioPendienteCommand or DesbloquearCuentaUsuarioCommand
                    or GenerarActivacionUsuarioCommand or CorregirCorreoCuentaPendienteCommand or ObtenerCuentaUsuarioQuery
                    or ObtenerEmpresasAsignablesEnAltaQuery or AsignarCarteraGestorCaeCommand or ObtenerCarteraDeGestorCaeQuery or ObtenerPersonasConCarteraQuery or DesignarGestorCaePrincipalCommand
                    or ObtenerResponsabilidadesDeGestorCaeQuery or AsignarResponsabilidadInboundCommand or RetirarResponsabilidadInboundCommand
                    or ObtenerEquipoDeCoordinadorQuery)
                return (TResponse)(await Despachar(request, cancellationToken))!;

            // TResponse es anulable en las dos consultas de esta pantalla
            // (EmpresaPorCifDto?, ClienteDetalleDto?): "no encontrado" es una
            // respuesta válida, no un fallo.
            var respuesta = Retener?.Invoke(request) is { } retenida
                ? await retenida
                : Responder(request);

            return (TResponse)respuesta!;
        }

        private object? Responder(object request) => request switch
        {
            BuscarEmpresaPorCifQuery q => EmpresasPorCif.GetValueOrDefault(q.Cif.Trim().ToUpperInvariant()),
            ObtenerClientePorIdQuery => null,
            ObtenerRolesNoAsignablesQuery => RolesNoAsignables,
            RestablecerSegundoFactorCommand => Result.Exito(),
            _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
        };

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>El aviso a los Administradores se prueba en Application; esta pantalla no lo mira.</summary>
    private sealed class AvisoSinGestorCaeRegistrado
        : CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario.IAvisoDeCarteraSinGestorCae
    {
        /// <summary>Cada aviso emitido: el Gestor CAE desactivado y los Tenants beneficiarios que quedaron sin Gestor CAE.</summary>
        public List<(string Desactivado, IReadOnlyList<Guid> SinGestorCae)> Avisos { get; } = [];

        public Task AvisarAsync(
            Guid operadorTenantId, string nombreDesactivado,
            IReadOnlyList<TenantEnCarteraDeGestor> sinGestorCae, CancellationToken cancellationToken)
        {
            Avisos.Add((nombreDesactivado, sinGestorCae.Select(t => t.PropietarioTenantId).ToList()));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// La transacción de Application deshace lo escrito si el Command falla; la directa no. Para observar que una
    /// desactivación rechazada no deja la cuenta bloqueada (p. ej. <c>DecisionDeCarteraRequerida</c>), se restaura el
    /// bloqueo de cada cuenta del arnés cuando la operación termina en fallo.
    /// </summary>
    private sealed class TransaccionQueDeshaceSiFalla(UserManagerFalso identidad) : CaeManager.Application.Common.ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            var antes = identidad.Cuentas.ToDictionary(c => c.Key, c => c.Value.LockoutEnd);
            var resultado = await operacion(cancellationToken);
            if (resultado.EsFallido)
                foreach (var (id, bloqueo) in antes)
                    identidad.Cuentas[id].LockoutEnd = bloqueo;
            return resultado;
        }
    }

    /// <summary>Outbound abierto: estos tests no prueban la guarda de D3, que se prueba en los de Application.</summary>
    private sealed class OutboundTenantTecAbiertoWeb : CaeManager.Application.Comercial.LineaOutbound.IOutboundCerradoTenantTec
    {
        public Task<bool> EstaCerradoAsync(Guid tenantBeneficiarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    /// <summary>
    /// Outbound cerrado para los Tenants de <paramref name="cerrados"/> (D3, R1): el diálogo «Asignar empresas» no ofrece
    /// «Designar principal» donde el comando lo deniega. Vacío equivale a <see cref="OutboundTenantTecAbiertoWeb"/>.
    /// </summary>
    private sealed class OutboundTenantTecCerradoPara(ISet<Guid> cerrados) : CaeManager.Application.Comercial.LineaOutbound.IOutboundCerradoTenantTec
    {
        public Task<bool> EstaCerradoAsync(Guid tenantBeneficiarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(cerrados.Contains(tenantBeneficiarioId));
    }

    /// <summary>
    /// Cartera en el alta: los Tenants beneficiarios que opera el Operador CAE del arnés
    /// y lo que se incorporó. La escritura real (RLS, transacción) se prueba contra
    /// PostgreSQL en <c>AltaDeGestorCaeConCarteraTests</c>.
    /// </summary>
    private sealed class CatalogoCarteraFalso : ICatalogoIncorporacionCartera
    {
        public List<TenantCandidatoIncorporacion> Asignables { get; } = [];
        public List<(Guid PropietarioTenantId, Guid UsuarioId)> Incorporadas { get; } = [];

        /// <summary>Lecturas de asignables que fallan antes de volver a responder.</summary>
        public int LecturasQueFallan { get; set; }

        public void Registrar(Guid propietarioTenantId, string nombre, Guid? asignacionOperacionId = null) =>
            Asignables.Add(new TenantCandidatoIncorporacion(propietarioTenantId, nombre, asignacionOperacionId ?? Guid.NewGuid()));

        public Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerAsignablesAsync(
            Guid operadorTenantId, CancellationToken cancellationToken = default) =>
            LecturasQueFallan-- > 0
                ? Task.FromException<IReadOnlyList<TenantCandidatoIncorporacion>>(new TimeoutException("Lectura de prueba."))
                : Task.FromResult<IReadOnlyList<TenantCandidatoIncorporacion>>(
                    operadorTenantId == TenantDelArnes ? Asignables.ToList() : []);

        public Task<ResultadoIncorporacionCartera> IncorporarAsync(
            Guid propietarioTenantId, Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioId,
            CancellationToken cancellationToken = default)
        {
            Incorporadas.Add((propietarioTenantId, usuarioId));
            // La cartera nueva existe de verdad desde ahora: el aviso de «sin Gestor CAE» y la comprobación de
            // YaEnCartera del Command la ven. Sin esto, un destino elegido dejaría igualmente al Tenant «sin nadie».
            CarterasVivas.Add((operadorTenantId, new CarteraVivaDeOperacion(
                asignacionOperacionId, propietarioTenantId, Asignables.FirstOrDefault(a => a.PropietarioTenantId == propietarioTenantId)?.Nombre ?? "Empresa",
                usuarioId, "GestorCae", false, null)));
            return Task.FromResult(new ResultadoIncorporacionCartera(null, null, null));
        }

        public Task<bool> GuardarDetectandoCarreraAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        /// <summary>Lo que el Gestor CAE ya tiene entero, y lo que se retiró.</summary>
        public List<TenantEnCarteraDeGestor> EnCartera { get; } = [];
        public List<Guid> Retiradas { get; } = [];

        public Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerCarteraUniversalAsync(
            Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TenantEnCarteraDeGestor>>(EnCartera.ToList());

        public Task<bool> RetirarCarteraUniversalAsync(
            Guid propietarioTenantId, Guid operadorTenantId, Guid usuarioId, Guid actorUsuarioId,
            CancellationToken cancellationToken = default)
        {
            Retiradas.Add(propietarioTenantId);
            CarterasVivas.RemoveAll(c => c.OperadorTenantId == operadorTenantId
                                         && c.Cartera.PropietarioTenantId == propietarioTenantId && c.Cartera.UsuarioId == usuarioId);
            return Task.FromResult(EnCartera.RemoveAll(t => t.PropietarioTenantId == propietarioTenantId) > 0);
        }

        public Task<IReadOnlyList<ApoyoVivoDeCartera>> ObtenerApoyosVivosAsync(
            Guid operadorTenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ApoyoVivoDeCartera>>([]);

        public Task<ResultadoRetiradaApoyo> RetirarCarteraDeApoyoAsync(
            PropuestaApoyoCartera propuesta, Guid actorUsuarioId, bool exigirProponentePrincipal,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Carteras vivas por operación (marca de principal), con su Operador CAE.</summary>
        public List<(Guid OperadorTenantId, CarteraVivaDeOperacion Cartera)> CarterasVivas { get; } = [];

        /// <summary>Cada paso que toca la marca de principal, en orden, con el Tenant activo con que se pidió.</summary>
        public List<(string Paso, Guid AsignacionOperacionId, Guid UsuarioId, Guid? TenantActivo)> CambiosDeMarca { get; } = [];

        public Task<IReadOnlyList<CarteraVivaDeOperacion>> ObtenerCarterasVivasAsync(
            Guid operadorTenantId, Guid? propietarioTenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CarteraVivaDeOperacion>>(CarterasVivas
                .Where(c => c.OperadorTenantId == operadorTenantId
                            && (propietarioTenantId is null || c.Cartera.PropietarioTenantId == propietarioTenantId))
                .Select(c => c.Cartera)
                .ToList());

        public Task<IReadOnlyList<OperacionConPrincipal>> ObtenerOperacionesDondeEsPrincipalAsync(
            Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OperacionConPrincipal>>(CarterasVivas
                .Where(c => c.OperadorTenantId == operadorTenantId && c.Cartera.UsuarioId == usuarioId && c.Cartera.EsPrincipal)
                .Select(c => new OperacionConPrincipal(c.Cartera.PropietarioTenantId, c.Cartera.AsignacionOperacionId))
                .ToList());

        private void Marcar(int indice, bool esPrincipal) =>
            CarterasVivas[indice] = (CarterasVivas[indice].OperadorTenantId, CarterasVivas[indice].Cartera with { EsPrincipal = esPrincipal });

        public Task<bool> ApagarPrincipalAsync(
            Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioEsperadoId, CancellationToken cancellationToken = default)
        {
            CambiosDeMarca.Add(("apagar", asignacionOperacionId, usuarioEsperadoId, CaeManager.Application.Common.AmbitoTenantExplicito.TenantIdActual));
            var i = CarterasVivas.FindIndex(c => c.OperadorTenantId == operadorTenantId
                                                 && c.Cartera.AsignacionOperacionId == asignacionOperacionId && c.Cartera.EsPrincipal);
            if (i < 0 || CarterasVivas[i].Cartera.UsuarioId != usuarioEsperadoId) return Task.FromResult(false);
            Marcar(i, false);
            return Task.FromResult(true);
        }

        public Task<bool> EncenderPrincipalAsync(
            Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioId, CancellationToken cancellationToken = default)
        {
            CambiosDeMarca.Add(("encender", asignacionOperacionId, usuarioId, CaeManager.Application.Common.AmbitoTenantExplicito.TenantIdActual));
            if (CarterasVivas.Any(c => c.Cartera.AsignacionOperacionId == asignacionOperacionId && c.Cartera.EsPrincipal))
                return Task.FromResult(false);
            var i = CarterasVivas.FindIndex(c => c.OperadorTenantId == operadorTenantId
                                                 && c.Cartera.AsignacionOperacionId == asignacionOperacionId && c.Cartera.UsuarioId == usuarioId
                                                 && c.Cartera.VigenciaHasta is null);
            if (i < 0) return Task.FromResult(false);
            Marcar(i, true);
            return Task.FromResult(true);
        }

        public Task<ResultadoRelevoPrincipal> RelevarPrincipalAsync(
            Guid propietarioTenantId, Guid operadorTenantId, Guid asignacionOperacionId, Guid coordinadorUsuarioId,
            CancellationToken cancellationToken = default)
        {
            CambiosDeMarca.Add(("relevar", asignacionOperacionId, coordinadorUsuarioId, CaeManager.Application.Common.AmbitoTenantExplicito.TenantIdActual));
            if (CarterasVivas.Any(c => c.Cartera.AsignacionOperacionId == asignacionOperacionId && c.Cartera.EsPrincipal))
                return Task.FromResult(ResultadoRelevoPrincipal.SinRelevo);
            var i = CarterasVivas.FindIndex(c => c.Cartera.AsignacionOperacionId == asignacionOperacionId && c.Cartera.UsuarioId == coordinadorUsuarioId);
            if (i >= 0 && CarterasVivas[i].Cartera.VigenciaHasta is not null)
                return Task.FromResult(ResultadoRelevoPrincipal.SinRelevo); // como el catálogo real: no se marca ni se alarga
            if (i >= 0)
            {
                Marcar(i, true);
                return Task.FromResult(ResultadoRelevoPrincipal.CarteraExistenteMarcada);
            }

            CarterasVivas.Add((operadorTenantId, new CarteraVivaDeOperacion(
                asignacionOperacionId, propietarioTenantId, "Empresa", coordinadorUsuarioId, "CoordinadorCae", true, null)));
            return Task.FromResult(ResultadoRelevoPrincipal.CarteraEmitida);
        }

        /// <summary>Tenants beneficiarios que el Gestor CAE ya tiene por otra vía (otra cartera vigente, p. ej. de otro rol, o la fila heredada de Operador Delegado): no son candidatos.</summary>
        public HashSet<Guid> PorOtraVia { get; } = [];

        public Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerCandidatosAsync(
            Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TenantCandidatoIncorporacion>>(operadorTenantId != TenantDelArnes ? [] : Asignables
                .Where(a => !PorOtraVia.Contains(a.PropietarioTenantId)
                            && !EnCartera.Any(e => e.PropietarioTenantId == a.PropietarioTenantId))
                .ToList());
        public Task<AsignacionOperacion?> ObtenerOperacionVigenteAsync(
            Guid asignacionOperacionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResultadoIncorporacionCartera> IncorporarAsync(
            SolicitudIncorporacionCartera solicitud, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ResultadoApoyoCartera> IncorporarApoyoAsync(
            PropuestaApoyoCartera propuesta, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RetirarAsync(SolicitudIncorporacionCartera solicitud, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void DescartarPendientes() => throw new NotSupportedException();
        public Task<IReadOnlySet<Guid>> FiltrarCarterasVigentesAsync(
            IReadOnlyCollection<Guid> asignacionCarteraIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>
    /// Lo que la autoridad sobre la cartera de un Gestor CAE lee de Identity: el rol del actor en su
    /// Tenant y la cuenta destino. La regla real se prueba en <c>AsignarCarteraGestorCaeCommandTests</c>.
    /// </summary>
    private sealed class DirectorioCarteraFalso(Guid actorId, string rolActor, UserManagerFalso identidad)
        : IDirectorioUsuariosService, IDirectorioDestinosCartera, IDirectorioEquipoCoordinador
    {
        public Task<IReadOnlyList<MiembroDeEquipo>> ObtenerEquipoAsync(Guid coordinadorUsuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MiembroDeEquipo>>(identidad.Cuentas.Values
                .Where(c => c.CoordinadorUsuarioId == coordinadorUsuarioId
                            && identidad.RolesPorCuenta.TryGetValue(c.Id, out var r) && r.FirstOrDefault() == RolesIdentidad.GestorCae)
                .Select(c => new MiembroDeEquipo(c.Id, c.Email!, c.NombreCompleto, c.LockoutEnd is null, false))
                .ToList());

        public Task<bool> EsCuentaActivaConRolAsync(Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult(usuarioId == actorId && tenantId == TenantDelArnes && rol == rolActor);

        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
            Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(tenantId == TenantDelArnes && rol == rolActor ? [actorId] : []);

        public Task<DestinoCartera?> ObtenerAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(identidad.Cuentas.TryGetValue(usuarioId, out var cuenta) && identidad.RolesPorCuenta.TryGetValue(usuarioId, out var roles)
                ? new DestinoCartera(cuenta.LockoutEnd is null, roles.FirstOrDefault(), cuenta.CoordinadorUsuarioId, EsOperadorDelegado: false)
                : null);

        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(identidad.Cuentas.Values
                .Where(c => usuarioIds.Contains(c.Id)).ToDictionary(c => c.Id, c => c.NombreCompleto));
        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TenantActualFalso : ITenantActual
    {
        public Guid? TenantId => TenantDelArnes;
    }

    /// <summary>
    /// Quién mira. El id decide la fila «tú» y la guarda de autoconcesión; el
    /// rol decide si el interruptor del permiso sensible llega a ofrecerse.
    /// </summary>
    private sealed class AutenticacionFalsa(Guid usuarioId, string rol) : AuthenticationStateProvider
    {
        public required Guid TenantOrigenId { get; init; }

        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString()),
                        new Claim(ClaimTypes.Role, rol),
                        new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, TenantOrigenId.ToString())
                    ],
                    "test"))));
    }

    private sealed class TenantsQueryContextQueNadieDebeTocar : ITenantsQueryContext
    {
        private static Exception NoDeberia() =>
            new NotSupportedException("La página lee el directorio por sus métodos virtuales; nadie debería llegar aquí.");

        public IQueryable<Tenant> Tenants => throw NoDeberia();
        public IQueryable<DelegacionTenant> DelegacionesTenant => throw NoDeberia();
        public IQueryable<AsignacionOperadorDelegado> AsignacionesOperadorDelegado => throw NoDeberia();
        public IQueryable<RegistroActividadSoporte> RegistrosActividadSoporte => throw NoDeberia();
    }

    private sealed class AlmacenQueNadieDebeTocar : IUserStore<ApplicationUser>
    {
        private static Exception NoDeberia() =>
            new NotSupportedException("Los dobles sobrescriben lo que la página usa de UserManager; nadie debería llegar al almacén.");

        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw NoDeberia();
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken) => throw NoDeberia();
        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) => throw NoDeberia();
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => throw NoDeberia();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => throw NoDeberia();
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken cancellationToken) => throw NoDeberia();
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken cancellationToken) => throw NoDeberia();
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken cancellationToken) => throw NoDeberia();
        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken cancellationToken) => throw NoDeberia();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken) => throw NoDeberia();
        public void Dispose() { }
    }

    /// <summary>
    /// La página inyecta el directorio aunque el arnés lo sustituya por los
    /// métodos virtuales. Se construye de verdad, sin proveedor de base de
    /// datos: si alguien lo consultara, lanzaría en vez de pasar en silencio.
    /// </summary>
    private static CaeManagerDbContext ContextoSinProveedor() => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
        DataProtectionProvider.Create(nameof(UsuariosGen2Tests)),
        new TenantActualFalso());

    private static DirectorioUsuariosTenant CrearDirectorio()
    {
        var tenantActual = new TenantActualFalso();
        var identidad = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
            DataProtectionProvider.Create(nameof(UsuariosGen2Tests)),
            tenantActual);

        return new DirectorioUsuariosTenant(
            new UserManagerFalso(), new TenantsQueryContextQueNadieDebeTocar(), tenantActual,
            new PuertaAccesoDatos(), identidad, null!);
    }

    // ---------------------------------------------------------------- arnés

    private static ApplicationUser Cuenta(Guid id, string email, string nombre, bool activa = true, bool pendienteActivacion = false) => new()
    {
        Id = id,
        Email = email,
        UserName = email,
        NombreCompleto = nombre,
        TenantId = TenantDelArnes,
        LockoutEnd = activa ? null : DateTimeOffset.MaxValue,
        // Las cuentas de este arnés representan por defecto a personas que ya
        // entraron alguna vez, no altas recién creadas — sin esto,
        // PendienteActivacion (que solo mira PasswordHash) las marcaría a
        // todas como pendientes y taparía el badge "Activo"/"Desactivado" que
        // la mayoría de estos tests verifican.
        PasswordHash = pendienteActivacion ? null : "hash-de-prueba-en-el-arnes",
    };

    /// <summary>Siembra la lista y los roles de cada cuenta, que es de donde sale la columna Rol.</summary>
    private void Sembrar(params (ApplicationUser Cuenta, string Rol)[] filas)
    {
        foreach (var (cuenta, rol) in filas)
        {
            _identidad.Cuentas[cuenta.Id] = cuenta;
            _identidad.RolesPorCuenta[cuenta.Id] = [rol];
        }

        var cuentas = filas.Select(f => f.Cuenta).ToList();
        _fuente.Visibles = _ => Task.FromResult<IReadOnlyList<ApplicationUser>>(cuentas);
    }

    /// <summary>
    /// Catálogos de asignación vacíos para la lectura de personas con cartera: en estos escenarios la organización no
    /// opera ningún Tenant entero, así que el Coordinador CAE solo alcanza por cartera, como antes. Uno por test, que el
    /// contenedor de bUnit libera al acabar.
    /// </summary>
    private ClienteActivoEndpointsAutorizacionTests.ContextoPrueba OperacionesSinTenantsEnteros() =>
        Services.GetRequiredService<ClienteActivoEndpointsAutorizacionTests.ContextoPrueba>();

    private IRenderedComponent<UsuariosControlados> Renderizar(
        Guid? actorId = null, string rolActor = RolesIdentidad.Administrador, bool integrada = false, string? url = null,
        TimeSpan? tiempoMaximoBusquedaCif = null, ILogger<PaginaUsuarios>? registro = null)
    {
        Services.AddSingleton<ILogger<PaginaUsuarios>>(registro ?? NullLogger<PaginaUsuarios>.Instance);
        Services.AddSingleton(_fuente);
        Services.AddSingleton(_toasts);
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<IEmailService>(_correo);
        Services.TryAddSingleton(TimeProvider.System); // la página inyecta el reloj; un test que lo controla lo registra antes
        Services.AddSingleton<UserManager<ApplicationUser>>(_identidad);
        Services.AddSingleton<ITenantActual>(new TenantActualFalso());
        var usuarioActual = new UsuarioActualFalso(actorId ?? MartaId, rolActor,
            () => _porEncargoPleno || _mediador.RolesNoAsignables.Count > 0);
        Services.AddScoped<AuthenticationStateProvider>(
            _ => new AutenticacionFalsa(actorId ?? MartaId, rolActor) { TenantOrigenId = usuarioActual.TenantOrigenId });
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddScoped(_ => CrearDirectorio());
        Services.AddSingleton(_ => ClienteActivoEndpointsAutorizacionTests.CrearContexto().GetAwaiter().GetResult());

        var tenantActual = new TenantActualFalso();
        var cuentas = new GestionCuentasControlada(_identidad, CrearDirectorio(), _fuente);
        var directorioCartera = new DirectorioCarteraFalso(actorId ?? MartaId, rolActor, _identidad);
        _fuente.RolesDeCuentas = () => _identidad.RolesPorCuenta
            .Where(r => r.Value.Count > 0)
            .ToDictionary(r => r.Key, r => r.Value[0]);
        _mediador.Despachar = async (peticion, ct) => peticion switch
        {
            CrearUsuarioCommand c => await new CrearUsuarioCommandHandler(
                cuentas, usuarioActual, tenantActual, _catalogo, new TransaccionDirecta(), new AsignacionAutomaticaInerte(), new OutboundTenantTecAbiertoWeb()).Handle(c, ct),
            ObtenerEmpresasAsignablesEnAltaQuery q => await new ObtenerEmpresasAsignablesEnAltaQueryHandler(
                usuarioActual, tenantActual, _catalogo).Handle(q, ct),
            AsignarCarteraGestorCaeCommand c => await new AsignarCarteraGestorCaeCommandHandler(
                usuarioActual, directorioCartera, directorioCartera, _catalogo, new TransaccionDirecta(), new SinBloqueoCartera(), new OutboundTenantTecAbiertoWeb()).Handle(c, ct),
            ObtenerEquipoDeCoordinadorQuery q => await new ObtenerEquipoDeCoordinadorQueryHandler(
                usuarioActual, directorioCartera, directorioCartera).Handle(q, ct),
            ObtenerResponsabilidadesDeGestorCaeQuery q => await new ObtenerResponsabilidadesDeGestorCaeQueryHandler(
                usuarioActual, directorioCartera, directorioCartera, _responsabilidad).Handle(q, ct),
            AsignarResponsabilidadInboundCommand c => await new AsignarResponsabilidadInboundCommandHandler(
                usuarioActual, directorioCartera, directorioCartera, _responsabilidad, new TransaccionDirecta(), new SinBloqueoCartera()).Handle(c, ct),
            RetirarResponsabilidadInboundCommand c => await new RetirarResponsabilidadInboundCommandHandler(
                usuarioActual, directorioCartera, directorioCartera, _responsabilidad, new TransaccionDirecta(), new SinBloqueoCartera()).Handle(c, ct),
            ObtenerCarteraDeGestorCaeQuery q => await new ObtenerCarteraDeGestorCaeQueryHandler(
                usuarioActual, directorioCartera, directorioCartera, _catalogo).Handle(q, ct),
            EditarUsuarioCommand c => await new EditarUsuarioCommandHandler(cuentas, usuarioActual, tenantActual, new TransaccionDirecta(), new AsignacionAutomaticaInerte(), new OtroAdministradorSiempre(), new SinBloqueoCartera()).Handle(c, ct),
            CambiarActivacionUsuarioCommand c => await new CambiarActivacionUsuarioCommandHandler(
                cuentas, usuarioActual, tenantActual, new TransaccionQueDeshaceSiFalla(_identidad), new SinBloqueoCartera(), _catalogo, directorioCartera, directorioCartera,
                new OtroAdministradorSiempre(), _aviso, new OutboundTenantTecAbiertoWeb(), ResponsabilidadInboundSinCarteras.Instancia).Handle(c, ct),
            ObtenerPersonasConCarteraQuery q => await new ObtenerPersonasConCarteraQueryHandler(
                usuarioActual, directorioCartera, _catalogo, new OutboundTenantTecCerradoPara(_outboundCerrados), directorioCartera,
                OperacionesSinTenantsEnteros(), OperacionesSinTenantsEnteros()).Handle(q, ct),
            DesignarGestorCaePrincipalCommand c => await new DesignarGestorCaePrincipalCommandHandler(
                usuarioActual, directorioCartera, directorioCartera, _catalogo, new TransaccionDirecta(), new SinBloqueoCartera(),
                new OutboundTenantTecCerradoPara(_outboundCerrados)).Handle(c, ct),
            EliminarUsuarioPendienteCommand c => await new EliminarUsuarioPendienteCommandHandler(
                cuentas, usuarioActual, tenantActual, new TransaccionDirecta(), new OtroAdministradorSiempre(), new SinBloqueoCartera()).Handle(c, ct),
            DesbloquearCuentaUsuarioCommand c => await new DesbloquearCuentaUsuarioCommandHandler(cuentas, usuarioActual, tenantActual).Handle(c, ct),
            GenerarActivacionUsuarioCommand c => await new GenerarActivacionUsuarioCommandHandler(cuentas, usuarioActual, tenantActual).Handle(c, ct),
            CorregirCorreoCuentaPendienteCommand c => await new CorregirCorreoCuentaPendienteCommandHandler(cuentas, usuarioActual, tenantActual).Handle(c, ct),
            ObtenerCuentaUsuarioQuery q => await new ObtenerCuentaUsuarioQueryHandler(cuentas, usuarioActual).Handle(q, ct),
            _ => throw new NotSupportedException(peticion.GetType().Name),
        };

        if (url is not null) Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        return Render<UsuariosControlados>(p =>
        {
            p.Add(c => c.IntegradaEnConfiguracion, integrada);
            if (tiempoMaximoBusquedaCif is { } tope) p.Add(c => c.TiempoMaximoBusquedaCif, tope);
        });
    }

    private static IReadOnlyList<IElement> Filas(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("table.tabla-datos tbody tr");

    private static IElement Fila(IRenderedComponent<UsuariosControlados> cut, string email) =>
        Filas(cut).Single(f => f.QuerySelectorAll("td")[0].TextContent.Contains(email));

    private static IReadOnlyList<IElement> Celdas(IElement fila) => fila.QuerySelectorAll("td");

    private static async Task AbrirMenuAsync(IRenderedComponent<UsuariosControlados> cut, string email) =>
        await Fila(cut, email).QuerySelector(".menu-acciones-disparador")!.ClickAsync(new());

    private static async Task PulsarEnMenuAsync(IRenderedComponent<UsuariosControlados> cut, string email, string texto)
    {
        await AbrirMenuAsync(cut, email);
        await Fila(cut, email).QuerySelectorAll(".menu-acciones-item")
            .Single(b => b.TextContent.Trim() == texto).ClickAsync(new());
    }

    /// <summary>FS-25: el botón destructivo del diálogo de desactivar.</summary>
    private static Task ConfirmarDesactivacionAsync(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Desactivar").ClickAsync(new());

    private static IElement CampoPorEtiqueta(IRenderedComponent<UsuariosControlados> cut, string etiqueta)
    {
        var label = cut.FindAll(".drawer-cuerpo label").Single(l => l.TextContent.Trim() == etiqueta);
        return cut.Find($"#{label.GetAttribute("for")}");
    }

    /// <summary>
    /// <c>InputAsync</c>, no <c>Input</c>: el manejador de <c>CampoTexto</c>
    /// rebota 300 ms antes de notificar, y la versión asíncrona espera ese
    /// rebote entero. Con la síncrona el assert se adelantaría al manejador.
    /// </summary>
    private static Task EscribirAsync(IRenderedComponent<UsuariosControlados> cut, string etiqueta, string valor) =>
        CampoPorEtiqueta(cut, etiqueta).InputAsync(new() { Value = valor });

    private static Task GuardarAsync(IRenderedComponent<UsuariosControlados> cut) =>
        cut.Find(".drawer-pie .boton-primario").ClickAsync(new());

    // ------------------------------------------------------------ la lista

    [Fact]
    public void Con_ruta_propia_la_cabecera_Gen2_pinta_el_h1_y_sus_acciones()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();

        cut.Find(".cabecera-pagina h1.titulo-pagina").TextContent.Trim().Should().Be("Usuarios");
        cut.Find(".cabecera-pagina .acciones-cabecera").TextContent.Should().Contain("+ Nuevo usuario");
        cut.Find(".contenedor-pagina").Should().NotBeNull();
    }

    [Fact]
    public void Dentro_de_Configuracion_el_titulo_baja_a_h2_y_no_hay_un_segundo_h1()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar(integrada: true);

        cut.Find(".cabecera-pagina h2.titulo-panel-configuracion").TextContent.Trim().Should().Be("Usuarios");
        cut.FindAll(".cabecera-pagina h1").Should().BeEmpty();
        cut.Find(".contenido-panel-configuracion").Should().NotBeNull();
    }

    [Fact]
    public void La_columna_de_acciones_tiene_rotulo_para_lectores_de_pantalla()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();

        var encabezados = cut.FindAll("table.tabla-datos thead th");
        encabezados.Select(th => th.TextContent.Trim())
            .Should().Equal("Usuario", "Rol", "Ámbito efectivo", "Estado", "Acciones");
        encabezados.Should().OnlyContain(th => th.GetAttribute("scope") == "col");
        encabezados[^1].QuerySelector(".encabezado-solo-lectores").Should().NotBeNull(
            "el rótulo existe para el lector de pantalla, no para la vista");
    }

    [Fact]
    public void La_fila_del_propio_actor_se_marca_con_tu_y_ninguna_otra()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae));

        var cut = Renderizar(actorId: MartaId);

        cut.FindAll(".marca-eres-tu").Should().ContainSingle().Which.TextContent.Trim().Should().Be("tú");
        Fila(cut, "marta.r@talveg.es").QuerySelector(".marca-eres-tu").Should().NotBeNull();
        Fila(cut, "j.ibarra@talveg.es").QuerySelector(".marca-eres-tu").Should().BeNull();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task Solo_el_Administrador_del_Tenant_propietario_ve_el_permiso_de_derechos_en_cuentas_propias(
        bool enOrigen, bool cuentaDelegada, bool visible)
    {
        // El rol efectivo permite gestionar cuentas incluso por encargo pleno.
        _porEncargoPleno = !enOrigen;
        const string correo = "a.beitia@talveg.es";
        Sembrar((Cuenta(AnderId, correo, "Ander Beitia"), RolesIdentidad.GestorCae));
        if (cuentaDelegada)
            _fuente.RolesDelegados = _ => new Dictionary<Guid, string> { [AnderId] = RolesIdentidad.Consulta };

        var cut = Renderizar(rolActor: RolesIdentidad.Administrador);
        await AbrirMenuAsync(cut, correo);
        var acciones = Fila(cut, correo).QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim()).ToList();
        acciones.Should().Contain("Editar");
        acciones.Contains("Derechos del interesado").Should().Be(visible);
    }

    [Fact]
    public void El_operador_delegado_se_marca_y_muestra_el_rol_de_su_asignacion_aqui()
    {
        var iker = Cuenta(IkerId, "soporte.ops@plataforma-cae.es", "Iker Mendieta");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (iker, RolesIdentidad.Administrador));

        // En su organización de origen es Administrador; su asignación aquí es Consulta.
        _fuente.RolesDelegados = _ => new Dictionary<Guid, string> { [IkerId] = RolesIdentidad.Consulta };

        var cut = Renderizar();

        var fila = Fila(cut, "soporte.ops@plataforma-cae.es");
        Celdas(fila)[1].TextContent.Should().Contain("Consulta").And.NotContain("Administrador");
        fila.QuerySelector(".badge")!.TextContent.Trim().Should().Be("Delegado");
    }

    [Fact]
    public void Una_organizacion_sin_cuentas_conserva_la_barra_y_su_vista()
    {
        var cut = Renderizar();

        cut.Find(".estado-vacio").TextContent.Should().Contain("Aún no hay usuarios");
        cut.FindAll(".barra-filtros-pastillas").Should().ContainSingle();
        cut.Find(".estado-vacio").QuerySelector(".estado-vacio-accion").Should().BeNull(
            "el alta ya está en la cabecera");
    }

    /// <summary>
    /// «No hay ninguno» y «ninguno casa con lo filtrado» son estados distintos:
    /// decirle «crea el primero» a quien tiene cuarenta y ha tecleado mal un
    /// apellido es mandarlo a duplicar una cuenta.
    /// </summary>
    [Fact]
    public async Task Sin_resultados_por_filtro_se_dice_distinto_de_sin_registros()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        await cut.Find(".barra-filtros-pastillas input").InputAsync(new() { Value = "no-existe-nadie-asi" });

        var vacio = cut.Find(".estado-vacio").TextContent;
        vacio.Should().Contain("Ningún usuario coincide");
        vacio.Should().NotContain("Aún no hay usuarios");

        // Y el remedio que ofrece es el correcto: quitar los filtros.
        await cut.Find(".estado-vacio .boton-secundario").ClickAsync(new());
        Filas(cut).Should().ContainSingle();
    }

    // ------------------------------------------------------- concurrencia

    /// <summary>
    /// Dos cargas encadenadas: la primera se queda retenida y la segunda la
    /// releva. Lo que queda en pantalla es la lista de la carga vigente.
    ///
    /// <para>
    /// <b>Qué NO demuestra este caso.</b> No demuestra el sello de versión que
    /// protege la asignación de la lista: <see cref="PuertaAccesoDatos"/>
    /// serializa el acceso a datos del circuito, así que la carga vieja
    /// termina siempre antes de que la nueva lea, y su asignación quedaría
    /// sobrescrita igualmente. Comprobado por mutación (quitar ese
    /// <c>return</c> deja este caso en verde). El sello sí es observable en el
    /// trato del error — ver
    /// <see cref="Una_carga_fallida_relevada_por_otra_que_va_bien_no_deja_la_pantalla_en_error"/>.
    /// </para>
    ///
    /// <para>
    /// <b>Por qué la segunda no se espera antes de soltar la primera</b>: sería
    /// un interbloqueo contra la puerta, no un fallo del producto.
    /// </para>
    /// </summary>
    [Fact]
    public async Task La_lista_que_queda_en_pantalla_es_la_de_la_carga_vigente()
    {
        var marta = Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez");
        var jon = Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra");
        _identidad.RolesPorCuenta[MartaId] = [RolesIdentidad.Administrador];
        _identidad.RolesPorCuenta[JonId] = [RolesIdentidad.DireccionCae];

        var primera = new TaskCompletionSource<IReadOnlyList<ApplicationUser>>();
        _fuente.Visibles = numero => numero == 1
            ? primera.Task
            : Task.FromResult<IReadOnlyList<ApplicationUser>>([jon]);

        var cut = Renderizar();
        cut.FindAll(".esqueleto-lista").Should().NotBeEmpty("la primera carga sigue en vuelo");

        // Awaitear la lambda, no la carga: así se garantiza que la segunda ya
        // selló su versión antes de soltar la primera.
        Task? segunda = null;
        await cut.InvokeAsync(() => { segunda = cut.Instance.RecargarAsync(); });

        primera.SetResult([marta]);
        await segunda!;

        cut.WaitForAssertion(() => Filas(cut).Should().ContainSingle());
        Filas(cut)[0].TextContent.Should().Contain("j.ibarra@talveg.es")
            .And.NotContain("marta.r@talveg.es");
    }

    /// <summary>
    /// El sello de versión donde SÍ se nota: una carga que falla después de
    /// haber sido relevada no puede dejar la pantalla diciendo «No pudimos
    /// cargar los usuarios» mientras enseña la lista que sí cargó. Sin el
    /// sello queda así, porque la carga nueva pone <c>_errorCarga</c> a falso
    /// al empezar —antes de la puerta— y la vieja lo vuelve a poner a cierto
    /// al terminar, ya con la nueva esperando.
    /// </summary>
    [Fact]
    public async Task Una_carga_fallida_relevada_por_otra_que_va_bien_no_deja_la_pantalla_en_error()
    {
        var jon = Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra");
        _identidad.RolesPorCuenta[JonId] = [RolesIdentidad.DireccionCae];

        var primera = new TaskCompletionSource<IReadOnlyList<ApplicationUser>>();
        _fuente.Visibles = numero => numero == 1
            ? primera.Task
            : Task.FromResult<IReadOnlyList<ApplicationUser>>([jon]);

        var cut = Renderizar();

        Task? segunda = null;
        await cut.InvokeAsync(() => { segunda = cut.Instance.RecargarAsync(); });

        primera.SetException(new InvalidOperationException("la base se cayó"));
        await segunda!;

        cut.WaitForAssertion(() => Filas(cut).Should().ContainSingle());
        cut.Markup.Should().NotContain("No pudimos cargar los usuarios",
            "el fallo era de una carga que ya nadie estaba esperando");
    }

    [Fact]
    public void Al_retirarse_la_pantalla_cancela_lo_que_tenia_en_vuelo()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        _fuente.TokensDeCarga.Should().ContainSingle().Which.IsCancellationRequested.Should().BeFalse();

        cut.Instance.Dispose();

        _fuente.TokensDeCarga[0].IsCancellationRequested.Should().BeTrue();
    }

    // ---------------------------------------------------------- el guardado

    [Fact]
    public async Task El_alta_crea_la_cuenta_la_asigna_al_rol_y_ensena_el_enlace_de_activacion()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());

        // El formulario no pide contraseña: la cuenta nace sin ninguna.
        cut.FindAll(".drawer-cuerpo input[type=password]").Should().BeEmpty();

        await EscribirAsync(cut, "Correo", "nuevo@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Nueva Persona");
        await GuardarAsync(cut);

        _identidad.Creadas.Should().ContainSingle().Which.Email.Should().Be("nuevo@talveg.es");
        _identidad.Creadas[0].TenantId.Should().Be(TenantDelArnes, "sin tenant explícito la cuenta nace huérfana");
        _identidad.Asignaciones.Should().ContainSingle().Which.Rol.Should().Be(RolesIdentidad.Consulta);
        _correo.Enviados.Should().ContainSingle().Which.Destinatario.Should().Be("nuevo@talveg.es");
        // El correo lleva un ENLACE de un solo uso, nunca una credencial.
        _correo.Enviados[0].Cuerpo.Should().Contain("/cuenta/restablecer-contrasena");

        cut.WaitForAssertion(() =>
            cut.Find(".enlace-activacion").TextContent.Should().Contain("/cuenta/restablecer-contrasena"));
        cut.Find(".modal-contenido").TextContent.Should().Contain("Cuenta creada sin contraseña");
    }

    [Fact]
    public async Task Lo_que_se_escriba_mientras_se_crea_la_cuenta_no_cambia_a_quien_va_el_enlace()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _identidad.CreacionRetenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "nuevo@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Nueva Persona");
        var guardado = GuardarAsync(cut);
        guardado.IsCompleted.Should().BeFalse("el alta sigue en curso");

        await EscribirAsync(cut, "Correo", "otra@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Otra Persona");
        _identidad.CreacionRetenida.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        _identidad.Creadas.Should().ContainSingle().Which.Email.Should().Be("nuevo@talveg.es");
        cut.WaitForAssertion(() => _correo.Enviados.Should().ContainSingle());
        _correo.Enviados[0].Destinatario.Should().Be("nuevo@talveg.es", "el enlace es de la cuenta creada");
        _correo.Enviados[0].Cuerpo.Should().Contain("Nueva Persona").And.NotContain("Otra Persona");
    }

    [Fact]
    public async Task Sin_rol_ni_enlace_se_dicen_las_dos_cosas_y_el_rol_es_el_que_se_pidio()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _identidad.CreacionRetenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _identidad.ResultadoDeAsignarRol = Microsoft.AspNetCore.Identity.IdentityResult.Failed();
        _identidad.FalloAlActualizar = new InvalidOperationException("sin conexión");

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "nuevo@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Nueva Persona");
        var guardado = GuardarAsync(cut);
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.CoordinadorCae });
        _identidad.CreacionRetenida.SetResult();
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        _toasts.Mensajes.Select(m => m.Mensaje).Should().HaveCount(2)
            .And.Contain(m => m.StartsWith($"Usuario creado, pero no pudimos asignarle el rol {RolesIdentidad.Consulta}:"))
            .And.Contain("Tampoco pudimos generar su enlace de activación. Cuando tenga rol, abre su ficha y pulsa «Generar enlace nuevo».");
        _correo.Enviados.Should().BeEmpty();
    }

    private sealed class CuentasConRastreo(UserManager<ApplicationUser> usuarios, CaeManagerDbContext contexto)
        : GestionCuentasUsuarioIdentity(usuarios, new PuertaAccesoDatos(), CrearDirectorio(), contexto)
    {
        protected override Task<bool> TieneLoginExternoAsync(ApplicationUser usuario) => Task.FromResult(false);
    }

    // El alta sigue adelante sin enlace: lo que la emisión dejó a medias no puede irse con el siguiente guardado.
    [Fact]
    public async Task Si_la_emision_del_enlace_lanza_no_quedan_la_cuenta_ni_su_auditoria_en_el_contexto()
    {
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql("Host=localhost;Database=no_se_abre;Username=no_se_usa").Options,
            DataProtectionProvider.Create(nameof(UsuariosGen2Tests)), new TenantActualFalso());
        var pendiente = Cuenta(Guid.NewGuid(), "pendiente@talveg.es", "Pendiente", pendienteActivacion: true);
        var identidad = new UserManagerFalso { FalloAlActualizar = new TimeoutException("se cortó la conexión") };
        identidad.Cuentas[pendiente.Id] = pendiente;
        var rastreadas = 0;
        identidad.AlActualizar = cuenta =>
        {
            contexto.Update(cuenta);
            contexto.Add(new CaeManager.Domain.Auditoria.RegistroAuditoria(
                nameof(ApplicationUser), cuenta.Id, "Modificado", null, null, null, CaeManager.Domain.Auditoria.TipoActorAuditoria.Desconocido));
            rastreadas = contexto.ChangeTracker.Entries().Count();
        };

        await FluentActions.Awaiting(() => new CuentasConRastreo(identidad, contexto).GenerarTokenActivacionAsync(pendiente.Id))
            .Should().ThrowAsync<TimeoutException>();

        rastreadas.Should().Be(2, "control positivo: la escritura dejó algo pendiente");
        contexto.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_no_se_puede_generar_el_enlace_del_alta_se_dice_que_la_cuenta_existe_y_no_se_envia_correo()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "nuevo@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Nueva Persona");
        _identidad.FalloAlActualizar = new InvalidOperationException("sin conexión");
        var cargas = _fuente.TokensDeCarga.Count;
        await GuardarAsync(cut);

        _identidad.Creadas.Should().ContainSingle();
        cut.FindAll(".drawer-panel").Should().BeEmpty("el alta está hecha: repetirla daría «correo en uso»");
        cut.FindAll(".enlace-activacion").Should().BeEmpty();
        _correo.Enviados.Should().BeEmpty("no hay enlace que enviar");
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should()
            .Be("Usuario creado, pero no pudimos generar su enlace de activación. Abre su ficha y pulsa «Generar enlace nuevo».");
        _fuente.TokensDeCarga.Count.Should().BeGreaterThan(cargas, "la lista se recarga y enseña la cuenta");
    }

    private async Task<IRenderedComponent<UsuariosControlados>> AltaConCorreoQueNoContestaAsync(
        ILogger<PaginaUsuarios>? registro = null)
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _correo.Retenido = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);

        var cut = Renderizar(registro: registro);
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "nuevo@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Nueva Persona");
        await GuardarAsync(cut);
        return cut;
    }

    /// <summary>
    /// Defecto de staging: con el servidor SMTP sin responder, el alta se quedaba
    /// en «Guardando…» más de un minuto aunque la cuenta ya existía. El guardado
    /// no espera al correo: el drawer se cierra y el enlace sale al instante.
    /// </summary>
    [Fact]
    public async Task El_alta_no_espera_al_correo_cierra_el_formulario_y_ensena_el_enlace_aunque_el_servidor_no_conteste()
    {
        var cut = await AltaConCorreoQueNoContestaAsync();

        _identidad.Creadas.Should().ContainSingle().Which.Email.Should().Be("nuevo@talveg.es");
        _correo.Enviados.Should().ContainSingle("el envío se lanzó, aunque nadie ha contestado todavía");
        cut.FindAll(".drawer-panel").Should().BeEmpty("el formulario ya no está «Guardando…»");
        cut.Find(".enlace-activacion").TextContent.Should().Contain("/cuenta/restablecer-contrasena");
        cut.Find(".modal-header h2").TextContent.Trim().Should().Be("Enviando el correo…");
        cut.Find(".modal-contenido").TextContent.Should().NotContain("Le hemos enviado",
            "mientras el correo está en vuelo no se afirma que salió");

        // Cuando por fin responde con éxito, el modal pasa a su texto de siempre.
        _correo.Retenido!.SetResult(Result.Exito());
        cut.WaitForAssertion(() =>
        {
            cut.Find(".modal-header h2").TextContent.Trim().Should().Be("Enlace de activación");
            cut.Find(".modal-contenido").TextContent.Should().Contain("Le hemos enviado por correo");
        });
    }

    [Fact]
    public async Task Si_el_correo_del_alta_acaba_fallando_se_avisa_despues_y_el_enlace_sigue_visible()
    {
        var cut = await AltaConCorreoQueNoContestaAsync();

        _correo.Retenido!.SetResult(Result.Fallo(Error.Crear("Email.ErrorRed", "No pudimos enviar el correo.")));

        cut.WaitForAssertion(() =>
            cut.Find(".modal-header h2").TextContent.Trim().Should().Be("No pudimos enviar el correo"));
        _toasts.Mensajes.Should().Contain(m => m.Mensaje.Contains("No pudimos enviar el correo"));
        cut.Find(".modal-contenido").TextContent.Should().Contain("No pudimos enviarle el correo");
        cut.Find(".enlace-activacion").TextContent.Should().Contain("/cuenta/restablecer-contrasena");
    }

    [Fact]
    public async Task Si_el_servicio_de_correo_revienta_el_alta_sigue_hecha_y_se_avisa()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _correo.Lanza = new InvalidOperationException("SMTP caído");

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "nuevo@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Nueva Persona");
        await GuardarAsync(cut);

        _identidad.Creadas.Should().ContainSingle();
        cut.FindAll(".drawer-panel").Should().BeEmpty();
        cut.WaitForAssertion(() =>
            cut.Find(".modal-header h2").TextContent.Trim().Should().Be("No pudimos enviar el correo"));
        _toasts.Mensajes.Should().Contain(m => m.Mensaje.Contains("No pudimos enviar el correo"));
        cut.Find(".enlace-activacion").TextContent.Should().NotBeEmpty();
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: ni la dirección del alta ni el mensaje de la excepción del servicio de correo (que puede
    /// citarla) ni la excepción entera llegan al registro; queda el id de la cuenta y el tipo de la excepción.
    /// </summary>
    [Fact]
    public async Task Si_el_servicio_de_correo_revienta_el_registro_no_lleva_la_direccion_ni_la_excepcion()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _correo.Lanza = new InvalidOperationException("SMTP caído: 550 no existe nuevo@talveg.es");
        var registro = new RegistroQueCapturaTodo<PaginaUsuarios>();

        var cut = Renderizar(registro: registro);
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "nuevo@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Nueva Persona");
        await GuardarAsync(cut);

        cut.WaitForAssertion(() =>
            registro.Entradas.Should().Contain(e => e.Contenido.Contains("no terminó")));
        registro.DebeEstarLimpioDeDatosPersonales("nuevo@talveg.es", "talveg.es", "SMTP caído", "550 no existe");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: lo mismo cuando falla el aviso del resultado (aquí, un oyente de los avisos que lanza
    /// con la dirección en su mensaje): el registro lleva el id de la cuenta y el tipo, no el mensaje.
    /// </summary>
    [Fact]
    public async Task Si_falla_el_aviso_del_resultado_del_correo_el_registro_no_lleva_la_direccion_ni_la_excepcion()
    {
        var registro = new RegistroQueCapturaTodo<PaginaUsuarios>();
        var cut = await AltaConCorreoQueNoContestaAsync(registro);
        var yaRoto = false;
        _toasts.OnCambio += () =>
        {
            if (yaRoto) return;
            yaRoto = true;
            throw new InvalidOperationException("Aviso roto para nuevo@talveg.es");
        };

        _correo.Retenido!.SetResult(Result.Fallo(Error.Crear("Email.ErrorRed", "No pudimos enviar el correo.")));

        cut.WaitForAssertion(() =>
            registro.Entradas.Should().Contain(e => e.Contenido.Contains("avisar del resultado")));
        registro.DebeEstarLimpioDeDatosPersonales("nuevo@talveg.es", "talveg.es", "Aviso roto");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: cuando el servicio de correo devuelve un <see cref="Result"/> fallido cuyo mensaje cita
    /// una dirección, el registro lleva el id de la cuenta y nada del mensaje ni de la dirección. Recorre la
    /// página real y captura todas las entradas de cualquier nivel.
    /// </summary>
    [Fact]
    public async Task Si_el_envio_del_correo_de_activacion_devuelve_un_fallo_el_registro_no_lleva_su_mensaje_ni_la_direccion()
    {
        const string Fuga = "fuga@ejemplo.test";
        const string MensajeDelError = $"El SMTP rechazó el buzón {Fuga}: 550 usuario desconocido";
        var registro = new RegistroQueCapturaTodo<PaginaUsuarios>();
        var cut = await AltaConCorreoQueNoContestaAsync(registro);

        _correo.Retenido!.SetResult(Result.Fallo(Error.Crear("Correo.Rechazado", MensajeDelError)));

        cut.WaitForAssertion(() =>
            registro.Entradas.Should().Contain(
                e => e.Nivel == LogLevel.Warning && e.Contenido.Contains("No se pudo enviar el correo de activación"),
                "el envío fallido deja su aviso"));
        // La tarea sin esperar sigue tras el registro (aviso al modal y toast): se espera a su final para que la
        // foto de las entradas incluya cualquier registro posterior que filtrara el mensaje.
        cut.WaitForAssertion(() =>
            cut.Find(".modal-header h2").TextContent.Trim().Should().Be("No pudimos enviar el correo"));
        registro.DebeEstarLimpioDeDatosPersonales(
            Fuga, Fuga.ToUpperInvariant(), "fuga", MensajeDelError, "El SMTP rechazó", "usuario desconocido", "nuevo@talveg.es");
    }

    /// <summary>
    /// Si el modal ya se cerró cuando el correo falla, el aviso no manda mirar un
    /// enlace «abajo» que ya no está, y el modal no se reabre.
    /// </summary>
    [Fact]
    public async Task Si_el_correo_falla_con_el_modal_ya_cerrado_el_aviso_no_remite_a_un_enlace_que_no_esta()
    {
        var cut = await AltaConCorreoQueNoContestaAsync();
        // Flujos 14: el pie es «Cerrar» (secundario) y «Copiar enlace» (primario).
        await cut.Find(".modal-pie .boton-secundario").ClickAsync(new());
        cut.FindAll(".enlace-activacion").Should().BeEmpty();

        _correo.Retenido!.SetResult(Result.Fallo(Error.Crear("Email.ErrorRed", "No pudimos enviar el correo.")));

        cut.WaitForAssertion(() =>
            _toasts.Mensajes.Should().Contain(m => m.Mensaje.Contains("No pudimos enviar el correo")));
        _toasts.Mensajes.Should().NotContain(m => m.Mensaje.Contains("El enlace queda abajo"));
        cut.FindAll(".enlace-activacion").Should().BeEmpty("un aviso tardío no reabre el modal");
    }

    /// <summary>Retirarse de la pantalla no esconde el fallo: la cuenta existe y no llegó el correo.</summary>
    [Fact]
    public async Task Si_el_correo_falla_tras_retirarse_de_la_pantalla_el_fallo_se_avisa_igual()
    {
        var cut = await AltaConCorreoQueNoContestaAsync();
        await CierreDePagina.CerrarPaginaAsync(cut, this);

        _correo.Retenido!.SetResult(Result.Fallo(Error.Crear("Email.ErrorRed", "No pudimos enviar el correo.")));

        await Task.Delay(300);
        _toasts.Mensajes.Should().Contain(m => m.Mensaje.Contains("No pudimos enviar el correo"));
    }

    /// <summary>
    /// Red de seguridad de la página: aunque el servicio no respete su propio
    /// tope (o sea otro <see cref="IEmailService"/>), el modal no se queda
    /// «enviando» para siempre.
    /// </summary>
    [Fact]
    public async Task Si_el_correo_no_contesta_nunca_la_pagina_lo_da_por_fallido_al_vencer_su_tope()
    {
        // Reloj manual: el tope solo vence cuando el test lo avanza. Con el reloj real, 150 ms podían
        // agotarse antes de la aserción intermedia en una máquina cargada.
        var reloj = new RelojManual();
        Services.AddSingleton<TimeProvider>(reloj);
        _fuente.TopeEnvioCorreo = TimeSpan.FromMilliseconds(150);

        var cut = await AltaConCorreoQueNoContestaAsync();

        cut.Find(".modal-header h2").TextContent.Trim().Should().Be("Enviando el correo…");
        reloj.TemporizadoresVivos.Should().BeGreaterThan(0, "el tope de la página está armado mientras el correo no contesta");
        reloj.Avanzar(_fuente.TopeEnvioCorreo);
        cut.WaitForAssertion(
            () => cut.Find(".modal-header h2").TextContent.Trim().Should().Be("No pudimos enviar el correo"),
            TimeSpan.FromSeconds(5));
        cut.Find(".enlace-activacion").TextContent.Should().Contain("/cuenta/restablecer-contrasena");
    }

    /// <summary>
    /// Que no se pierda lo tecleado se prueba por el efecto, no por el
    /// atributo <c>value</c> del DOM: <c>CampoTexto</c> deja de reflejarlo a
    /// propósito mientras se escribe (ver su comentario en
    /// <c>ManejarCambioAsync</c>), así que leerlo ahí mediría el componente,
    /// no la página. Se completa el campo que faltaba y se guarda: si el
    /// nombre hubiera desaparecido, la cuenta nacería sin él.
    /// </summary>
    [Fact]
    public async Task Falta_un_campo_obligatorio_el_formulario_sigue_abierto_con_lo_tecleado()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Nombre completo", "Sin Correo");
        await GuardarAsync(cut);

        // «Guardar» sale deshabilitado con su motivo mientras falte el correo, y el kit no deja pasar el clic de un botón deshabilitado
        // (CWE-602): antes este clic llegaba al manejador de la página, que respondía con «Correo y nombre son obligatorios».
        var guardar = cut.Find(".drawer-pie .boton-primario");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().NotBeNullOrWhiteSpace();
        _identidad.Creadas.Should().BeEmpty();
        cut.FindAll(".drawer-panel").Should().NotBeEmpty("el formulario no se cierra sobre una validación");

        await EscribirAsync(cut, "Correo", "tardio@talveg.es");
        await GuardarAsync(cut);

        _identidad.Creadas.Should().ContainSingle().Which.NombreCompleto.Should().Be("Sin Correo");
    }

    // ------------------------------------------------ roles reservados al Tenant de origen

    private static IReadOnlyList<string> OpcionesDeRol(IRenderedComponent<UsuariosControlados> cut) =>
        CampoPorEtiqueta(cut, "Rol").QuerySelectorAll("option").Select(o => o.GetAttribute("value")!).ToList();

    /// <summary>
    /// Decisión del propietario, 2026-09-23. En el Context Workspace de otro
    /// Tenant el selector no ofrece Administrador ni Dirección CAE. Es
    /// comodidad: la autoridad son los Commands de <c>Usuarios/Commands</c> en
    /// Application, probada en Application.Tests y contra PostgreSQL.
    /// </summary>
    [Fact]
    public async Task En_un_Context_Workspace_cruzado_el_alta_no_ofrece_Administrador_ni_Direccion_CAE()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _mediador.RolesNoAsignables = [RolesIdentidad.Administrador, RolesIdentidad.DireccionCae];

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());

        OpcionesDeRol(cut).Should().NotContain([RolesIdentidad.Administrador, RolesIdentidad.DireccionCae])
            .And.Contain([RolesIdentidad.CoordinadorCae, RolesIdentidad.GestorCae, RolesIdentidad.Consulta]);
    }

    [Fact]
    public async Task En_el_Tenant_de_origen_el_alta_ofrece_todos_los_roles()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());

        OpcionesDeRol(cut).Should().BeEquivalentTo(RolesIdentidad.Todos);
    }

    [Fact]
    public async Task En_un_Context_Workspace_cruzado_no_se_edita_una_cuenta_con_rol_de_Propiedad()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.Administrador));
        _mediador.RolesNoAsignables = [RolesIdentidad.Administrador, RolesIdentidad.DireccionCae];

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        // Conservar no es conceder: sin su rol en la lista, el selector
        // mostraría otro y un guardado de solo el nombre lo degradaría.
        OpcionesDeRol(cut).Should().Contain(RolesIdentidad.Administrador).And.NotContain(RolesIdentidad.DireccionCae);

        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        await GuardarAsync(cut);

        // Decisión D-8 (2026-10-08): quien actúa fuera de su Tenant de origen no toca una cuenta con
        // rol de Propiedad, ni siquiera para cambiarle el nombre. Hasta entonces este guardado pasaba.
        cut.Find(".alerta-formulario").TextContent.Should().Contain("solo las gestiona un Administrador propio");
        _identidad.Cuentas[AnderId].NombreCompleto.Should().Be("Ander Beitia");
        _identidad.RolesPorCuenta[AnderId].Should().Equal(RolesIdentidad.Administrador);
    }

    [Fact]
    public async Task En_un_Context_Workspace_cruzado_no_se_promociona_a_Administrador_aunque_se_salte_el_selector()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.Consulta));
        _mediador.RolesNoAsignables = [RolesIdentidad.Administrador, RolesIdentidad.DireccionCae];

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        // El selector no lo ofrece; se fuerza el valor como lo haría un
        // cliente manipulado. Quien decide es la respuesta de Application.
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Administrador });
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should().Contain("solo se asignan desde tu propia organización");
        _identidad.RolesPorCuenta[AnderId].Should().Equal(RolesIdentidad.Consulta);
    }

    [Fact]
    public async Task Un_fallo_al_guardar_se_dice_distinto_de_una_validacion_y_no_pierde_lo_tecleado()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.Consulta));
        _identidad.FalloAlActualizar = new InvalidOperationException("persona@ejemplo.test");
        var registro = new RegistroQueCapturaTodo<PaginaUsuarios>();

        var cut = Renderizar(registro: registro);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        await GuardarAsync(cut);

        var alerta = cut.Find(".alerta-formulario").TextContent;
        alerta.Should().Contain("No pudimos guardar los cambios");
        alerta.Should().NotContain("obligatorio", "un fallo de escritura no es un campo mal rellenado");
        registro.DebeRegistrarDiagnostico("Fallo al guardar el usuario", nameof(InvalidOperationException),
            $"UsuarioId={AnderId}");
        cut.FindAll(".drawer-panel").Should().NotBeEmpty("el formulario no se cierra sobre un fallo");

        // Y el reintento guarda lo que se había tecleado: no hubo que
        // volver a escribirlo (ver el comentario del caso de validación).
        _identidad.FalloAlActualizar = null;
        await GuardarAsync(cut);

        _identidad.Cuentas[AnderId].NombreCompleto.Should().Be("Ander Beitia Zabala");
    }

    /// <summary>
    /// Distinto del caso anterior: aquí <c>UpdateAsync</c> no lanza, vuelve con
    /// <c>IdentityResult.Failed</c>. El desenlace visible tiene que ser el
    /// mismo —nada se anuncia como guardado— y el motivo que da Identity tiene
    /// que llegar al formulario, no un texto genérico.
    /// </summary>
    [Fact]
    public async Task Un_IdentityResult_fallido_sin_excepcion_al_actualizar_los_datos_se_dice_con_el_motivo()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.Consulta));
        _identidad.ResultadoDeActualizar = IdentityResult.Failed(new IdentityError { Description = "el correo ya está en uso" });

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        await GuardarAsync(cut);

        var alerta = cut.Find(".alerta-formulario").TextContent;
        alerta.Should().Contain("No pudimos guardar los cambios");
        alerta.Should().Contain("el correo ya está en uso");
        cut.FindAll(".drawer-panel").Should().NotBeEmpty("el formulario no se cierra sobre un fallo");
        _identidad.Actualizadas.Should().NotContain(AnderId,
            "UpdateAsync falló: la cuenta no se registra como actualizada");
    }

    /// <summary>
    /// <c>RemoveFromRolesAsync</c> falla antes de intentar
    /// <c>AddToRoleAsync</c>: el usuario conserva su rol anterior, que es un
    /// estado válido, en vez de arriesgarse a los dos roles a la vez que
    /// dejaría un Remove-que-sí-fue seguido de un Add-que-también.
    /// </summary>
    [Fact]
    public async Task Si_falla_quitar_el_rol_anterior_el_usuario_conserva_el_suyo_y_se_dice()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.Consulta));
        _identidad.ResultadoDeQuitarRol = IdentityResult.Failed(new IdentityError { Description = "bloqueo en la tabla de roles" });

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });
        await GuardarAsync(cut);

        var alerta = cut.Find(".alerta-formulario").TextContent;
        alerta.Should().Contain("bloqueo en la tabla de roles");
        alerta.Should().Contain("conserva su rol anterior");
        _identidad.RolesPorCuenta[AnderId].Should().Equal([RolesIdentidad.Consulta],
            "el Remove no llegó a completarse: el rol de antes sigue siendo el único");
        _identidad.Asignaciones.Should().BeEmpty("no se intenta Add sobre un Remove que falló");
    }

    /// <summary>
    /// <c>RemoveFromRolesAsync</c> sí completó y <c>AddToRoleAsync</c> falla
    /// después: el peor de los tres desenlaces, porque el usuario se queda sin
    /// ningún rol. No hay compensación posible sin la transacción que Identity
    /// no ofrece, así que se dice tal cual y se pide revisión manual.
    /// </summary>
    [Fact]
    public async Task Si_falla_asignar_el_rol_nuevo_tras_quitar_el_anterior_el_usuario_se_queda_sin_ninguno()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.Consulta));
        _identidad.ResultadoDeAsignarRol = IdentityResult.Failed(new IdentityError { Description = "la tabla de roles se cayó" });

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });
        await GuardarAsync(cut);

        var alerta = cut.Find(".alerta-formulario").TextContent;
        alerta.Should().Contain("la tabla de roles se cayó");
        alerta.Should().Contain("se quedó sin ningún rol");
        _identidad.RolesPorCuenta[AnderId].Should().BeEmpty(
            "el Remove sí completó y el Add falló: no queda ningún rol asignado");
    }

    [Fact]
    public async Task El_doble_clic_en_Guardar_no_crea_dos_cuentas()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        // Se retiene la generación del enlace de activación: ocurre DESPUÉS de
        // crear la cuenta y ANTES de cerrar el formulario, que es la única
        // ventana en la que un segundo clic sobre «Guardar» es posible.
        var token = new TaskCompletionSource<string>();
        _identidad.TokenRetenido = token;

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "doble@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Doble Clic");

        // El primer clic NO se espera aquí: su manejador está bloqueado en la
        // generación retenida y esperarlo colgaría el test.
        var primerClic = GuardarAsync(cut);

        // Que el primer guardado esté DENTRO —ya creó la cuenta y espera el
        // enlace— es la condición del caso: sin esperarla, el segundo clic
        // podría llegar antes de que se marcara el guardado en curso, y el
        // caso daría verde por una razón que no es la que dice.
        cut.WaitForAssertion(() => _identidad.Creadas.Should().ContainSingle());

        // El segundo clic TAMPOCO se espera todavía: si la guarda se rompiera,
        // su manejador entraría y quedaría bloqueado en la misma retención, y
        // el caso se colgaría en vez de fallar con un mensaje. Se suelta la
        // retención primero y se esperan los dos después.
        var segundoClic = GuardarAsync(cut);

        token.SetResult("token-de-prueba");
        await primerClic;
        await segundoClic;

        _identidad.Creadas.Should().ContainSingle("el segundo clic no vuelve a entrar en el guardado");
    }

    /// <summary>
    /// <c>CreateAsync</c> ya tuvo éxito cuando <c>AddToRoleAsync</c> falla: la
    /// cuenta existe, pero sin ningún rol. El alta no se deshace —Identity no
    /// ofrece esa transacción— y el toast no puede decir "correctamente",
    /// porque quien entre por el enlace de activación no tendrá acceso a nada.
    /// </summary>
    [Fact]
    public async Task Un_fallo_al_asignar_el_rol_en_el_alta_no_se_anuncia_como_exito()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _identidad.ResultadoDeAsignarRol = IdentityResult.Failed(new IdentityError { Description = "la tabla de roles se cayó" });

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "sinrol@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Sin Rol");
        await GuardarAsync(cut);

        // La cuenta sí se creó: no se inventa una compensación que Identity no ofrece.
        _identidad.Creadas.Should().ContainSingle().Which.Email.Should().Be("sinrol@talveg.es");
        _identidad.Asignaciones.Should().BeEmpty("AddToRoleAsync falló: no llegó a registrarse ninguna asignación");

        _toasts.Mensajes.Should().ContainSingle();
        var toast = _toasts.Mensajes[0];
        toast.Tono.Should().Be(TonoToast.Error);
        toast.Mensaje.Should().Contain("la tabla de roles se cayó")
            .And.NotContain("correctamente", "sin rol la cuenta no tiene acceso a nada: no es un éxito");

        // Y el resto del alta sigue su curso: el enlace de activación se enseña igual.
        _correo.Enviados.Should().ContainSingle();
        cut.WaitForAssertion(() =>
            cut.Find(".enlace-activacion").TextContent.Should().Contain("/cuenta/restablecer-contrasena"));
    }

    // ---------- Cartera en el alta (2026-09-28) ----------

    private static readonly Guid BeneficiarioNorte = Guid.Parse("b1b1b1b1-0000-0000-0000-000000000001");
    private static readonly Guid BeneficiarioSur = Guid.Parse("b2b2b2b2-0000-0000-0000-000000000002");

    private const string CampoCoordinador = "Coordinador CAE asignado (opcional)";

    private void OfrecerCoordinadora() => _fuente.EnRol = rol =>
        rol == RolesIdentidad.CoordinadorCae ? [Cuenta(CoordinadoraId, "coordinadora@talveg.es", "Coordinadora Activa")] : [];

    private static IReadOnlyList<IElement> CasillasEmpresasCartera(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("[aria-labelledby=etiqueta-empresas-cartera] input[type=checkbox]");

    [Fact]
    public async Task El_alta_de_un_Gestor_CAE_ofrece_las_empresas_de_su_cartera_y_envia_las_marcadas()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        OfrecerCoordinadora();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        _catalogo.Registrar(BeneficiarioSur, "Montajes del Sur");

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        CasillasEmpresasCartera(cut).Should().BeEmpty("la cartera solo se ofrece al elegir Gestor CAE");

        await EscribirAsync(cut, "Correo", "gestora@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Gestora Nueva");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });

        cut.WaitForAssertion(() => CasillasEmpresasCartera(cut).Should().HaveCount(2));
        var bloque = cut.Find("[aria-labelledby=etiqueta-empresas-cartera]");
        bloque.TextContent.Should().Contain("Empresas de su cartera").And.Contain("Talleres Norte").And.Contain("TN");
        bloque.TextContent.Should().NotContainEquivalentOf("tenant", "en pantalla se dice empresa");

        await CasillasEmpresasCartera(cut)[0].ChangeAsync(new() { Value = true });
        await CampoPorEtiqueta(cut, CampoCoordinador).ChangeAsync(new() { Value = CoordinadoraId.ToString() });
        await GuardarAsync(cut);

        var alta = _mediador.Enviadas.OfType<CrearUsuarioCommand>().Should().ContainSingle().Subject;
        alta.TenantsCartera.Should().Equal(BeneficiarioNorte);
        alta.CoordinadorUsuarioId.Should().Be(CoordinadoraId);
        var creada = _identidad.Creadas.Should().ContainSingle().Subject;
        _catalogo.Incorporadas.Should().Equal((BeneficiarioNorte, creada.Id));
    }

    [Fact]
    public async Task Sin_empresas_asignables_el_alta_de_un_Gestor_CAE_no_muestra_el_bloque_de_cartera()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });

        _mediador.Enviadas.OfType<ObtenerEmpresasAsignablesEnAltaQuery>().Should().ContainSingle();
        cut.FindAll("[aria-labelledby=etiqueta-empresas-cartera]").Should().BeEmpty();
    }

    [Fact]
    public async Task Empresas_marcadas_y_despues_otro_rol_no_viajan_en_el_alta()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "consulta@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Consulta Nueva");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });
        cut.WaitForAssertion(() => CasillasEmpresasCartera(cut).Should().ContainSingle());
        await CasillasEmpresasCartera(cut)[0].ChangeAsync(new() { Value = true });
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Consulta });
        await GuardarAsync(cut);

        _mediador.Enviadas.OfType<CrearUsuarioCommand>().Should().ContainSingle()
            .Which.TenantsCartera.Should().BeNull("la cartera es solo de Gestor CAE");
        _catalogo.Incorporadas.Should().BeEmpty();
        _identidad.Creadas.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_volver_a_Gestor_CAE_la_cartera_y_el_coordinador_empiezan_de_cero(bool fallaLaSegundaLectura)
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        OfrecerCoordinadora();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "gestora@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Gestora Nueva");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });
        cut.WaitForAssertion(() => CasillasEmpresasCartera(cut).Should().ContainSingle());
        await CasillasEmpresasCartera(cut)[0].ChangeAsync(new() { Value = true });
        await CampoPorEtiqueta(cut, CampoCoordinador).ChangeAsync(new() { Value = CoordinadoraId.ToString() });

        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Consulta });
        if (fallaLaSegundaLectura)
        {
            _catalogo.LecturasQueFallan = 1;
            _fuente.EnRol = _ => throw new TimeoutException("Lectura de prueba.");
        }
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });

        if (fallaLaSegundaLectura)
            CasillasEmpresasCartera(cut).Should().BeEmpty();
        else
            CasillasEmpresasCartera(cut).Should().ContainSingle().Which.HasAttribute("checked").Should().BeFalse();
        await GuardarAsync(cut);

        var alta = _mediador.Enviadas.OfType<CrearUsuarioCommand>().Should().ContainSingle().Subject;
        alta.TenantsCartera.Should().BeEmpty("solo se guarda lo que se ve marcado");
        alta.CoordinadorUsuarioId.Should().BeNull();
        _identidad.Creadas.Should().ContainSingle();
        _catalogo.Incorporadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_coordinador_que_ya_no_esta_en_la_lista_no_viaja_en_el_alta()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        OfrecerCoordinadora();

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "gestora@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Gestora Nueva");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.GestorCae });
        await CampoPorEtiqueta(cut, CampoCoordinador).ChangeAsync(new() { Value = Guid.NewGuid().ToString() });
        await GuardarAsync(cut);

        _mediador.Enviadas.OfType<CrearUsuarioCommand>().Should().ContainSingle().Which.CoordinadorUsuarioId.Should().BeNull();
    }

    // ---------- Principal y apoyo en «Asignar empresas» (ADR-011 § 2.7, enmienda 2026-10-08) ----------

    private static readonly Guid OperacionNorte = Guid.Parse("0a0a0a0a-0000-0000-0000-00000000000a");
    private static readonly Guid OperacionSur = Guid.Parse("0b0b0b0b-0000-0000-0000-00000000000b");

    private void SembrarCarteraViva(Guid operacion, Guid tenant, string nombre, Guid usuario, string rol, bool principal) =>
        _catalogo.CarterasVivas.Add((TenantDelArnes, new CarteraVivaDeOperacion(operacion, tenant, nombre, usuario, rol, principal, null)));

    /// <summary>Ander lleva Talleres Norte como principal y Montajes del Sur de apoyo; de Sur responde <paramref name="principalDeSur"/>.</summary>
    private void SembrarPrincipalYApoyo(bool principalDeSur = true)
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.GestorCae),
            (Cuenta(CoordinadoraId, "c.coordina@talveg.es", "Carmen Coordina"), RolesIdentidad.CoordinadorCae));
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        _catalogo.Registrar(BeneficiarioSur, "Montajes del Sur");
        _catalogo.EnCartera.Add(new TenantEnCarteraDeGestor(BeneficiarioNorte, "Talleres Norte"));
        _catalogo.EnCartera.Add(new TenantEnCarteraDeGestor(BeneficiarioSur, "Montajes del Sur"));
        SembrarCarteraViva(OperacionNorte, BeneficiarioNorte, "Talleres Norte", AnderId, RolesIdentidad.GestorCae, principal: true);
        SembrarCarteraViva(OperacionSur, BeneficiarioSur, "Montajes del Sur", AnderId, RolesIdentidad.GestorCae, principal: false);
        SembrarCarteraViva(OperacionSur, BeneficiarioSur, "Montajes del Sur", CoordinadoraId, RolesIdentidad.CoordinadorCae, principalDeSur);
    }

    private static IElement ResponsableDe(IRenderedComponent<UsuariosControlados> cut, Guid tenant) =>
        cut.Find($"[role=dialog] .responsable-empresa[data-empresa='{tenant}']");

    private static string Compacto(IElement elemento) =>
        System.Text.RegularExpressions.Regex.Replace(elemento.TextContent, @"\s+", " ").Trim();

    [Fact]
    public async Task Asignar_empresas_dice_de_cada_una_si_la_persona_es_el_principal_o_apoyo_y_quien_responde()
    {
        SembrarPrincipalYApoyo();
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        var norte = ResponsableDe(cut, BeneficiarioNorte);
        Compacto(norte).Should().Be("Gestor CAE principal");
        norte.QuerySelectorAll("button").Should().BeEmpty("quien ya es el principal no se designa otra vez");

        var sur = ResponsableDe(cut, BeneficiarioSur);
        sur.QuerySelector("strong")!.TextContent.Trim().Should().Be("Apoyo");
        Compacto(sur.QuerySelector("span")!).Should().Be("· Coordinador CAE principal: Carmen Coordina",
            "el rótulo del principal dice el rol de quien lleva la marca");
        sur.QuerySelectorAll("button").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Designar principal");
    }

    [Fact]
    public async Task Sin_nadie_marcado_el_dialogo_lo_dice_y_ofrece_designar()
    {
        SembrarPrincipalYApoyo(principalDeSur: false);
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        var sur = ResponsableDe(cut, BeneficiarioSur);
        sur.QuerySelector("strong")!.TextContent.Trim().Should().Be("Apoyo");
        Compacto(sur.QuerySelector("span")!).Should().Be("· Sin Gestor CAE principal");
        sur.QuerySelectorAll("button").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Designar principal");
        sur.QuerySelector("[data-motivo]").Should().BeNull("con Outbound abierto no hay motivo que dar");
    }

    /// <summary>
    /// D3, R1 (DECISION_LOG 2026-11-20, punto 5): sin principal, designar es asumir sin una baja previa, y con Outbound
    /// cerrado para el Tenant beneficiario o para el Tenant de origen del Operador CAE externo el comando lo deniega. El
    /// diálogo no lo ofrece: la visibilidad de la acción sigue la autorización real del comando.
    /// </summary>
    [Theory]
    [InlineData(true, false)]  // Tenant beneficiario cerrado
    [InlineData(false, true)]  // Tenant de origen del Operador CAE externo cerrado
    public async Task D3_sin_principal_y_con_Outbound_cerrado_el_dialogo_no_ofrece_designar(bool beneficiario, bool operador)
    {
        SembrarPrincipalYApoyo(principalDeSur: false);
        if (beneficiario) _outboundCerrados.Add(BeneficiarioSur);
        if (operador) _outboundCerrados.Add(TenantDelArnes);
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        var sur = ResponsableDe(cut, BeneficiarioSur);
        Compacto(sur.QuerySelector("span")!).Should().Be("· Sin Gestor CAE principal", "la empresa se pinta igual");
        sur.QuerySelectorAll("button").Should().BeEmpty("el comando lo denegaría");
        sur.QuerySelector("[data-motivo=outbound-cerrado]")!.TextContent.Trim()
            .Should().Be("No se puede designar: una de las organizaciones implicadas no tiene contratado Acredita.",
                "la acción no desaparece sin explicación");
        ResponsableDe(cut, BeneficiarioNorte).QuerySelectorAll("button").Should().BeEmpty("control: Ander ya es el principal");
        ResponsableDe(cut, BeneficiarioNorte).QuerySelector("[data-motivo]").Should().BeNull("quien ya es principal no tiene nada que explicar");
    }

    private void PonerFechaDeFin(Guid operacion, Guid usuario)
    {
        var i = _catalogo.CarterasVivas.FindIndex(c => c.Cartera.AsignacionOperacionId == operacion && c.Cartera.UsuarioId == usuario);
        _catalogo.CarterasVivas[i] = (TenantDelArnes, _catalogo.CarterasVivas[i].Cartera with
        {
            VigenciaHasta = new DateTime(2099, 1, 15, 12, 0, 0, DateTimeKind.Utc),
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_apoyo_con_fecha_de_fin_no_se_ofrece_como_principal_y_el_dialogo_dice_por_que(bool conPrincipal)
    {
        SembrarPrincipalYApoyo(principalDeSur: conPrincipal);
        PonerFechaDeFin(OperacionSur, AnderId);
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        var sur = ResponsableDe(cut, BeneficiarioSur);
        sur.QuerySelectorAll("button").Should().BeEmpty("el comando lo denegaría");
        sur.QuerySelector("[data-motivo=fecha-de-fin]")!.TextContent.Trim().Should().Be(
            "No se puede designar: su acceso tiene fecha de fin. Retírale la empresa y vuelve a asignársela sin fecha de fin.");
    }

    [Fact]
    public async Task Con_Outbound_cerrado_y_fecha_de_fin_el_motivo_es_Outbound_y_no_se_aconseja_retirar_la_empresa()
    {
        SembrarPrincipalYApoyo(principalDeSur: false);
        PonerFechaDeFin(OperacionSur, AnderId);
        _outboundCerrados.Add(BeneficiarioSur);
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        var sur = ResponsableDe(cut, BeneficiarioSur);
        sur.QuerySelectorAll("button").Should().BeEmpty();
        sur.QuerySelector("[data-motivo=outbound-cerrado]").Should().NotBeNull(
            "la empresa retirada no se podría volver a asignar");
        sur.QuerySelector("[data-motivo=fecha-de-fin]").Should().BeNull();
    }

    [Fact]
    public async Task Un_principal_que_ya_tenia_fecha_de_fin_se_muestra_con_la_fecha_y_como_repararlo()
    {
        SembrarPrincipalYApoyo();
        PonerFechaDeFin(OperacionNorte, AnderId);
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        var norte = ResponsableDe(cut, BeneficiarioNorte);
        norte.QuerySelector("strong")!.TextContent.Trim().Should().Be("Gestor CAE principal");
        norte.QuerySelector("[data-motivo=principal-con-fecha-de-fin]")!.TextContent.Should().Contain("/01/2099");
    }

    [Fact]
    public async Task D3_con_principal_el_dialogo_ofrece_designar_aunque_Outbound_este_cerrado()
    {
        SembrarPrincipalYApoyo(principalDeSur: true);
        _outboundCerrados.Add(BeneficiarioSur);
        _outboundCerrados.Add(TenantDelArnes);
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        ResponsableDe(cut, BeneficiarioSur).QuerySelectorAll("button").Should().ContainSingle()
            .Which.TextContent.Trim().Should().Be("Designar principal", "con principal designar sustituye y sigue permitido");
        ResponsableDe(cut, BeneficiarioSur).QuerySelector("[data-motivo]").Should().BeNull();
    }

    [Fact]
    public async Task Designar_principal_es_un_acto_propio_envia_la_operacion_y_la_persona_y_actualiza_el_rotulo()
    {
        SembrarPrincipalYApoyo();
        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        await ResponsableDe(cut, BeneficiarioSur).QuerySelector("button")!.ClickAsync(new());

        var orden = _mediador.Enviadas.OfType<DesignarGestorCaePrincipalCommand>().Should().ContainSingle().Subject;
        orden.Should().Be(new DesignarGestorCaePrincipalCommand(OperacionSur, AnderId));
        _mediador.Enviadas.OfType<AsignarCarteraGestorCaeCommand>().Should().BeEmpty("no pasa por «Guardar» ni toca las casillas");
        cut.WaitForAssertion(() => Compacto(ResponsableDe(cut, BeneficiarioSur)).Should().Be("Gestor CAE principal"));
        _catalogo.CarterasVivas.Where(c => c.Cartera.AsignacionOperacionId == OperacionSur && c.Cartera.EsPrincipal)
            .Select(c => c.Cartera.UsuarioId).Should().Equal(AnderId);
        _catalogo.CarterasVivas.Should().HaveCount(3, "quien pierde la marca conserva su cartera");
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Ander Beitia es ahora el Gestor CAE principal de Montajes del Sur.");
        CasillasAsignarEmpresas(cut).Should().OnlyContain(c => c.HasAttribute("checked"));
    }

    [Fact]
    public async Task Si_designar_falla_el_dialogo_muestra_el_motivo_y_el_rotulo_no_cambia()
    {
        SembrarPrincipalYApoyo();
        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] .responsable-empresa").Should().HaveCount(2));

        // Otro retiró su cartera de esa empresa mientras el diálogo estaba abierto.
        _catalogo.CarterasVivas.RemoveAll(c => c.Cartera.AsignacionOperacionId == OperacionSur && c.Cartera.UsuarioId == AnderId);
        await ResponsableDe(cut, BeneficiarioSur).QuerySelector("button")!.ClickAsync(new());

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("no tiene esta empresa entera en su cartera"));
        _toasts.Mensajes.Should().BeEmpty();
        _catalogo.CarterasVivas.Single(c => c.Cartera.EsPrincipal && c.Cartera.AsignacionOperacionId == OperacionSur)
            .Cartera.UsuarioId.Should().Be(CoordinadoraId);
    }

    // ---------- Asignar empresas a un Gestor CAE existente (2026-09-28) ----------

    private static IReadOnlyList<IElement> CasillasAsignarEmpresas(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("[role=dialog] .lista-seleccion-multiple input[type=checkbox]");

    private static Task GuardarAsignarEmpresasAsync(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Guardar").ClickAsync(new());

    private void SembrarAdministradoraYGestor()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.GestorCae),
            (Cuenta(Guid.Parse("c0c0c0c0-0000-0000-0000-00000000c0c0"), "c.consulta@talveg.es", "Carla Consulta"), RolesIdentidad.Consulta));
    }

    [Fact]
    public async Task Asignar_empresas_solo_se_ofrece_para_un_Gestor_CAE()
    {
        SembrarAdministradoraYGestor();
        var cut = Renderizar();

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim())
            .Should().Contain("Asignar empresas");

        await AbrirMenuAsync(cut, "c.consulta@talveg.es");
        Fila(cut, "c.consulta@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Should().NotContain(b => b.TextContent.Trim() == "Asignar empresas");
    }

    [Fact]
    public async Task Asignar_empresas_marca_lo_que_ya_tiene_y_envia_solo_los_cambios()
    {
        SembrarAdministradoraYGestor();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        _catalogo.Registrar(BeneficiarioSur, "Montajes del Sur");
        _catalogo.EnCartera.Add(new TenantEnCarteraDeGestor(BeneficiarioNorte, "Talleres Norte"));
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");

        // Ordenadas por nombre: Montajes del Sur, Talleres Norte. Norte ya está en su cartera.
        cut.WaitForAssertion(() => CasillasAsignarEmpresas(cut).Should().HaveCount(2));
        var casillas = CasillasAsignarEmpresas(cut);
        casillas[0].HasAttribute("checked").Should().BeFalse();
        casillas[1].HasAttribute("checked").Should().BeTrue("ya la tiene entera en su cartera");
        cut.Find("[role=dialog]").TextContent.Should().NotContainEquivalentOf("tenant", "en pantalla se dice empresa");

        await casillas[0].ChangeAsync(new() { Value = true });
        await CasillasAsignarEmpresas(cut)[1].ChangeAsync(new() { Value = false });
        await GuardarAsignarEmpresasAsync(cut);

        var orden = _mediador.Enviadas.OfType<AsignarCarteraGestorCaeCommand>().Should().ContainSingle().Subject;
        orden.GestorUsuarioId.Should().Be(AnderId);
        orden.TenantsAAsignar.Should().Equal(BeneficiarioSur);
        orden.TenantsARetirar.Should().Equal(BeneficiarioNorte);
        _catalogo.Incorporadas.Should().Equal((BeneficiarioSur, AnderId));
        _catalogo.Retiradas.Should().Equal(BeneficiarioNorte);
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Contain("Ander Beitia");
    }

    [Fact]
    public async Task Una_empresa_que_el_Gestor_CAE_ya_tiene_por_otra_via_no_se_ofrece_para_asignar()
    {
        SembrarAdministradoraYGestor();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        _catalogo.PorOtraVia.Add(BeneficiarioNorte);
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");

        cut.WaitForAssertion(() => CasillasAsignarEmpresas(cut).Should().ContainSingle());
        CasillasAsignarEmpresas(cut)[0].HasAttribute("disabled").Should().BeTrue("asignarla otra vez falla siempre (YaTieneCartera)");
        var texto = cut.Find("[role=dialog]").TextContent;
        texto.Should().Contain("ya la tiene asignada por otra vía");
        texto.Should().NotContainAny("parte de sus Clientes", "reparto", "parcial");
    }

    [Fact]
    public async Task Asignar_empresas_sin_cambios_no_envia_nada()
    {
        SembrarAdministradoraYGestor();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => CasillasAsignarEmpresas(cut).Should().ContainSingle());

        var guardar = cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Guardar");
        guardar.HasAttribute("disabled").Should().BeTrue("no hay nada que guardar");
        guardar.GetAttribute("title").Should().Be("Marca o desmarca alguna empresa", "un primario deshabilitado dice por qué");
        _mediador.Enviadas.OfType<AsignarCarteraGestorCaeCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_empresas_asignables_el_dialogo_lo_dice_y_Guardar_dice_por_que_esta_deshabilitado()
    {
        SembrarAdministradoraYGestor();
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("no gestiona ninguna empresa que se pueda asignar"));
        CasillasAsignarEmpresas(cut).Should().BeEmpty();
        var guardar = cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Guardar");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Contain("no gestiona ninguna empresa que se pueda asignar");
    }

    [Fact]
    public async Task Si_falla_la_carga_de_empresas_el_motivo_sale_en_el_aviso_fijo_sin_decir_que_no_hay_empresas_y_Guardar_lo_repite()
    {
        SembrarAdministradoraYGestor();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        var cut = Renderizar();
        var despacharReal = _mediador.Despachar!;
        _mediador.Despachar = (peticion, ct) => peticion is ObtenerCarteraDeGestorCaeQuery
            ? throw new InvalidOperationException("Fallo simulado de la carga.")
            : despacharReal(peticion, ct);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog] [role=alert]").Should().ContainSingle());
        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().NotContain("no gestiona ninguna empresa", "el fallo de carga no es «no hay empresas»");
        var guardar = cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Guardar");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be(cut.Find("[role=dialog] [role=alert]").TextContent.Trim(), "el motivo de «Guardar» es el error de carga");
    }

    [Fact]
    public async Task El_rechazo_del_servidor_al_asignar_empresas_se_quita_al_marcar_otra_casilla()
    {
        SembrarAdministradoraYGestor();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        _catalogo.Registrar(BeneficiarioSur, "Montajes del Sur");
        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => CasillasAsignarEmpresas(cut).Should().HaveCount(2));
        _catalogo.Asignables.Clear();
        await CasillasAsignarEmpresas(cut)[0].ChangeAsync(new() { Value = true });
        await GuardarAsignarEmpresasAsync(cut);
        cut.FindAll("[role=dialog] [role=alert]").Should().ContainSingle("control positivo: el rechazo está a la vista");

        await CasillasAsignarEmpresas(cut)[1].ChangeAsync(new() { Value = true });

        cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty("el motivo era del intento anterior; si no, el kit sigue bloqueando Escape y el clic fuera");
    }

    [Fact]
    public async Task Si_el_servidor_rechaza_el_cambio_el_dialogo_sigue_abierto_y_lo_dice()
    {
        SembrarAdministradoraYGestor();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");
        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Asignar empresas");
        cut.WaitForAssertion(() => CasillasAsignarEmpresas(cut).Should().ContainSingle());

        // La operación desaparece mientras el diálogo está abierto.
        _catalogo.Asignables.Clear();
        await CasillasAsignarEmpresas(cut)[0].ChangeAsync(new() { Value = true });
        await GuardarAsignarEmpresasAsync(cut);

        cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Contain("ya no gestiona");
        _catalogo.Incorporadas.Should().BeEmpty();
    }

    // ---------- El Coordinador CAE abre /usuarios solo para su equipo (2026-09-29) ----------

    private static readonly Guid CoordinadoraId = Guid.Parse("c1c1c1c1-0000-0000-0000-00000000c1c1");

    private void SembrarEquipoYOtros()
    {
        var suyo = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        suyo.CoordinadorUsuarioId = CoordinadoraId;
        var deOtro = Cuenta(Guid.Parse("d0d0d0d0-0000-0000-0000-00000000d0d0"), "otro.gestor@talveg.es", "Gestor De Otro Equipo");
        deOtro.CoordinadorUsuarioId = Guid.NewGuid();
        Sembrar(
            (Cuenta(CoordinadoraId, "coord@talveg.es", "Coordinadora"), RolesIdentidad.CoordinadorCae),
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (suyo, RolesIdentidad.GestorCae),
            (deOtro, RolesIdentidad.GestorCae),
            (Cuenta(Guid.Parse("c0c0c0c0-0000-0000-0000-00000000c0c0"), "c.consulta@talveg.es", "Carla Consulta"), RolesIdentidad.Consulta));
    }

    [Fact]
    public async Task El_Coordinador_CAE_ve_solo_a_su_equipo_y_solo_la_accion_Asignar_empresas()
    {
        SembrarEquipoYOtros();
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte");

        var cut = Renderizar(actorId: CoordinadoraId, rolActor: RolesIdentidad.CoordinadorCae);

        Filas(cut).Select(f => f.QuerySelector(".lista-identificador")!.TextContent.Trim()).Should().Equal("a.beitia@talveg.es");
        cut.Markup.Should().NotContain("otro.gestor@talveg.es").And.NotContain("marta.r@talveg.es").And.NotContain("c.consulta@talveg.es");
        cut.FindAll(".cabecera-listado-primaria button").Should().BeEmpty("sin alta de usuarios");
        _mediador.Enviadas.OfType<ObtenerEquipoDeCoordinadorQuery>().Should().ContainSingle();

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim())
            .Should().Equal("Asignar empresas");

        await Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item").Single().ClickAsync(new());
        cut.WaitForAssertion(() => CasillasAsignarEmpresas(cut).Should().ContainSingle());
        await CasillasAsignarEmpresas(cut)[0].ChangeAsync(new() { Value = true });
        await GuardarAsignarEmpresasAsync(cut);

        _mediador.Enviadas.OfType<AsignarCarteraGestorCaeCommand>().Should().ContainSingle()
            .Which.TenantsAAsignar.Should().Equal(BeneficiarioNorte);
    }

    [Fact]
    public async Task El_Administrador_sigue_viendo_a_todos_y_todas_las_acciones()
    {
        SembrarEquipoYOtros();
        var cut = Renderizar(actorId: MartaId);

        Filas(cut).Should().HaveCount(5);
        cut.FindAll(".cabecera-listado-primaria button").Should().NotBeEmpty();
        _mediador.Enviadas.OfType<ObtenerEquipoDeCoordinadorQuery>().Should().BeEmpty();
        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim())
            .Should().Contain(["Editar", "Desactivar", "Asignar empresas"]);
    }

    // -------------------------------------- el permiso sobre lo sensible

    [Fact]
    public void El_interruptor_del_permiso_sensible_no_se_ofrece_sobre_la_propia_cuenta()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: MartaId);
        Fila(cut, "marta.r@talveg.es").QuerySelector(".menu-acciones-disparador")!.Click();
        cut.FindAll(".menu-acciones-item").Single(b => b.TextContent.Trim() == "Editar").Click();

        cut.WaitForAssertion(() => cut.Find(".drawer-panel").TextContent.Should().Contain("Editar usuario"));
        cut.FindAll(".bloque-permiso-sensible").Should().BeEmpty(
            "editando tu propia cuenta el interruptor ni se ofrece");
    }

    [Fact]
    public async Task DireccionCae_no_ve_el_interruptor_y_el_permiso_guardado_se_conserva()
    {
        var otroAdmin = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        otroAdmin.PermisoConsultarAccesoDocumentosSensibles = true;
        Sembrar(
            (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae),
            (otroAdmin, RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: JonId, rolActor: RolesIdentidad.DireccionCae);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        cut.FindAll(".bloque-permiso-sensible").Should().BeEmpty(
            "DEC-36: solo otro Administrador concede o revoca este permiso");

        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        await GuardarAsync(cut);

        _identidad.Cuentas[AnderId].NombreCompleto.Should().Be("Ander Beitia Zabala");
        _identidad.Cuentas[AnderId].PermisoConsultarAccesoDocumentosSensibles.Should().BeTrue(
            "quien no puede tocarlo tampoco puede revocarlo al editar otro campo");
    }

    [Fact]
    public async Task Guardar_el_nombre_desde_una_ficha_anterior_no_deshace_la_promocion_por_Soporte_TALVEG()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.Consulta));
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");

        _identidad.RolesPorCuenta[AnderId] = [RolesIdentidad.Administrador];
        _identidad.Cuentas[AnderId].ConcurrencyStamp = Guid.NewGuid().ToString();
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should().Contain("La cuenta ha cambiado");
        _identidad.Cuentas[AnderId].NombreCompleto.Should().Be("Ander Beitia");
        _identidad.RolesPorCuenta[AnderId].Should().Equal(RolesIdentidad.Administrador);
        _identidad.Actualizadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Guardar_el_nombre_no_restituye_el_permiso_ni_el_equipo_retirados(bool permiso)
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.PermisoConsultarAccesoDocumentosSensibles = permiso;
        ander.CoordinadorUsuarioId = permiso ? null : JonId;
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.CoordinadorCae),
            (ander, permiso ? RolesIdentidad.Administrador : RolesIdentidad.GestorCae));
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");

        ander.CoordinadorUsuarioId = null;
        ander.PermisoConsultarAccesoDocumentosSensibles = false;
        ander.ConcurrencyStamp = Guid.NewGuid().ToString();
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should().Contain("La cuenta ha cambiado");
        ander.CoordinadorUsuarioId.Should().BeNull();
        ander.PermisoConsultarAccesoDocumentosSensibles.Should().BeFalse();
        ander.NombreCompleto.Should().Be("Ander Beitia");
        _identidad.Actualizadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Otro_Administrador_si_puede_concederlo()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        var casilla = cut.Find(".bloque-permiso-sensible input[type=checkbox]");
        await casilla.ChangeAsync(new() { Value = true });
        await GuardarAsync(cut);

        _identidad.Cuentas[AnderId].PermisoConsultarAccesoDocumentosSensibles.Should().BeTrue();
    }

    /// <summary>
    /// La regla que esta pantalla no puede relajar: nadie se concede ni se
    /// revoca a sí mismo el permiso sobre el rastro de documentos sensibles,
    /// ni siquiera siendo Administrador. El interruptor no se ofrece sobre la
    /// propia fila, pero la defensa de verdad está en el guardado — y es esa
    /// la que se prueba aquí, forzando el valor por debajo del marcado.
    /// </summary>
    [Fact]
    public async Task La_autoconcesion_del_permiso_sensible_se_rechaza_en_el_guardado_y_se_explica()
    {
        var marta = Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez");
        marta.PermisoConsultarAccesoDocumentosSensibles = false;
        Sembrar((marta, RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "marta.r@talveg.es", "Editar");

        // El interruptor no está en pantalla (ya lo fija otro caso): se fuerza
        // el campo como lo haría un cliente manipulado, que es la situación
        // contra la que existe la guarda del servidor.
        ForzarPermisoEnFormulario(cut, true);
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should()
            .Contain("No puedes conceder ni revocar tu propio permiso");
        _identidad.Cuentas[MartaId].PermisoConsultarAccesoDocumentosSensibles.Should().BeFalse(
            "la autoconcesión no llega a escribirse");
        _identidad.Actualizadas.Should().BeEmpty("el rechazo corta antes de tocar la cuenta");
    }

    [Fact]
    public async Task La_autorrevocacion_del_propio_permiso_tambien_se_rechaza()
    {
        var marta = Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez");
        marta.PermisoConsultarAccesoDocumentosSensibles = true;
        Sembrar((marta, RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "marta.r@talveg.es", "Editar");

        ForzarPermisoEnFormulario(cut, false);
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should()
            .Contain("No puedes conceder ni revocar tu propio permiso");
        _identidad.Cuentas[MartaId].PermisoConsultarAccesoDocumentosSensibles.Should().BeTrue(
            "borrar el rastro de quién lo tenía es tan grave como concedérselo");
    }

    [Fact]
    public async Task Un_Administrador_puede_cambiar_su_propio_rol_y_el_permiso_se_retira_solo()
    {
        var marta = Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez");
        marta.PermisoConsultarAccesoDocumentosSensibles = true;
        Sembrar((marta, RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "marta.r@talveg.es", "Editar");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Consulta });
        await GuardarAsync(cut);

        // No es una revocación decidida por nadie: es la consecuencia de dejar
        // de ser Administrador. Bloquearla impediría cambiarse el propio rol.
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
        _identidad.Cuentas[MartaId].PermisoConsultarAccesoDocumentosSensibles.Should().BeFalse();
        _identidad.Asignaciones.Should().ContainSingle().Which.Rol.Should().Be(RolesIdentidad.Consulta);
    }

    /// <summary>
    /// Hueco detectado 2026-09-12: la retirada del permiso al perder el rol
    /// Administrador vivía dentro del "si quien edita es Administrador", así
    /// que un DireccionCae que degradaba a un Administrador dejaba el permiso
    /// vivo en base — inerte mientras el rol no volviera, pero recuperable sin
    /// que ningún Administrador lo concediera en cuanto alguien reasignara el
    /// rol. DireccionCae sí puede cambiar el Rol desde esta pantalla (no ve el
    /// interruptor, pero el &lt;select&gt; de Rol no tiene guarda por actor);
    /// la retirada debe ejecutarse igual.
    /// </summary>
    [Fact]
    public async Task DireccionCae_degrada_a_un_Administrador_y_el_permiso_se_retira_solo()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.PermisoConsultarAccesoDocumentosSensibles = true;
        Sembrar(
            (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae),
            (ander, RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: JonId, rolActor: RolesIdentidad.DireccionCae);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Consulta });
        await GuardarAsync(cut);

        cut.FindAll(".alerta-formulario").Should().BeEmpty();
        _identidad.Cuentas[AnderId].PermisoConsultarAccesoDocumentosSensibles.Should().BeFalse(
            "perder el rol Administrador retira el permiso, decida quien decida el cambio de rol");
        _identidad.Asignaciones.Should().ContainSingle().Which.Rol.Should().Be(RolesIdentidad.Consulta);
    }

    /// <summary>
    /// Decisión del 2026-10-30: solo un Administrador concede Administrador.
    /// Hasta entonces un DireccionCae promocionaba aquí a Administrador (y el
    /// permiso sensible histórico nacía en false). Ahora el selector no se lo
    /// ofrece, y si se fuerza el valor como lo haría un cliente manipulado,
    /// Application lo rechaza sin tocar ni el rol ni el permiso.
    /// </summary>
    [Fact]
    public async Task DireccionCae_no_promociona_a_Administrador_aunque_se_salte_el_selector()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.PermisoConsultarAccesoDocumentosSensibles = true;
        Sembrar(
            (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae),
            (ander, RolesIdentidad.Consulta));

        var cut = Renderizar(actorId: JonId, rolActor: RolesIdentidad.DireccionCae);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        OpcionesDeRol(cut).Should().NotContain(RolesIdentidad.Administrador);

        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Administrador });
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should().Contain("Solo un Administrador de la organización puede conceder");
        _identidad.Asignaciones.Should().BeEmpty();
        _identidad.RolesPorCuenta[AnderId].Should().Equal(RolesIdentidad.Consulta);
        _identidad.Cuentas[AnderId].PermisoConsultarAccesoDocumentosSensibles.Should().BeTrue("no se escribió nada");
    }

    /// <summary>
    /// Decisión del 2026-10-30, en el selector: Dirección CAE no ve Administrador
    /// al dar de alta, pero sí el resto de roles, también Dirección CAE.
    /// </summary>
    [Fact]
    public async Task DireccionCae_no_ve_Administrador_en_el_selector_del_alta()
    {
        Sembrar((Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae));

        var cut = Renderizar(actorId: JonId, rolActor: RolesIdentidad.DireccionCae);
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());

        OpcionesDeRol(cut).Should().BeEquivalentTo(RolesIdentidad.Todos.Where(r => r != RolesIdentidad.Administrador));
    }

    /// <summary>
    /// Editando a un Administrador existente, Dirección CAE sigue viendo su rol en
    /// la lista: conservarlo no es concederlo, y sin él un guardado del nombre lo
    /// degradaría. El guardado del nombre pasa.
    /// </summary>
    [Fact]
    public async Task DireccionCae_editando_a_un_Administrador_ve_su_rol_y_guarda_el_nombre()
    {
        Sembrar(
            (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: JonId, rolActor: RolesIdentidad.DireccionCae);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        OpcionesDeRol(cut).Should().Contain(RolesIdentidad.Administrador);

        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        await GuardarAsync(cut);

        cut.FindAll(".alerta-formulario").Should().BeEmpty();
        _identidad.Cuentas[AnderId].NombreCompleto.Should().Be("Ander Beitia Zabala");
        _identidad.RolesPorCuenta[AnderId].Should().Equal(RolesIdentidad.Administrador);
    }

    /// <summary>
    /// Escribe el campo privado del formulario. No hay otra vía: el marcado
    /// oculta el interruptor sobre la propia cuenta a propósito, y lo que se
    /// quiere probar es justamente que el guardado no se fía de ese marcado.
    /// </summary>
    private static void ForzarPermisoEnFormulario(IRenderedComponent<UsuariosControlados> cut, bool valor) =>
        typeof(PaginaUsuarios)
            .GetField("_permisoConsultarAccesoDocumentosSensibles",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(cut.Instance, valor);

    // ------------------------------------------------------ el vínculo CIF

    [Fact]
    public async Task Sin_empresa_confirmada_el_alta_de_un_usuario_de_portal_no_se_guarda()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "portal@refrielectric.es");
        await EscribirAsync(cut, "Nombre completo", "Carmen Ruiz");
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Cliente });
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should()
            .Contain("identificación fiscal de la empresa a vincular");
        _identidad.Creadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_CIF_que_no_existe_y_un_fallo_al_comprobarlo_no_se_dicen_igual()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _mediador.EmpresasPorCif["A48220917"] = new EmpresaPorCifDto(EmpresaId, "Refrielectric S.A.", "A48220917");

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Cliente });

        await EscribirAsync(cut, "Identificación fiscal de la empresa a vincular", "A48220917");
        cut.WaitForAssertion(() =>
            cut.Find(".pista-documento-exito").TextContent.Should().Contain("Refrielectric S.A."));

        await EscribirAsync(cut, "Identificación fiscal de la empresa a vincular", "B00000000");
        cut.WaitForAssertion(() =>
            cut.Find(".pista-documento-error").TextContent.Should().Contain("No encontramos ninguna empresa"));

        _mediador.Retener = peticion => peticion is BuscarEmpresaPorCifQuery
            ? Task.FromException<object?>(new InvalidOperationException("la consulta se cayó"))
            : null;

        await EscribirAsync(cut, "Identificación fiscal de la empresa a vincular", "C11111111");
        cut.WaitForAssertion(() =>
        {
            var pista = cut.Find(".pista-documento-error").TextContent;
            pista.Should().Contain("No pudimos comprobar esta identificación fiscal");
            pista.Should().NotContain("créala primero", "mandar a crear una empresa que quizá existe la duplica");
        });
    }

    /// <summary>
    /// «Buscando…» no puede quedarse fijo: una comprobación de CIF que no vuelve (y que ignora el token) acaba, al
    /// vencer el tope de espera, en el error de comprobación y deja de ocupar el botón de guardar.
    /// </summary>
    [Fact]
    public async Task Una_comprobacion_de_CIF_que_no_vuelve_acaba_en_error_y_no_deja_Buscando_fijo()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _mediador.Retener = peticion =>
            peticion is BuscarEmpresaPorCifQuery ? new TaskCompletionSource<object?>().Task : null; // nunca vuelve

        var cut = Renderizar(tiempoMaximoBusquedaCif: TimeSpan.FromMilliseconds(500));
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Cliente });

        // Sin await: el evento no termina hasta que la comprobación acaba (aquí, por el tope).
        var escritura = EscribirAsync(cut, "Identificación fiscal de la empresa a vincular", "A48220917");

        cut.WaitForAssertion(() =>
        {
            var pista = cut.Find(".pista-documento-error").TextContent;
            pista.Should().Contain("No pudimos comprobar esta identificación fiscal");
            pista.Should().NotContain("créala primero");
            cut.Markup.Should().NotContain("Buscando…");
        }, TimeSpan.FromSeconds(10));

        await escritura;
    }

    /// <summary>
    /// Una cancelación que no viene del cierre de la página (un handler que se cancela por su cuenta) es un fallo, no
    /// una retirada: antes la búsqueda salía sin apagar «Buscando…» y sin decir nada.
    /// </summary>
    [Fact]
    public async Task Una_comprobacion_de_CIF_cancelada_por_otro_motivo_que_el_cierre_se_dice_como_error()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        _mediador.Retener = peticion => peticion is BuscarEmpresaPorCifQuery
            ? Task.FromException<object?>(new OperationCanceledException("cancelada por el handler"))
            : null;

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Cliente });

        await EscribirAsync(cut, "Identificación fiscal de la empresa a vincular", "A48220917");

        cut.WaitForAssertion(() =>
        {
            cut.Find(".pista-documento-error").TextContent.Should().Contain("No pudimos comprobar esta identificación fiscal");
            cut.Markup.Should().NotContain("Buscando…");
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Una_comprobacion_de_CIF_vieja_no_pisa_a_la_del_CIF_que_se_ve_escrito()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var primera = new TaskCompletionSource<object?>();
        var primeraSalio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Retener = peticion =>
        {
            if (peticion is not BuscarEmpresaPorCifQuery { Cif: "A48220917" }) return null;
            primeraSalio.TrySetResult();
            return primera.Task;
        };
        _mediador.EmpresasPorCif["B50331406"] = new EmpresaPorCifDto(EmpresaId, "Montajes Ebro S.L.", "B50331406");

        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.Cliente });

        // El primero se queda retenido; no se espera su escritura (colgaría).
        var retenida = EscribirAsync(cut, "Identificación fiscal de la empresa a vincular", "A48220917");

        // Hay que esperar a que la primera búsqueda SALGA de verdad: si se
        // teclea el segundo CIF antes de que venza el rebote de CampoTexto,
        // el rebote cancela la primera, nunca llega a haber dos en vuelo y el
        // caso probaría otra cosa. Se espera a que el mediador la reciba, no a
        // un sondeo de 1 s: el rebote es un Task.Delay real de 300 ms y con la
        // máquina cargada se comía el plazo entero (#2261). El plazo de 10 s
        // solo evita que el test se cuelgue si la búsqueda no sale nunca.
        await primeraSalio.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _mediador.Enviadas.OfType<BuscarEmpresaPorCifQuery>().Should().ContainSingle();

        // InputAsync espera al manejador entero: el rebote, la búsqueda (que
        // responde en el acto) y el repintado que la sigue.
        await EscribirAsync(cut, "Identificación fiscal de la empresa a vincular", "B50331406");

        cut.Find(".pista-documento-exito").TextContent.Should().Contain("Montajes Ebro S.L.");

        // Llega tarde la respuesta del CIF anterior, con OTRA empresa.
        primera.SetResult(new EmpresaPorCifDto(Guid.NewGuid(), "Refrielectric S.A.", "A48220917"));
        await retenida;

        cut.Find(".pista-documento-exito").TextContent.Should().Contain("Montajes Ebro S.L.")
            .And.NotContain("Refrielectric");
    }

    // ------------------------------------------------------- activación

    [Fact]
    public async Task Nadie_puede_desactivar_su_propia_cuenta()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "marta.r@talveg.es", "Desactivar");

        _identidad.Actualizadas.Should().BeEmpty();
        _toasts.Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be("No puedes desactivar tu propia cuenta.");
        _toasts.Mensajes[0].Tono.Should().Be(TonoToast.Error);
    }

    [Fact]
    public async Task Desactivar_a_otro_bloquea_su_cuenta_y_lo_dice()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        await ConfirmarDesactivacionAsync(cut);

        _identidad.Cuentas[AnderId].LockoutEnd.Should().Be(DateTimeOffset.MaxValue);
        _identidad.Cuentas[AnderId].LockoutEnabled.Should().BeTrue();
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Usuario desactivado.");
    }

    [Fact]
    public async Task Una_cuenta_pendiente_de_activacion_ofrece_reenviar_y_eliminar_en_vez_del_estado_normal()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId);

        Fila(cut, "a.beitia@talveg.es").TextContent.Should().Contain("Pendiente de activar")
            .And.NotContain("Activo");

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        var textosDelMenu = Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Select(b => b.TextContent.Trim()).ToList();

        textosDelMenu.Should().Contain(["Reenviar correo de activación", "Eliminar"]);
    }

    [Fact]
    public async Task Reenviar_credenciales_regenera_el_enlace_y_reenvia_el_correo()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Reenviar correo de activación");

        _correo.Enviados.Should().ContainSingle().Which.Destinatario.Should().Be("a.beitia@talveg.es");
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Correo de activación reenviado.");
        cut.WaitForAssertion(() =>
            cut.Find(".modal-header h2").TextContent.Trim().Should().Be("Correo reenviado"));
    }

    /// <summary>
    /// Revisión de Codex (2026-09-18): el toast ya decía que el envío falló,
    /// pero el modal reutilizado seguía titulándose "Correo reenviado" y
    /// afirmando que el correo había llegado — dos mensajes contradictorios
    /// en la misma pantalla.
    /// </summary>
    [Fact]
    public async Task Un_reenvio_cuyo_correo_falla_no_dice_que_se_envio()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));
        _correo.ResultadoForzado = Result.Fallo(Error.Crear("Email.NoConfigurado", "SMTP no configurado."));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Reenviar correo de activación");

        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Contain("No pudimos enviar el correo");
        cut.WaitForAssertion(() =>
            cut.Find(".modal-header h2").TextContent.Trim().Should().Be("No pudimos reenviar el correo"));
        cut.Find(".enlace-activacion").TextContent.Should().NotBeEmpty(
            "el enlace sigue siendo la vía de entrega alternativa aunque el correo fallara");
    }

    /// <summary>
    /// Sin URL pública configurada (fuera de Development) emitir el enlace invalidaría el anterior
    /// sin poder entregar el nuevo: no se emite nada, no se envía correo y el aviso no promete un
    /// enlace «abajo» que no existe.
    /// </summary>
    [Fact]
    public async Task Sin_url_publica_el_reenvio_no_emite_enlace_ni_promete_uno_abajo()
    {
        SembrarAdministradoraYPendiente();
        Services.AddSingleton(SeguridadCuentaPruebas.Enlaces(null));
        var cut = Renderizar(actorId: MartaId);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Reenviar correo de activación");

        _mediador.Enviadas.OfType<GenerarActivacionUsuarioCommand>().Should().BeEmpty(
            "emitir el enlace invalida el anterior, y sin base pública no hay nuevo que entregar");
        _correo.Enviados.Should().BeEmpty();
        var aviso = _toasts.Mensajes.Should().ContainSingle().Subject.Mensaje;
        aviso.Should().Contain("falta la URL pública").And.NotContain("queda abajo");
        cut.FindAll(".enlace-activacion").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_url_publica_el_alta_no_crea_la_cuenta_y_lo_dice_en_el_formulario()
    {
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador));
        Services.AddSingleton(SeguridadCuentaPruebas.Enlaces(null));
        var cut = Renderizar();
        await cut.Find(".cabecera-listado-primaria button").ClickAsync(new());
        await EscribirAsync(cut, "Correo", "nueva@talveg.es");
        await EscribirAsync(cut, "Nombre completo", "Persona Nueva");

        await GuardarAsync(cut);

        _mediador.Enviadas.OfType<CrearUsuarioCommand>().Should().BeEmpty("sin enlace que entregar no se crea la cuenta");
        _identidad.Creadas.Should().BeEmpty();
        cut.Markup.Should().Contain("No se creó el usuario");
        _correo.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_url_publica_corregir_el_correo_no_lo_cambia_y_lo_dice_en_el_dialogo()
    {
        SembrarAdministradoraYPendiente();
        Services.AddSingleton(SeguridadCuentaPruebas.Enlaces(null));
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Corregir correo");
        await EscribirCorreoCorregidoAsync(cut, "ander.beitia@talveg.es");

        await GuardarCorreoCorregidoAsync(cut);

        _mediador.Enviadas.OfType<CorregirCorreoCuentaPendienteCommand>().Should().BeEmpty();
        _identidad.Cuentas[AnderId].Email.Should().Be("a.beitia@talveg.es");
        cut.Markup.Should().Contain("falta la URL pública");
        _correo.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_reenvio_ensena_el_enlace_sin_esperar_a_un_correo_que_no_contesta()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));
        _correo.Retenido = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Reenviar correo de activación");

        cut.Find(".modal-header h2").TextContent.Trim().Should().Be("Enviando el correo…");
        cut.Find(".enlace-activacion").TextContent.Should().NotBeEmpty();
        _toasts.Mensajes.Should().BeEmpty("el resultado del envío aún no existe");

        // La respuesta del correo vuelve por el pool de hilos y la pantalla la pinta en un InvokeAsync que avisa con el toast
        // y repinta en el mismo turno del dispatcher. Se espera a ese aviso y luego a un InvokeAsync propio, que se encola
        // detrás de ese turno: un WaitForAssertion de 1 s medía la velocidad del runner, y con el pool o la CPU saturados
        // vencía sin llegar a comprobar nada («Check count: 0», #2171). El plazo de 10 s solo evita colgarse.
        var aviso = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _toasts.OnCambio += () => aviso.TrySetResult();
        _correo.Retenido.SetResult(Result.Exito());
        await aviso.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cut.InvokeAsync(() => { });

        cut.Find(".modal-header h2").TextContent.Trim().Should().Be("Correo reenviado");
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Correo de activación reenviado.");
    }

    // ------------------------------- corregir el correo de una cuenta pendiente (H9)

    private static Task GuardarCorreoCorregidoAsync(IRenderedComponent<UsuariosControlados> cut) =>
        BotonCorregirYEnviar(cut).ClickAsync(new());

    private static IElement BotonCorregirYEnviar(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Corregir y enviar");

    private static Task EscribirCorreoCorregidoAsync(IRenderedComponent<UsuariosControlados> cut, string valor) =>
        cut.Find("[role=dialog] input[type=email]").InputAsync(new() { Value = valor });

    private void SembrarAdministradoraYPendiente() =>
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true), RolesIdentidad.GestorCae));

    /// <summary>
    /// Espejo de presentación de <c>VerificarActivacionDeCuentaAdministradorAsync</c>: el servidor
    /// lo rechazaría al pulsar. Con la cuenta pendiente de otro rol la misma Dirección CAE sí los ve.
    /// </summary>
    [Fact]
    public async Task DireccionCae_no_ve_reenviar_ni_corregir_en_un_Administrador_sin_activar()
    {
        Sembrar(
            (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae),
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez", pendienteActivacion: true), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true), RolesIdentidad.GestorCae));
        var cut = Renderizar(actorId: JonId, rolActor: RolesIdentidad.DireccionCae);

        await AbrirMenuAsync(cut, "marta.r@talveg.es");
        Fila(cut, "marta.r@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Select(b => b.TextContent.Trim()).Should().NotContain(["Reenviar correo de activación", "Corregir correo"]);

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Select(b => b.TextContent.Trim()).Should().Contain(["Reenviar correo de activación", "Corregir correo"]);
    }

    [Fact]
    public async Task Corregir_correo_solo_se_ofrece_para_una_cuenta_pendiente_de_activacion()
    {
        SembrarAdministradoraYPendiente();
        var cut = Renderizar(actorId: MartaId);

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Select(b => b.TextContent.Trim()).Should().Contain("Corregir correo");

        await AbrirMenuAsync(cut, "marta.r@talveg.es");
        Fila(cut, "marta.r@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Select(b => b.TextContent.Trim()).Should().NotContain("Corregir correo",
                "una cuenta ya activada no cambia de correo por esta vía");
    }

    [Fact]
    public async Task Corregir_el_correo_lo_cambia_y_envia_el_enlace_a_la_direccion_nueva()
    {
        SembrarAdministradoraYPendiente();
        var cut = Renderizar(actorId: MartaId);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Corregir correo");
        await EscribirCorreoCorregidoAsync(cut, "  ander.beitia@talveg.es ");
        await GuardarCorreoCorregidoAsync(cut);

        var orden = _mediador.Enviadas.OfType<CorregirCorreoCuentaPendienteCommand>().Should().ContainSingle().Subject;
        orden.UsuarioId.Should().Be(AnderId);
        orden.CorreoNuevo.Should().Be("ander.beitia@talveg.es");
        _identidad.Cuentas[AnderId].Email.Should().Be("ander.beitia@talveg.es");
        _correo.Enviados.Should().ContainSingle().Which.Destinatario.Should().Be("ander.beitia@talveg.es",
            "el enlace nuevo va a la dirección corregida, nunca a la anterior");
        cut.WaitForAssertion(() => cut.Find(".enlace-activacion").TextContent.Should().NotBeEmpty());
        cut.Find(".modal-header h2").TextContent.Trim().Should().Be("Correo corregido",
            "el diálogo del enlace es el del reenvío, pero aquí lo que pasó es una corrección");
        cut.WaitForAssertion(() => Fila(cut, "ander.beitia@talveg.es").Should().NotBeNull());
    }

    /// <summary>
    /// Revisión puente de H9 (2/2): con la corrección de correo, la fila de una lista
    /// abierta puede enseñar una dirección que otra persona ya corrigió. El reenvío
    /// emite un enlace válido; si saliera hacia el correo de la fila, iría justo a la
    /// dirección equivocada.
    /// </summary>
    [Fact]
    public async Task Reenviar_envia_al_correo_que_la_cuenta_tiene_ahora_y_no_al_de_la_fila()
    {
        SembrarAdministradoraYPendiente();
        var cut = Renderizar(actorId: MartaId);

        // Otra sesión corrige el correo con la lista ya pintada.
        _identidad.Cuentas[AnderId].Email = "ander.beitia@talveg.es";
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Reenviar correo de activación");

        _correo.Enviados.Should().ContainSingle().Which.Destinatario.Should().Be("ander.beitia@talveg.es");
    }

    [Fact]
    public async Task Sin_un_correo_distinto_no_se_puede_guardar_la_correccion()
    {
        SembrarAdministradoraYPendiente();
        var cut = Renderizar(actorId: MartaId);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Corregir correo");

        BotonCorregirYEnviar(cut).HasAttribute("disabled").Should().BeTrue(
            "el campo abre con el correo actual: guardar tal cual sería un reenvío disfrazado");
        _mediador.Enviadas.OfType<CorregirCorreoCuentaPendienteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_correccion_falla_el_motivo_queda_en_el_dialogo_y_no_se_envia_ningun_correo()
    {
        SembrarAdministradoraYPendiente();
        var cut = Renderizar(actorId: MartaId);

        // El fallo se pone en la respuesta de Application y no en el UserManager falso:
        // el adaptador real, al fallar, limpia el contexto de EF, y el de este arnés no
        // tiene proveedor. Que un correo repetido llegue hasta aquí como fallo lo prueba
        // la integración (EnlaceDeActivacionBajoRuntimeTests); esto mide solo la pantalla.
        var despacharReal = _mediador.Despachar!;
        _mediador.Despachar = (peticion, ct) => peticion is CorregirCorreoCuentaPendienteCommand
            ? Task.FromResult<object?>(Result.Fallo<string>(
                Error.Crear("Usuarios.FalloAlCorregirCorreo", "Ese correo ya es de otra cuenta.")))
            : despacharReal(peticion, ct);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Corregir correo");
        await EscribirCorreoCorregidoAsync(cut, "marta.r@talveg.es");
        await GuardarCorreoCorregidoAsync(cut);

        cut.Find("[role=dialog]").TextContent.Should().Contain("Ese correo ya es de otra cuenta.");
        _correo.Enviados.Should().BeEmpty("sin corrección no hay enlace nuevo que enviar");
        cut.FindAll(".enlace-activacion").Should().BeEmpty();
    }

    [Fact]
    public async Task Una_confirmacion_de_baja_anterior_a_la_promocion_conserva_la_cuenta_pendiente()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Eliminar");
        _identidad.RolesPorCuenta[AnderId] = [RolesIdentidad.Administrador];
        ander.ConcurrencyStamp = Guid.NewGuid().ToString();
        await cut.InvokeAsync(() => cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Visible).Instance.OnConfirmar.InvokeAsync());

        _identidad.Eliminadas.Should().BeEmpty();
        _identidad.Cuentas.Should().ContainKey(AnderId);
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Contain("La cuenta ha cambiado");
    }

    [Fact]
    public async Task Eliminar_una_cuenta_pendiente_la_borra_tras_confirmar()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Eliminar");

        cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Visible).Instance.Mensaje.Should().Contain("a.beitia@talveg.es");
        await cut.InvokeAsync(() => cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Visible).Instance.OnConfirmar.InvokeAsync());

        _identidad.Eliminadas.Should().ContainSingle().Which.Should().Be(AnderId);
        _identidad.Cuentas.Should().NotContainKey(AnderId);
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Usuario eliminado.");
    }

    /// <summary>
    /// P0-8 (FS-01): el Administrador ofrece restablecer la verificación en dos
    /// pasos de otra cuenta de su organización que la tenga activa, y lo que se
    /// envía es el comando (la autorización real está en Application). Ni sobre
    /// la propia cuenta —que se recupera con sus códigos— ni sobre una sin 2FA.
    /// </summary>
    [Fact]
    public async Task Un_Administrador_restablece_la_2FA_de_otra_cuenta_tras_confirmar()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.TwoFactorEnabled = true;
        var marta = Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez");
        marta.TwoFactorEnabled = true;
        Sembrar((marta, RolesIdentidad.Administrador), (ander, RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId);
        await AbrirMenuAsync(cut, "marta.r@talveg.es");
        Fila(cut, "marta.r@talveg.es").QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim())
            .Should().NotContain(TextoRestablecer2fa, "la propia cuenta se recupera con sus códigos de recuperación");

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", TextoRestablecer2fa);
        var dialogo = cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Titulo == TextoRestablecer2fa);
        dialogo.Instance.Visible.Should().BeTrue();
        dialogo.Instance.Mensaje.Should().Contain("a.beitia@talveg.es");
        await cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());

        _mediador.Enviadas.OfType<RestablecerSegundoFactorCommand>().Should().ContainSingle()
            .Which.UsuarioId.Should().Be(AnderId);
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Contain("a.beitia@talveg.es");
    }

    [Theory]
    [InlineData(RolesIdentidad.Administrador, false)]
    [InlineData(RolesIdentidad.DireccionCae, true)]
    public async Task No_se_ofrece_sin_2FA_activa_ni_a_quien_no_es_Administrador(string rolActor, bool dosFactoresActivo)
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.TwoFactorEnabled = dosFactoresActivo;
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), rolActor), (ander, RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId, rolActor: rolActor);
        var disparador = Fila(cut, "a.beitia@talveg.es").QuerySelector(".menu-acciones-disparador");
        if (disparador is not null)
        {
            await AbrirMenuAsync(cut, "a.beitia@talveg.es");
            Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim())
                .Should().NotContain(TextoRestablecer2fa);
        }

        cut.Markup.Should().NotContain(TextoRestablecer2fa);
    }

    private const string TextoRestablecer2fa = "Restablecer verificación en dos pasos";

    /// <summary>
    /// Revisión de Codex (2026-09-18): <c>AsignacionCartera.UsuarioId</c> no
    /// lleva FK hacia <c>ApplicationUser</c>. Un Gestor CAE pendiente puede
    /// haber recibido ya una Asignación de Cartera antes de aceptar la
    /// invitación; borrar su cuenta de Identity dejaría esa asignación
    /// apuntando a un GUID sin cuenta resoluble. La cuenta debe seguir ahí
    /// hasta que la cartera se reasigne o se retire explícitamente.
    /// </summary>
    [Fact]
    public async Task Eliminar_una_cuenta_pendiente_con_cartera_vigente_se_rechaza()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", pendienteActivacion: true);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));
        _fuente.TieneVinculoOperativo = id => id == AnderId;

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Eliminar");
        await cut.InvokeAsync(() => cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Visible).Instance.OnConfirmar.InvokeAsync());

        _identidad.Eliminadas.Should().BeEmpty();
        _identidad.Cuentas.Should().ContainKey(AnderId);
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Contain("ya tiene empresas asignadas");
    }

    [Fact]
    public async Task Un_fallo_al_desactivar_se_dice_en_vez_de_quedarse_callado()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));
        _identidad.FalloAlActualizar = new InvalidOperationException("persona@ejemplo.test");
        var registro = new RegistroQueCapturaTodo<PaginaUsuarios>();

        var cut = Renderizar(actorId: MartaId, registro: registro);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        await ConfirmarDesactivacionAsync(cut);

        _toasts.Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be("No pudimos desactivar esta cuenta. Vuelve a intentarlo.");
        Fila(cut, "a.beitia@talveg.es").TextContent.Should().Contain("Activo",
            "la fila no cambia hasta que el servidor confirma");
        registro.DebeRegistrarDiagnostico("Fallo al cambiar la activación del usuario", nameof(InvalidOperationException),
            $"UsuarioId={AnderId}");
    }

    /// <summary>
    /// Distinto del caso anterior: aquí <c>UpdateAsync</c> no lanza, vuelve con
    /// <c>IdentityResult.Failed</c> —el <c>LockoutEnd</c> nunca llegó a
    /// escribirse—. El toast tiene que decir el motivo de Identity, no el
    /// texto genérico de "vuelve a intentarlo" que solo cabe para excepciones.
    /// </summary>
    [Fact]
    public async Task Un_IdentityResult_fallido_sin_excepcion_al_desactivar_se_dice_con_el_motivo()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae));
        _identidad.ResultadoDeActualizar = IdentityResult.Failed(new IdentityError { Description = "la cuenta está bloqueada por otra escritura" });

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        await ConfirmarDesactivacionAsync(cut);

        _toasts.Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Contain("la cuenta está bloqueada por otra escritura");
        Fila(cut, "a.beitia@talveg.es").TextContent.Should().Contain("Activo",
            "el IdentityResult falló: la fila no puede decir que se desactivó");
    }

    // ----------------------- Revisión de Codex sobre esta misma rama

    /// <summary>
    /// Contrato de terminología: en un texto de producto «Administrador» a
    /// secas no dice si es un rol, una persona o una organización. Este aviso
    /// habla del ROL, y así tiene que leerse.
    /// </summary>
    [Fact]
    public async Task El_aviso_del_permiso_sensible_dice_que_Administrador_es_un_rol()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.Administrador));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        var aviso = cut.Find(".bloque-permiso-sensible .texto-permiso-sensible").TextContent;
        aviso.Should().Contain("con el rol Administrador",
            "el permiso lo concede quien tiene ese rol, y el texto tiene que decirlo");
        aviso.Should().NotContain("solo otro Administrador puede");
    }

    /// <summary>Lo mismo en la ayuda del coordinador: quienes ven la cartera se nombran por su rol.</summary>
    [Fact]
    public async Task La_ayuda_del_coordinador_nombra_los_roles_que_ven_la_cartera()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        var ayuda = cut.FindAll(".texto-ayuda-campo").Select(p => p.TextContent).ToList();
        ayuda.Should().Contain(t => t.Contains("los roles Administrador y Dirección CAE"),
            "quien ve la cartera se nombra por su rol, no por una palabra suelta");
        ayuda.Should().NotContain(t => t.Contains("solo Administrador y Dirección CAE ven"));
    }

    // -------------------------------------- atajos de lista (I-13)

    private static Task Atajo(IRenderedComponent<UsuariosControlados> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static List<string> CorreosEnfocados(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("tbody tr.fila-enfocada")
            .Select(f => f.QuerySelectorAll("td")[0].TextContent.Trim())
            .ToList();

    private void SembrarTres() => Sembrar(
        (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
        (Cuenta(JonId, "j.ibarra@talveg.es", "Jon Ibarra"), RolesIdentidad.DireccionCae),
        (Cuenta(IkerId, "i.mendieta@talveg.es", "Iker Mendieta"), RolesIdentidad.GestorCae));

    /// <summary>
    /// I-13: el grupo de Administración nunca tuvo recorrido por teclado —hueco
    /// preexistente, no regresión de Gen2—. "j"/"k" recorren la página visible
    /// sin abrir nada.
    /// </summary>
    [Fact]
    public async Task j_y_k_recorren_las_filas_sin_abrir_el_cajon()
    {
        SembrarTres();
        var cut = Renderizar();

        CorreosEnfocados(cut).Should().BeEmpty();

        await Atajo(cut, "j");
        CorreosEnfocados(cut).Should().ContainSingle().Which.Should().Contain("marta.r@talveg.es");

        await Atajo(cut, "j");
        CorreosEnfocados(cut).Should().ContainSingle().Which.Should().Contain("j.ibarra@talveg.es");

        await Atajo(cut, "k");
        CorreosEnfocados(cut).Should().ContainSingle().Which.Should().Contain("marta.r@talveg.es");

        cut.FindAll(".drawer-panel").Should().BeEmpty("recorrer no abre la edición");
    }

    [Fact]
    public async Task j_y_k_no_se_salen_de_la_lista_de_usuarios()
    {
        SembrarTres();
        var cut = Renderizar();

        await Atajo(cut, "k");
        CorreosEnfocados(cut).Should().ContainSingle().Which.Should().Contain("marta.r@talveg.es");

        for (var i = 0; i < 5; i++) await Atajo(cut, "j");
        CorreosEnfocados(cut).Should().ContainSingle().Which.Should().Contain("i.mendieta@talveg.es");
    }

    /// <summary>"Enter" abre la edición del usuario ENFOCADO, no la del primero de la lista.</summary>
    [Fact]
    public async Task Enter_abre_la_edicion_del_usuario_enfocado()
    {
        SembrarTres();
        var cut = Renderizar();

        await Atajo(cut, "j");
        await Atajo(cut, "j");
        await Atajo(cut, "Enter");

        cut.WaitForAssertion(() => cut.Find(".drawer-panel").TextContent.Should().Contain("Editar usuario"));
        CampoPorEtiqueta(cut, "Correo").GetAttribute("value").Should().Be("j.ibarra@talveg.es",
            "el cajón edita al usuario enfocado, no al primero de la lista");
    }

    [Fact]
    public async Task Enter_sin_fila_enfocada_no_abre_nada_en_usuarios()
    {
        SembrarTres();
        var cut = Renderizar();

        await Atajo(cut, "Enter");

        cut.FindAll(".drawer-panel").Should().BeEmpty();
    }

    /// <summary>
    /// "x" no marca nada: la pantalla no tiene selección múltiple. Lo que se
    /// exige es que tampoco mueva el foco ni abra el cajón.
    /// </summary>
    [Fact]
    public async Task x_no_tiene_efecto_en_usuarios()
    {
        SembrarTres();
        var cut = Renderizar();
        await Atajo(cut, "j");

        await Atajo(cut, "x");

        CorreosEnfocados(cut).Should().ContainSingle().Which.Should().Contain("marta.r@talveg.es");
        cut.FindAll("tbody input[type=checkbox]").Should().BeEmpty();
        cut.FindAll(".drawer-panel").Should().BeEmpty();
    }

    /// <summary>
    /// Filtrar descarta el foco: si se conservara, quitar el filtro devolvería
    /// el foco a una fila que el usuario ya no tenía delante.
    /// </summary>
    [Fact]
    public async Task Filtrar_descarta_el_foco_y_quitar_el_filtro_no_lo_devuelve()
    {
        SembrarTres();
        var cut = Renderizar();
        await Atajo(cut, "j");
        await Atajo(cut, "j");
        CorreosEnfocados(cut).Should().ContainSingle().Which.Should().Contain("j.ibarra@talveg.es");

        var buscador = cut.Find("[data-filtro-pantalla]");
        await buscador.InputAsync(new ChangeEventArgs { Value = "iker" });
        CorreosEnfocados(cut).Should().BeEmpty();

        await buscador.InputAsync(new ChangeEventArgs { Value = string.Empty });

        Filas(cut).Should().HaveCount(3);
        CorreosEnfocados(cut).Should().BeEmpty("el foco se descartó al filtrar, no se guardó");
    }

    // ------------------------------------------- FS-25: desactivar con confirmación

    /// <summary>
    /// FS-25 (auditoría UX de flujos sin salida, 2026-09-24): desactivar actuaba al primer
    /// clic. Ahora abre un diálogo y, hasta confirmar, la cuenta sigue activa.
    /// </summary>
    [Fact]
    public async Task Desactivar_pide_confirmacion_y_volver_no_toca_la_cuenta()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.GestorCae));

        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        cut.Find("[role=dialog]").TextContent.Should().Contain("¿Desactivar a Ander Beitia?");
        _identidad.Actualizadas.Should().BeEmpty("abrir el diálogo no desactiva");

        await cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Volver").ClickAsync(new());

        _identidad.Actualizadas.Should().BeEmpty();
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull();
    }

    // ---- La baja de un Gestor CAE con cartera: decisión explícita (decisión de Chris del 2026-11-14, PR A #2316) ----

    private static IElement BotonDesactivar(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Desactivar");

    private static IReadOnlyList<(string Valor, string Texto)> OpcionesDeDestino(IRenderedComponent<UsuariosControlados> cut) =>
        cut.FindAll("[role=dialog] select option").Select(o => (o.GetAttribute("value") ?? string.Empty, o.TextContent.Trim())).ToList();

    private static Task ElegirDestinoAsync(IRenderedComponent<UsuariosControlados> cut, string valor) =>
        cut.Find("[role=dialog] select").ChangeAsync(new ChangeEventArgs { Value = valor });

    private void DarCarteraDeNorteAAnder()
    {
        _catalogo.EnCartera.Add(new TenantEnCarteraDeGestor(BeneficiarioNorte, "Talleres Norte"));
        SembrarCarteraViva(OperacionNorte, BeneficiarioNorte, "Talleres Norte", AnderId, RolesIdentidad.GestorCae, principal: false);
    }

    /// <summary>
    /// Marta (Administradora) con dos Gestores CAE activos, Ander e Iker. Ander lleva Talleres Norte entero si
    /// <paramref name="conCartera"/>; <paramref name="carteraInterna"/> le da además la Asignación de Cartera interna del Tenant.
    /// </summary>
    private void SembrarGestoresParaLaBaja(bool conCartera = true, bool carteraInterna = false)
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.GestorCae),
            (Cuenta(IkerId, "i.larra@talveg.es", "Iker Larrañaga"), RolesIdentidad.GestorCae));
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte", OperacionNorte);
        if (carteraInterna)
            _fuente.Carteras = _ => new Dictionary<Guid, CarteraDeUsuario> { [AnderId] = new(true, []) };
        if (conCartera)
            DarCarteraDeNorteAAnder();
    }

    /// <summary>
    /// Lo que el diálogo de desactivar ya tenía antes de la reasignación (título, pie y estado por rol), fijado con
    /// el diálogo de un Administrador (sin cartera de Gestor CAE): sin pregunta ni campo, «Volver» a la izquierda y «Desactivar»
    /// destructivo y habilitado, y «Volver» cierra sin preguntar ni tocar la cuenta.
    /// </summary>
    [Fact]
    public async Task El_dialogo_de_desactivar_a_quien_no_es_Gestor_CAE_conserva_titulo_pie_y_no_pregunta_nada()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(JonId, "jon.a@talveg.es", "Jon Aguirre"), RolesIdentidad.Administrador),
            (Cuenta(IkerId, "i.larra@talveg.es", "Iker Larrañaga"), RolesIdentidad.CoordinadorCae));
        var cut = Renderizar(actorId: MartaId);

        await PulsarEnMenuAsync(cut, "i.larra@talveg.es", "Desactivar");

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("¿Desactivar a Iker Larrañaga?")
            .And.Contain("Perderá el acceso en cuanto confirmes")
            .And.NotContain("Asignación de Cartera", "solo un Gestor CAE tiene cartera de la que hablar");
        dialogo.QuerySelectorAll("select").Should().BeEmpty("sin cartera no hay a quién reasignar");
        cut.FindAll("[role=dialog] .modal-pie button").Select(b => b.TextContent.Trim()).Should().Equal("Volver", "Desactivar");
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeFalse("sin decisión que tomar, «Desactivar» está listo");
        BotonDesactivar(cut).ClassList.Should().Contain("boton-destructivo");

        await cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Volver").ClickAsync(new());

        cut.FindAll("[role=dialog]").Should().BeEmpty("«Volver» cierra sin preguntar «¿Descartar cambios?»: no hay nada que perder");
        _identidad.Actualizadas.Should().BeEmpty();
    }

    /// <summary>
    /// Una cuenta de Gestor CAE sin cartera de Tenants beneficiarios, con solo la Asignación de Cartera interna, conserva
    /// el aviso de que esa cartera sigue abierta (decisión del 2026-11-16, O-1) y se desactiva sin decisión.
    /// </summary>
    [Fact]
    public async Task Desactivar_a_un_Gestor_CAE_con_solo_la_cartera_interna_dice_que_se_conserva_y_no_pide_decision()
    {
        SembrarGestoresParaLaBaja(conCartera: false, carteraInterna: true);
        var cut = Renderizar(actorId: MartaId);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("cartera interna").And.Contain("la sigue heredando su Coordinador CAE")
            .And.NotContain("la conserva su Coordinador CAE", "la regla del 2026-09-24 ya no describe la cartera de los Tenants beneficiarios")
            .And.NotContain("empresas");
        dialogo.QuerySelectorAll("select").Should().BeEmpty();
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeFalse();

        await ConfirmarDesactivacionAsync(cut);

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Should().ContainSingle()
            .Which.Should().Be(new CambiarActivacionUsuarioCommand(AnderId, false));
        _identidad.Cuentas[AnderId].LockoutEnd.Should().Be(DateTimeOffset.MaxValue);
        _aviso.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_cartera_de_Tenants_beneficiarios_el_dialogo_obliga_a_decidir_y_Desactivar_queda_deshabilitado_con_su_motivo()
    {
        SembrarGestoresParaLaBaja();
        var cut = Renderizar(actorId: MartaId);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("¿Desactivar a Ander Beitia?")
            .And.Contain("Es el Gestor CAE de estas organizaciones: Talleres Norte")
            .And.NotContain("empresas");
        OpcionesDeDestino(cut).Should().Equal(
            ("", "Elige una opción"),
            ("nadie", "A nadie por ahora"),
            (IkerId.ToString(), "Iker Larrañaga (i.larra@talveg.es)"));
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("sin decisión no se puede desactivar");
        BotonDesactivar(cut).GetAttribute("title").Should().Be(
            "Elige a quién pasan sus organizaciones, o «A nadie por ahora», para poder desactivar la cuenta.");

        // Aunque el clic llegara (el botón deshabilitado no es una garantía), no se envía nada.
        await BotonDesactivar(cut).ClickAsync(new());

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Should().BeEmpty();
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull();
    }

    [Fact]
    public async Task Elegir_de_nuevo_la_opcion_sin_elegir_vuelve_a_deshabilitar_Desactivar()
    {
        SembrarGestoresParaLaBaja();
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        await ElegirDestinoAsync(cut, IkerId.ToString());
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeFalse();
        await ElegirDestinoAsync(cut, string.Empty);

        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue();
        BotonDesactivar(cut).GetAttribute("title").Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Con_un_Gestor_CAE_de_destino_envia_GestorCaeDestinoId_y_pasa_la_cartera_sin_avisar()
    {
        SembrarGestoresParaLaBaja();
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        await ElegirDestinoAsync(cut, IkerId.ToString());
        await ConfirmarDesactivacionAsync(cut);

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Should().ContainSingle()
            .Which.Should().Be(new CambiarActivacionUsuarioCommand(AnderId, Activar: false, GestorCaeDestinoId: IkerId, SinDestinoConfirmado: false));
        _identidad.Cuentas[AnderId].LockoutEnd.Should().Be(DateTimeOffset.MaxValue);
        _catalogo.Retiradas.Should().Equal(BeneficiarioNorte);
        _catalogo.Incorporadas.Should().Equal((BeneficiarioNorte, IkerId));
        _aviso.Avisos.Should().BeEmpty("Talleres Norte sigue con un Gestor CAE: la cartera nueva de Iker");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Usuario desactivado.");
    }

    [Fact]
    public async Task Con_A_nadie_por_ahora_envia_SinDestinoConfirmado_y_avisa_de_los_Tenants_sin_Gestor_CAE()
    {
        SembrarGestoresParaLaBaja();
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        await ElegirDestinoAsync(cut, "nadie");
        cut.Find("[role=dialog]").TextContent.Should().Contain("se quedarán sin Gestor CAE").And.Contain("no da de baja a ninguna de ellas");
        await ConfirmarDesactivacionAsync(cut);

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Should().ContainSingle()
            .Which.Should().Be(new CambiarActivacionUsuarioCommand(AnderId, Activar: false, GestorCaeDestinoId: null, SinDestinoConfirmado: true));
        _identidad.Cuentas[AnderId].LockoutEnd.Should().Be(DateTimeOffset.MaxValue);
        _catalogo.Retiradas.Should().Equal(BeneficiarioNorte);
        _catalogo.Incorporadas.Should().BeEmpty("«A nadie por ahora» no abre ninguna cartera nueva");
        var aviso = _aviso.Avisos.Should().ContainSingle().Subject;
        aviso.Desactivado.Should().Be("Ander Beitia");
        aviso.SinGestorCae.Should().Equal(BeneficiarioNorte);
    }

    /// <summary>
    /// Punto 3 del encargo: el diálogo se abrió sin cartera, así que no mandó decisión; mientras tanto apareció una cartera.
    /// El Command no desactiva nada, el diálogo sigue abierto con el error, relee la cartera y pide decidir. Con la decisión
    /// tomada, el mismo diálogo desactiva.
    /// </summary>
    [Fact]
    public async Task Si_aparece_una_cartera_con_el_dialogo_abierto_sin_ella_se_pide_decidir_y_no_se_desactiva()
    {
        SembrarGestoresParaLaBaja(conCartera: false);
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        cut.Find("[role=dialog]").QuerySelectorAll("select").Should().BeEmpty("se abrió sin cartera");

        DarCarteraDeNorteAAnder();
        await ConfirmarDesactivacionAsync(cut);

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Should().ContainSingle()
            .Which.Should().Be(new CambiarActivacionUsuarioCommand(AnderId, Activar: false), "no se preguntó, no hay decisión que enviar");
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull("el Command falló y su transacción lo deshizo");
        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("¿Desactivar a Ander Beitia?")
            .And.Contain("Tiene organizaciones en su cartera que no estaban cuando abriste este diálogo")
            .And.Contain("Es el Gestor CAE de estas organizaciones: Talleres Norte");
        OpcionesDeDestino(cut).Select(o => o.Valor).Should().Equal("", "nadie", IkerId.ToString());
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("ahora sí hay que decidir");
        _toasts.Mensajes.Should().BeEmpty("el error se dice en el diálogo, no en un toast que se va");
        _catalogo.Retiradas.Should().BeEmpty();

        await ElegirDestinoAsync(cut, IkerId.ToString());
        cut.Find("[role=dialog]").TextContent.Should().NotContain("no estaban cuando abriste", "elegir resuelve el aviso");
        await ConfirmarDesactivacionAsync(cut);

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Last()
            .Should().Be(new CambiarActivacionUsuarioCommand(AnderId, Activar: false, GestorCaeDestinoId: IkerId));
        _identidad.Cuentas[AnderId].LockoutEnd.Should().Be(DateTimeOffset.MaxValue);
        _catalogo.Incorporadas.Should().Equal((BeneficiarioNorte, IkerId));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    /// <summary>
    /// El destino elegido se desactivó (otra Administradora) entre abrir el diálogo y confirmar. El Command lo rechaza con
    /// «elige otro»: el diálogo sigue abierto con ese motivo, sin toast, sin la elección y sin ofrecer ya a esa cuenta; la
    /// cuenta de Ander no se desactiva. Con «A nadie por ahora» sigue pudiendo confirmar.
    /// </summary>
    [Fact]
    public async Task Si_el_destino_elegido_ya_no_vale_el_dialogo_sigue_abierto_dice_por_que_y_pide_elegir_otro()
    {
        SembrarGestoresParaLaBaja();
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        await ElegirDestinoAsync(cut, IkerId.ToString());

        _identidad.Cuentas[IkerId].LockoutEnd = DateTimeOffset.MaxValue;
        await ConfirmarDesactivacionAsync(cut);

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("¿Desactivar a Ander Beitia?").And.Contain("Ese Gestor CAE tiene la cuenta desactivada: elige otro.");
        _toasts.Mensajes.Should().BeEmpty("el motivo se dice en el diálogo, que es donde se elige otro");
        OpcionesDeDestino(cut).Select(o => o.Valor).Should().Equal("", "nadie");
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("hay que elegir de nuevo");
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull("el Command falló y su transacción lo deshizo");
        _catalogo.Retiradas.Should().BeEmpty();

        await ElegirDestinoAsync(cut, "nadie");
        await ConfirmarDesactivacionAsync(cut);

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Last()
            .Should().Be(new CambiarActivacionUsuarioCommand(AnderId, Activar: false, SinDestinoConfirmado: true));
        _identidad.Cuentas[AnderId].LockoutEnd.Should().Be(DateTimeOffset.MaxValue);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    /// <summary>
    /// Abrir el diálogo de nuevo no arrastra el error ni la elección del anterior. Primero, un rechazo del destino deja
    /// un error en el diálogo; se cierra con la X y, al reabrir, el error no está y hay que decidir. Después, una elección
    /// descartada con «Volver» tampoco sobrevive a la reapertura.
    /// </summary>
    [Fact]
    public async Task Abrir_el_dialogo_de_nuevo_no_arrastra_la_eleccion_ni_el_error_anteriores()
    {
        SembrarGestoresParaLaBaja();
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        await ElegirDestinoAsync(cut, IkerId.ToString());
        _identidad.Cuentas[IkerId].LockoutEnd = DateTimeOffset.MaxValue;
        await ConfirmarDesactivacionAsync(cut);
        cut.Find("[role=dialog]").TextContent.Should().Contain("Ese Gestor CAE tiene la cuenta desactivada: elige otro.",
            "el test necesita que el error previo esté a la vista");

        await SalirDelDialogoDeDesactivarAsync(cut, "X");
        cut.FindAll("[role=dialog]").Should().BeEmpty("sin elección no hay nada que perder: la X cierra sin preguntar");
        _identidad.Cuentas[IkerId].LockoutEnd = null;
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        cut.Find("[role=dialog]").TextContent.Should().NotContain("elige otro", "el error de la apertura anterior no se arrastra");
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("hay que decidir de nuevo");
        BotonDesactivar(cut).GetAttribute("title").Should().Contain("Elige a quién pasan");

        await ElegirDestinoAsync(cut, "nadie");
        await SalirDelDialogoDeDesactivarAsync(cut, "Volver");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new());

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("la elección anterior se descartó: otra vez hay que decidir");
    }

    /// <summary>
    /// La fila de la lista pudo quedarse vieja: cuando se abrió el diálogo la cuenta no era Gestor CAE (sin pregunta), y
    /// al confirmar el Command, que lee el rol bajo el candado, ve un Gestor CAE con cartera y pide decisión. La relectura
    /// no se fía del rol de la fila: ofrece destinos y obliga a decidir en vez de decir que no puede leer la cartera.
    /// </summary>
    [Fact]
    public async Task Si_la_fila_obsoleta_pasa_a_ser_Gestor_CAE_el_rechazo_relee_su_cartera_y_pide_decidir()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.CoordinadorCae),
            (Cuenta(IkerId, "i.larra@talveg.es", "Iker Larrañaga"), RolesIdentidad.GestorCae));
        _catalogo.Registrar(BeneficiarioNorte, "Talleres Norte", OperacionNorte);
        DarCarteraDeNorteAAnder();
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        cut.Find("[role=dialog]").QuerySelectorAll("select").Should().BeEmpty("la fila dice que no es Gestor CAE");

        _identidad.RolesPorCuenta[AnderId] = [RolesIdentidad.GestorCae];
        await ConfirmarDesactivacionAsync(cut);

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("Tiene organizaciones en su cartera que no estaban cuando abriste este diálogo")
            .And.Contain("Es el Gestor CAE de estas organizaciones: Talleres Norte")
            .And.NotContain("No pudimos mostrar su cartera");
        OpcionesDeDestino(cut).Select(o => o.Valor).Should().Equal("", "nadie", IkerId.ToString());
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("hay que decidir");
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull();
    }

    /// <summary>
    /// El destino elegido aún no ha activado su cuenta: el Command lo rechaza con su motivo, el diálogo sigue abierto y
    /// esa cuenta deja de ofrecerse (igual que una desactivada).
    /// </summary>
    [Fact]
    public async Task Si_el_destino_elegido_aun_no_ha_activado_su_cuenta_el_dialogo_lo_dice_y_deja_de_ofrecerlo()
    {
        SembrarGestoresParaLaBaja();
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        await ElegirDestinoAsync(cut, IkerId.ToString());

        _identidad.Cuentas[IkerId].PasswordHash = null;
        await ConfirmarDesactivacionAsync(cut);

        cut.Find("[role=dialog]").TextContent.Should().Contain("Ese Gestor CAE aún no ha activado su cuenta: elige otro.");
        OpcionesDeDestino(cut).Select(o => o.Valor).Should().Equal("", "nadie");
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("hay que elegir de nuevo");
        _toasts.Mensajes.Should().BeEmpty();
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull();
    }

    /// <summary>Si la lectura de la cartera falla al abrir, no se abre el diálogo y un aviso dice que se vuelva a intentar.</summary>
    [Fact]
    public async Task Si_falla_la_lectura_de_la_cartera_al_abrir_no_se_abre_el_dialogo_y_se_avisa()
    {
        SembrarGestoresParaLaBaja();
        var registro = new RegistroQueCapturaTodo<PaginaUsuarios>();
        var cut = Renderizar(actorId: MartaId, registro: registro);
        var despacharReal = _mediador.Despachar!;
        _mediador.Despachar = (peticion, ct) => peticion is ObtenerCarteraDeGestorCaeQuery
            ? throw new InvalidOperationException("persona@ejemplo.test")
            : despacharReal(peticion, ct);

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");

        cut.FindAll("[role=dialog]").Should().BeEmpty("sin saber su cartera no se ofrece una baja a ciegas");
        var aviso = _toasts.Mensajes.Should().ContainSingle().Subject;
        aviso.Mensaje.Should().Be("No pudimos preparar la baja de esta cuenta. Vuelve a intentarlo.");
        registro.DebeRegistrarDiagnostico("Fallo al leer la cartera de", nameof(InvalidOperationException), $"UsuarioId={AnderId}");
        aviso.Tono.Should().Be(TonoToast.Error);
        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Should().BeEmpty();
    }

    /// <summary>
    /// Dos aperturas seguidas: la lectura de la primera cuenta tarda y llega cuando ya está abierto el diálogo de la segunda.
    /// Esa lectura tardía no pisa a la actual (ni el título ni la cartera).
    /// </summary>
    [Fact]
    public async Task Una_lectura_de_cartera_que_llega_tarde_de_otra_cuenta_no_pisa_el_dialogo_abierto()
    {
        SembrarGestoresParaLaBaja(conCartera: false);
        var cut = Renderizar(actorId: MartaId);
        var despacharReal = _mediador.Despachar!;
        var soltarALander = new TaskCompletionSource();
        _mediador.Despachar = async (peticion, ct) =>
        {
            if (peticion is ObtenerCarteraDeGestorCaeQuery { GestorUsuarioId: var id } && id == AnderId)
                await soltarALander.Task;
            return await despacharReal(peticion, ct);
        };

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        var tardia = Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Single(b => b.TextContent.Trim() == "Desactivar").ClickAsync(new());
        cut.FindAll("[role=dialog]").Should().BeEmpty("la lectura de Ander sigue en vuelo");

        await PulsarEnMenuAsync(cut, "i.larra@talveg.es", "Desactivar");
        cut.Find("[role=dialog]").TextContent.Should().Contain("¿Desactivar a Iker Larrañaga?");

        soltarALander.SetResult();
        await tardia;

        var dialogo = cut.Find("[role=dialog]");
        // El catálogo falso no distingue la cartera por cuenta: lo que delata una lectura tardía que pisa es el título.
        dialogo.TextContent.Should().Contain("¿Desactivar a Iker Larrañaga?")
            .And.NotContain("¿Desactivar a Ander", "la lectura vieja no puede abrir el diálogo de otra cuenta");
    }

    /// <summary>
    /// Si tras el rechazo la relectura de la cartera también falla, «Desactivar» solo podría fallar: queda deshabilitado
    /// con su motivo (no un botón que cierra el diálogo con el error) y el destino rechazado no se sigue ofreciendo.
    /// </summary>
    [Fact]
    public async Task Si_la_relectura_tras_el_rechazo_falla_Desactivar_queda_deshabilitado_con_su_motivo_y_sin_el_destino_rechazado()
    {
        SembrarGestoresParaLaBaja();
        var registro = new RegistroQueCapturaTodo<PaginaUsuarios>();
        var cut = Renderizar(actorId: MartaId, registro: registro);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        await ElegirDestinoAsync(cut, IkerId.ToString());
        var despacharReal = _mediador.Despachar!;
        _mediador.Despachar = (peticion, ct) => peticion is ObtenerCarteraDeGestorCaeQuery
            ? throw new InvalidOperationException("persona@ejemplo.test")
            : despacharReal(peticion, ct);

        _identidad.Cuentas[IkerId].LockoutEnd = DateTimeOffset.MaxValue;
        await ConfirmarDesactivacionAsync(cut);

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("No pudimos mostrar su cartera");
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue("no se sabe qué decisión pedir: solo podría fallar");
        BotonDesactivar(cut).GetAttribute("title").Should().Contain("No pudimos mostrar su cartera");
        OpcionesDeDestino(cut).Select(o => o.Valor).Should().Equal("", "nadie");
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull();
        _toasts.Mensajes.Should().BeEmpty();
        registro.DebeRegistrarDiagnostico("Fallo al releer la cartera de", nameof(InvalidOperationException), $"UsuarioId={AnderId}");
    }

    /// <summary>
    /// Tras «necesita decisión» la relectura vuelve vacía (el Command ve una cartera que la lectura no enseña): sin saber
    /// qué decisión pedir, «Desactivar» queda deshabilitado con su motivo en vez de poder pulsarse para fallar otra vez.
    /// </summary>
    [Fact]
    public async Task Si_la_relectura_tras_pedir_decision_vuelve_vacia_Desactivar_queda_deshabilitado_con_su_motivo()
    {
        SembrarGestoresParaLaBaja(conCartera: false);
        var cut = Renderizar(actorId: MartaId);
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desactivar");
        var despacharReal = _mediador.Despachar!;
        _mediador.Despachar = (peticion, ct) => peticion is ObtenerCarteraDeGestorCaeQuery
            ? Task.FromResult<object?>(Array.Empty<EmpresaDeCarteraDeGestor>())
            : despacharReal(peticion, ct);

        DarCarteraDeNorteAAnder();
        await ConfirmarDesactivacionAsync(cut);

        cut.Find("[role=dialog]").TextContent.Should().Contain("No pudimos mostrar su cartera");
        BotonDesactivar(cut).HasAttribute("disabled").Should().BeTrue();
        BotonDesactivar(cut).GetAttribute("title").Should().Contain("No pudimos mostrar su cartera");
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull();
        _toasts.Mensajes.Should().BeEmpty();
    }
    /// <summary>
    /// Bug del 21-10 con la siembra del piloto Outbound: desde el Operador CAE externo, la columna
    /// «Ámbito efectivo» decía «Sin cartera» de una Gestora CAE cuyo Mi trabajo mostraba
    /// «Mi cartera · 5 empresas», porque solo miraba las carteras del Tenant activo. El Gestor CAE
    /// cuenta las de su Asignación de Cartera; el Coordinador CAE, las que su organización opera
    /// enteras, donde entra sin cartera (decisión Chris 2026-10-20), como su selector y su Mi trabajo.
    /// </summary>
    [Fact]
    public void El_ambito_efectivo_cuenta_las_Empresas_gestionadas_del_Gestor_CAE_y_de_su_Coordinador()
    {
        var iker = Cuenta(IkerId, "i.larra@talveg.es", "Iker Larrañaga");
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.CoordinadorUsuarioId = IkerId;
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.GestorCae),
            (iker, RolesIdentidad.CoordinadorCae));
        var montajes = new EmpresaGestionada(Guid.NewGuid(), "Montajes Ejemplo S.L.", Parcial: false);
        var obras = new EmpresaGestionada(Guid.NewGuid(), "Obras Ejemplo S.A.", Parcial: false);
        var reformas = new EmpresaGestionada(Guid.NewGuid(), "Reformas Ejemplo S.L.", Parcial: true);
        _fuente.EmpresasGestionadas = () => new EmpresasGestionadasDeLaOrganizacion(
            [montajes, obras],
            new Dictionary<Guid, IReadOnlyList<EmpresaGestionada>> { [AnderId] = [obras, montajes, reformas, obras] });

        var cut = Renderizar(actorId: MartaId);

        var deAnder = Fila(cut, "a.beitia@talveg.es").QuerySelector("td[title]")!;
        deAnder.TextContent.Trim().Should().Be("3 Empresas gestionadas", "una Empresa gestionada repetida cuenta una vez");
        deAnder.GetAttribute("title").Should().Contain(
            "Montajes Ejemplo S.L., Obras Ejemplo S.A., Reformas Ejemplo S.L. (solo un Cliente)");

        var deIker = Fila(cut, "i.larra@talveg.es").QuerySelector("td[title]")!;
        deIker.TextContent.Trim().Should().Be("2 Empresas gestionadas",
            "un Coordinador CAE entra en las que su organización opera enteras, no en la operación acotada de su Gestor");
        deIker.GetAttribute("title").Should().Contain("entra, sin tenerlas asignadas,");
    }

    /// <summary>
    /// Con cartera en el Tenant activo y Empresas gestionadas a la vez, la columna dice las dos cosas; y un
    /// Coordinador CAE sin equipo ni cartera, pero con Empresas gestionadas por su organización, no es
    /// «Sin gestores asignados».
    /// </summary>
    [Fact]
    public void El_ambito_efectivo_junta_la_cartera_propia_y_las_Empresas_gestionadas()
    {
        var iker = Cuenta(IkerId, "i.larra@talveg.es", "Iker Larrañaga");
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.GestorCae),
            (iker, RolesIdentidad.CoordinadorCae));
        var montajes = new EmpresaGestionada(Guid.NewGuid(), "Montajes Ejemplo S.L.", Parcial: false);
        _fuente.Carteras = _ => new Dictionary<Guid, CarteraDeUsuario> { [AnderId] = new(true, []) };
        // Montajes llega dos veces: por una operación acotada a un Cliente y por otra entera. Gana la entera.
        _fuente.EmpresasGestionadas = () => new EmpresasGestionadasDeLaOrganizacion(
            [montajes], new Dictionary<Guid, IReadOnlyList<EmpresaGestionada>>
            {
                [AnderId] = [montajes with { Parcial = true }, montajes],
            });

        var cut = Renderizar(actorId: MartaId);

        var deAnder = Fila(cut, "a.beitia@talveg.es").QuerySelector("td[title]")!;
        deAnder.TextContent.Trim().Should().Be("Toda la operación · 1 Empresa gestionada");
        deAnder.GetAttribute("title").Should().Contain("Montajes Ejemplo S.L.")
            .And.NotContain("solo un Cliente", "basta una operación entera para que la Empresa gestionada no sea parcial");

        var deIker = Fila(cut, "i.larra@talveg.es").QuerySelector("td[title]")!;
        deIker.TextContent.Trim().Should().Be("1 Empresa gestionada");
        deIker.GetAttribute("title").Should().StartWith("Entra, sin tenerlas asignadas,")
            .And.NotContain("0 Gestores CAE", "sin equipo ni cartera propia, la explicación no habla de un equipo vacío");
    }
}
