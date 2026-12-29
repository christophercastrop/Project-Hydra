using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Usuarios.Commands.AsignarRolACuenta;
using CaeManager.Application.Usuarios.Queries.ObtenerRolesNoAsignables;
using CaeManager.Domain.Common;
using MediatR;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using GestionCuentasUsuarioIdentity = CaeManager.Infrastructure.Identity.GestionCuentasUsuarioIdentity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.GestionRoles.Pages;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ApplicationUser = CaeManager.Infrastructure.Identity.ApplicationUser;
using RolesIdentidad = CaeManager.Infrastructure.Identity.Roles;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantalla de Roles contra su mockup Gen 2 («Roles TALVEG.dc.html»).
///
/// <para>
/// <b>Qué observa.</b> El marcado que el rediseño cambió (cabecera integrable,
/// pestañas con estado accesible, tarjetas con su recuento, el bloque de los
/// otros planos de autoridad) y, sobre todo, el <b>efecto</b> de asignar un
/// rol: qué llega a <c>UserManager.AddToRoleAsync</c>, para qué cuenta, con
/// qué rol y cuándo — nunca antes de confirmar, nunca para una cuenta que no
/// es propia del tenant.
/// </para>
///
/// <para>
/// <b>Qué NO observa.</b> El acotado al tenant de los recuentos y de la lista
/// de pendientes, ni la diferencia entre cuenta propia y cuenta visible: eso
/// lo decide <see cref="DirectorioUsuariosTenant"/> contra PostgreSQL, y aquí
/// sus tres lecturas se sustituyen por <see cref="FuenteRolesFalsa"/> a través
/// de los métodos virtuales de la página. Tampoco la política
/// <c>[Authorize(Roles = Administrador)]</c> de la página, que bUnit no aplica.
/// </para>
/// </summary>
public class RolesGen2Tests : BunitContext
{
    /// <summary><see cref="Modal"/> importa su JavaScript de foco al abrirse.</summary>
    public RolesGen2Tests() => JSInterop.Mode = JSRuntimeMode.Loose;

    private static readonly Guid AitorId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid MirenId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly UsuarioPendienteDto Aitor =
        new(AitorId, "aitor.zabala@talveg.es", "Aitor Zabala", new DateTime(2026, 9, 4, 9, 12, 0), Guid.NewGuid());

    private static readonly UsuarioPendienteDto Miren =
        new(MirenId, "m.echeverria@talveg.es", "Miren Echeverría", new DateTime(2026, 9, 4, 16, 47, 0), Guid.NewGuid());

    private readonly FuenteRolesFalsa _fuente = new();
    private readonly ToastService _toasts = new();
    private readonly MediatorRolesFalso _mediador = new();

    /// <summary>
    /// Responde como Application a las dos consultas de roles reservados:
    /// vacío en el Tenant de origen; en un Context Workspace cruzado, la lista
    /// que fije el test, y el rechazo de cualquier rol de esa lista.
    /// </summary>
    private sealed class MediatorRolesFalso : IMediator
    {
        public IReadOnlyList<string> RolesNoAsignables { get; set; } = [];

        /// <summary>
        /// <see cref="AsignarRolACuentaCommand"/> no se simula: va a su handler real
        /// (lo monta <see cref="Renderizar"/>).
        /// </summary>
        public Func<AsignarRolACuentaCommand, Task<Result<CuentaConRolAsignado>>>? Asignar { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is AsignarRolACuentaCommand asignar && Asignar is not null)
                return (TResponse)(object)await Asignar(asignar);

            object respuesta = request switch
            {
                ObtenerRolesNoAsignablesQuery => RolesNoAsignables,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
            };
            return (TResponse)respuesta;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
    private readonly CorreoFalso _correo = new();
    private readonly UserManagerFalso _usuarios = new();
    private readonly RegistroQueCapturaTodo<Roles> _registro = new();

    // ---------------------------------------------------------------- dobles

    /// <summary>
    /// Las tres lecturas del directorio, controladas por el test. Cada llamada
    /// lleva su número (1, 2, 3…) para poder responder distinto a la carga
    /// inicial, al reintento y a la recarga tras asignar.
    /// </summary>
    public sealed class FuenteRolesFalsa
    {
        public Func<int, Task<IReadOnlyDictionary<string, int>>> Recuento { get; set; } =
            _ => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());

        public Func<int, IReadOnlyList<UsuarioPendienteDto>> Pendientes { get; set; } = _ => [];

        public Func<Guid, bool> EsPropia { get; set; } = _ => true;

        public int LlamadasRecuento { get; set; }
        public int LlamadasPendientes { get; set; }
        public List<Guid> ConsultasDePropiedad { get; } = [];
    }

    /// <summary>La página real con su fuente de datos sustituida; el resto —marcado, reglas, envío— es el suyo.</summary>
    public sealed class RolesControlados : Roles
    {
        [Inject] private FuenteRolesFalsa Fuente { get; set; } = default!;

        protected override Task<IReadOnlyDictionary<string, int>> ContarCuentasPorRolAsync() =>
            Fuente.Recuento(++Fuente.LlamadasRecuento);

        protected override Task<IReadOnlyList<UsuarioPendienteDto>> ObtenerPendientesAsync() =>
            Task.FromResult(Fuente.Pendientes(++Fuente.LlamadasPendientes));

    }

    /// <summary>
    /// El adaptador de Identity real sobre el <see cref="UserManagerFalso"/> del
    /// arnés, con la propiedad de la cuenta decidida por la fuente del test.
    /// </summary>
    private sealed class GestionCuentasControlada(
        UserManager<ApplicationUser> userManager, DirectorioUsuariosTenant directorio, FuenteRolesFalsa fuente)
        : GestionCuentasUsuarioIdentity(userManager, new PuertaAccesoDatos(), directorio, ContextoSinProveedor())
    {
        // El contexto del arnés no tiene proveedor: no hay nada rastreado que soltar.
        protected override void DesengancharCuenta(Guid usuarioId) { }
        protected override Task<bool> TieneLoginExternoAsync(ApplicationUser usuario) => Task.FromResult(false);
        public override Task<bool> EsPropiaDelTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            fuente.ConsultasDePropiedad.Add(usuarioId);
            return Task.FromResult(fuente.EsPropia(usuarioId));
        }
    }

    /// <summary>
    /// Un Administrador. Opera en su Tenant de origen salvo que el test declare
    /// roles no asignables: entonces está en un Context Workspace ajeno.
    /// </summary>
    private sealed class AdministradorFalso(Func<bool> enWorkspaceAjeno) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.Parse("99999999-9999-9999-9999-999999999999"));
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(RolesIdentidad.Administrador);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() =>
            Task.FromResult<Guid?>(enWorkspaceAjeno() ? Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb") : ContextWorkspaceDelArnes.Id);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class ContextWorkspaceDelArnes : ITenantActual
    {
        public static readonly Guid? Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        public static ContextWorkspaceDelArnes Instancia { get; } = new();
        public Guid? TenantId => Id;
    }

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

    /// <summary>
    /// Registra lo que se le pide a Identity. <c>FindByIdAsync</c> resuelve
    /// cualquier cuenta sembrada, sea o no del tenant: si la página dejara de
    /// preguntar por la propiedad antes de buscarla, este doble no la salvaría.
    /// </summary>
    private sealed class UserManagerFalso() : UserManager<ApplicationUser>(
        new AlmacenUsuariosQueNadieDebeTocar(), null!, null!, null!, null!, null!, null!, null!, null!)
    {
        public Dictionary<Guid, ApplicationUser> Cuentas { get; } = [];
        public List<(Guid UsuarioId, string Rol)> Asignaciones { get; } = [];
        public List<Guid> Busquedas { get; } = [];
        public Exception? FalloAlAsignar { get; set; }

        public override Task<ApplicationUser?> FindByIdAsync(string userId)
        {
            var id = Guid.Parse(userId);
            Busquedas.Add(id);
            return Task.FromResult(Cuentas.GetValueOrDefault(id));
        }

        public override Task<IdentityResult> AddToRoleAsync(ApplicationUser user, string role)
        {
            if (FalloAlAsignar is not null) throw FalloAlAsignar;
            Asignaciones.Add((user.Id, role));
            return Task.FromResult(IdentityResult.Success);
        }

        // El adaptador lee la cuenta entera antes de asignar; ninguna de este arnés tiene rol ni es SSO.
        public override Task<IList<string>> GetRolesAsync(ApplicationUser user) => Task.FromResult<IList<string>>([]);

        public override Task<IList<UserLoginInfo>> GetLoginsAsync(ApplicationUser user) =>
            Task.FromResult<IList<UserLoginInfo>>([]);
    }

    private sealed class CorreoFalso : IEmailService
    {
        public List<string> Destinatarios { get; } = [];
        public Exception? Lanza { get; set; }
        public bool Falla { get; set; }

        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo, string? responderA = null, CancellationToken cancellationToken = default)
        {
            if (Lanza is not null) throw Lanza;
            if (Falla) return Task.FromResult(Result.Fallo(Error.Crear("Correo.EnvioFallido", "SMTP no disponible.")));
            Destinatarios.Add(destinatarioEmail);
            return Task.FromResult(Result.Exito());
        }
    }

    private sealed class TenantActualFalso : ITenantActual
    {
        public Guid? TenantId => null;
    }

    private sealed class TenantsQueryContextQueNadieDebeTocar : ITenantsQueryContext
    {
        private static Exception NoDeberia() =>
            new NotSupportedException("La página lee el directorio a través de sus métodos virtuales; nadie debería llegar aquí.");

        public IQueryable<Tenant> Tenants => throw NoDeberia();
        public IQueryable<DelegacionTenant> DelegacionesTenant => throw NoDeberia();
        public IQueryable<AsignacionOperadorDelegado> AsignacionesOperadorDelegado => throw NoDeberia();
        public IQueryable<RegistroActividadSoporte> RegistrosActividadSoporte => throw NoDeberia();
    }

    private sealed class AlmacenUsuariosQueNadieDebeTocar : IUserStore<ApplicationUser>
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
    /// La página inyecta el directorio aunque aquí no lo use (sus lecturas
    /// pasan por <see cref="FuenteRolesFalsa"/>). Se construye de verdad, sin
    /// proveedor de base de datos: si alguien lo consultara, lanzaría.
    /// </summary>
    private static CaeManagerDbContext ContextoSinProveedor() => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
        DataProtectionProvider.Create(nameof(RolesGen2Tests)),
        new TenantActualFalso());

    private static DirectorioUsuariosTenant CrearDirectorio()
    {
        var tenantActual = new TenantActualFalso();
        var identidad = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().Options,
            DataProtectionProvider.Create(nameof(RolesGen2Tests)),
            tenantActual);

        return new DirectorioUsuariosTenant(
            new UserManagerFalso(), new TenantsQueryContextQueNadieDebeTocar(), tenantActual,
            new PuertaAccesoDatos(), identidad, null!);
    }

    // ---------------------------------------------------------------- arnés

    private IRenderedComponent<RolesControlados> Renderizar(bool integrada = false)
    {
        Services.AddSingleton(_fuente);
        Services.AddSingleton(_toasts);
        Services.AddSingleton<IEmailService>(_correo);
        Services.AddSingleton<ILogger<Roles>>(_registro);
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<UserManager<ApplicationUser>>(_usuarios);
        Services.AddScoped<PuertaAccesoDatos>();
        Services.AddScoped(_ => CrearDirectorio());

        var cuentas = new GestionCuentasControlada(_usuarios, CrearDirectorio(), _fuente);
        var administrador = new AdministradorFalso(() => _mediador.RolesNoAsignables.Count > 0);
        _mediador.Asignar = c => new AsignarRolACuentaCommandHandler(cuentas, administrador, ContextWorkspaceDelArnes.Instancia, new TransaccionSinBaseDeDatos(), new AsignacionAutomaticaInerte(), new OtroAdministradorSiempre(), new SinBloqueoCartera())
            .Handle(c, CancellationToken.None);

        return Render<RolesControlados>(p => p.Add(c => c.IntegradaEnConfiguracion, integrada));
    }

    private void SembrarCuenta(UsuarioPendienteDto pendiente) =>
        _usuarios.Cuentas[pendiente.Id] = new ApplicationUser
        {
            Id = pendiente.Id,
            ConcurrencyStamp = pendiente.Version.ToString(),
            Email = pendiente.Email,
            NombreCompleto = pendiente.NombreCompleto
        };

    private static IElement Tarjeta(IRenderedComponent<RolesControlados> cut, string nombreRol) =>
        cut.FindAll(".tarjeta").Single(t => t.QuerySelector(".tarjeta-titulo")!.TextContent.Trim() == nombreRol);

    private static string Contador(IRenderedComponent<RolesControlados> cut, string nombreRol) =>
        Tarjeta(cut, nombreRol).QuerySelector(".contador-usuarios")!.TextContent.Trim();

    private static IElement Pestana(IRenderedComponent<RolesControlados> cut, string id) =>
        cut.Find($"#pestana-roles-{id}");

    /// <summary>
    /// Las referencias que la página capturó con <c>@ref</c> para sus dos
    /// pestañas, en el orden de la tira. bUnit 2.9 pinta el atributo
    /// <c>blazor:elementreference</c> vacío, así que el marcado no permite
    /// saber a qué botón apunta una llamada a <c>FocusAsync</c>: se lee el
    /// campo privado de la página, que es exactamente lo que ella enfoca.
    /// </summary>
    private static ElementReference[] ReferenciasPestanas(IRenderedComponent<RolesControlados> cut)
    {
        var campo = typeof(Roles).GetField("_referenciasPestanas",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        campo.Should().NotBeNull("si el campo cambia de nombre, esta prueba tiene que enterarse, no pasar en falso");
        return (ElementReference[])campo!.GetValue(cut.Instance)!;
    }

    private static IElement BotonAsignar(IRenderedComponent<RolesControlados> cut, string nombre) =>
        cut.Find($"button[aria-label='Asignar rol a {nombre}']");

    private static IElement BotonDelDialogo(IRenderedComponent<RolesControlados> cut, string texto) =>
        cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == texto);

    private async Task<IRenderedComponent<RolesControlados>> AbrirPendientesAsync()
    {
        var cut = Renderizar();
        await Pestana(cut, "pendientes").ClickAsync(new MouseEventArgs());
        return cut;
    }

    // ---------------------------------------------------------------- cabecera integrable

    [Fact]
    public void Con_ruta_propia_el_titulo_es_el_h1_de_la_pagina()
    {
        var cut = Renderizar(integrada: false);

        cut.Find("h1.titulo-pagina").TextContent.Trim().Should().Be("Roles");
        cut.FindAll(".contenedor-pagina").Should().HaveCount(1);
    }

    [Fact]
    public void Embebida_en_Configuracion_el_titulo_baja_a_h2_y_no_hay_segundo_h1()
    {
        var cut = Renderizar(integrada: true);

        cut.FindAll("h1").Should().BeEmpty("el hub de Configuración ya tiene su h1");
        cut.Find("h2.titulo-panel-configuracion").TextContent.Trim().Should().Be("Roles");
        cut.FindAll(".contenido-panel-configuracion").Should().HaveCount(1);
    }

    /// <summary>
    /// Con ruta propia el título de la página es el único h1→h2 de la
    /// pantalla: las tarjetas de rol se quedan en h2. Embebida en
    /// Configuración, el hub ya puso su propio h2 («Roles»), así que las
    /// tarjetas de rol tienen que bajar a h3 para no aplanar la jerarquía
    /// (hallado por Codex en la revisión del 2026-09-11). Cae si
    /// <c>NivelTitulo</c> se fija a 2 en <see cref="CaeManager.Web.Features.GestionRoles.Pages.Roles"/>.
    /// </summary>
    [Fact]
    public void Embebida_en_Configuracion_las_tarjetas_de_rol_bajan_a_h3()
    {
        _fuente.Recuento = _ => Task.FromResult<IReadOnlyDictionary<string, int>>(
            new Dictionary<string, int> { [RolesIdentidad.Administrador] = 1 });

        var cut = Renderizar(integrada: true);

        cut.Find("h2.titulo-panel-configuracion").TextContent.Trim().Should().Be("Roles");
        cut.FindAll(".tarjeta-titulo").Should().NotBeEmpty();
        cut.FindAll(".tarjeta-titulo").Select(t => t.TagName).Should().OnlyContain(tag => tag == "H3",
            "bajo el h2 «Roles» del hub, cada tarjeta de rol es una subsección: h3, no un segundo h2");
    }

    [Fact]
    public void Con_ruta_propia_las_tarjetas_de_rol_se_quedan_en_h2()
    {
        _fuente.Recuento = _ => Task.FromResult<IReadOnlyDictionary<string, int>>(
            new Dictionary<string, int> { [RolesIdentidad.Administrador] = 1 });

        var cut = Renderizar(integrada: false);

        cut.FindAll(".tarjeta-titulo").Should().NotBeEmpty();
        cut.FindAll(".tarjeta-titulo").Select(t => t.TagName).Should().OnlyContain(tag => tag == "H2",
            "sin el h2 de un hub por encima, la tarjeta de rol es la subsección directa del h1 de la página");
    }

    // ---------------------------------------------------------------- pestaña Roles

    [Fact]
    public void Cada_rol_muestra_su_recuento_y_el_que_no_tiene_cuentas_marca_cero()
    {
        _fuente.Recuento = _ => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>
        {
            [RolesIdentidad.Administrador] = 1,
            [RolesIdentidad.GestorCae] = 3
        });

        var cut = Renderizar();

        cut.FindAll(".tarjeta-titulo").Select(t => t.TextContent.Trim()).Should().Equal(
            "Administrador", "Dirección CAE", "Coordinador CAE", "Gestor CAE", "Consulta", "Usuario de Cliente", "Control de acceso");
        Contador(cut, "Gestor CAE").Should().Be("3 usuario(s)");
        Contador(cut, "Administrador").Should().Be("1 usuario(s)");
        Contador(cut, "Consulta").Should().Be("0 usuario(s)",
            "un rol sin cuentas en el tenant no desaparece: dice cero");
    }

    [Fact]
    public void El_bloque_de_otros_planos_manda_a_Usuarios_y_no_promete_donde_conceder_capacidades_de_plataforma()
    {
        var cut = Renderizar();

        var bloque = cut.Find(".otros-planos-autoridad");
        // Los saltos de línea del fuente llegan al TextContent: se comparan
        // frases, no maquetación.
        var texto = System.Text.RegularExpressions.Regex.Replace(bloque.TextContent, @"\s+", " ");
        texto.Should().Contain("rastro de acceso a documentos sensibles");
        texto.Should().Contain(
            "exige el rol Administrador más una concesión expresa, persona a persona, que hace un Administrador desde Usuarios");
        // Este texto no se compromete con la palabra «otro»: quien de verdad
        // impide la autogestión es EsAutogestionDelPermisoSensible en
        // Usuarios.razor.cs, no esta pantalla — pin de la redacción actual,
        // no una afirmación de que el control viva aquí.
        texto.Should().NotContain("otro Administrador");
        texto.Should().Contain("ni se conceden desde esta pantalla");

        bloque.QuerySelectorAll("a").Select(a => a.GetAttribute("href")).Should().Equal(
            ["/usuarios"],
            "no hay pantalla donde se concedan soporte de lectura, impersonación ni break-glass: enlazar una " +
            "sería prometerle a un Administrador del tenant una autoridad que no tiene");
    }

    // ---------------------------------------------------------------- carga, error y pestañas

    [Fact]
    public async Task Si_la_carga_falla_desaparecen_las_pestanas_y_reintentar_trae_los_datos()
    {
        _fuente.Recuento = llamada => llamada == 1
            ? throw new InvalidOperationException("PostgreSQL no responde")
            : Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int> { [RolesIdentidad.Consulta] = 2 });

        var cut = Renderizar();

        cut.Markup.Should().Contain("No pudimos cargar los roles");
        cut.FindAll("[role=tablist]").Should().BeEmpty("sin datos no hay nada que pestañear");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().NotContain("No pudimos cargar los roles");
        cut.FindAll("[role=tablist]").Should().HaveCount(1);
        Contador(cut, "Consulta").Should().Be("2 usuario(s)", "el reintento tiene que volver a pedir los datos, no solo repintar");
        _fuente.LlamadasRecuento.Should().Be(2);
    }

    [Fact]
    public async Task Las_pestanas_exponen_cual_esta_activa_y_el_recuento_nombra_a_los_pendientes()
    {
        _fuente.Pendientes = _ => [Aitor, Miren];

        var cut = Renderizar();

        Pestana(cut, "roles").GetAttribute("aria-selected").Should().Be("true");
        Pestana(cut, "pendientes").GetAttribute("aria-selected").Should().Be("false");

        var recuento = Pestana(cut, "pendientes").QuerySelector(".badge")!;
        recuento.TextContent.Trim().Should().Be("2");
        recuento.GetAttribute("aria-label").Should().Be("2 pendientes de asignar");
        // Las altas son instantes UTC (09:12Z y 16:47Z, en verano): se leen en hora peninsular.
        recuento.GetAttribute("title").Should().Be(
            "2 pendiente(s) de asignar: Aitor Zabala (04/09/2026 11:12); Miren Echeverría (04/09/2026 18:47)");

        await Pestana(cut, "pendientes").ClickAsync(new MouseEventArgs());

        Pestana(cut, "roles").GetAttribute("aria-selected").Should().Be("false");
        Pestana(cut, "pendientes").GetAttribute("aria-selected").Should().Be("true");
        cut.Find("[role=tabpanel]").GetAttribute("aria-labelledby").Should().Be("pestana-roles-pendientes");
        cut.FindAll("tbody tr").Should().HaveCount(2);
        cut.FindAll(".celda-rol label").Select(l => l.TextContent.Trim()).Should().Equal(
            "Rol a asignar a Aitor Zabala", "Rol a asignar a Miren Echeverría");
    }

    [Fact]
    public void Las_pestanas_forman_un_tablist_con_tabindex_movil_y_cada_una_controla_su_panel()
    {
        var cut = Renderizar();

        cut.Find("[role=tablist]").QuerySelectorAll("[role=tab]").Select(t => t.Id).Should().Equal(
            "pestana-roles-roles", "pestana-roles-pendientes");

        Pestana(cut, "roles").GetAttribute("tabindex").Should().Be("0");
        Pestana(cut, "pendientes").GetAttribute("tabindex").Should().Be("-1",
            "solo la pestaña activa está en el orden de tabulación; a las demás se llega con las flechas");
        Pestana(cut, "roles").GetAttribute("aria-controls").Should().Be("panel-roles-roles");
        Pestana(cut, "pendientes").GetAttribute("aria-controls").Should().Be("panel-roles-pendientes");

        var panel = cut.Find("[role=tabpanel]");
        panel.Id.Should().Be("panel-roles-roles", "el panel es el que controla la pestaña activa");
        panel.GetAttribute("aria-labelledby").Should().Be("pestana-roles-roles");
    }

    /// <summary>
    /// Activación automática: la tecla activa la pestaña destino y le pasa el
    /// tabindex. Con dos pestañas, la flecha derecha desde la última y la
    /// izquierda desde la primera solo pueden probar la vuelta circular.
    ///
    /// <para>
    /// Del foco solo se observa que la página LLAMA a <c>FocusAsync</c> con la
    /// referencia del botón destino (bUnit registra la invocación). Que el
    /// navegador mueva de verdad el foco no lo ve bUnit: eso sería un E2E.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("roles", "ArrowRight", "pendientes")]
    [InlineData("pendientes", "ArrowRight", "roles")]
    [InlineData("roles", "ArrowLeft", "pendientes")]
    [InlineData("pendientes", "ArrowLeft", "roles")]
    [InlineData("pendientes", "Home", "roles")]
    [InlineData("roles", "End", "pendientes")]
    public async Task Cada_tecla_activa_la_pestana_destino_y_le_pide_el_foco(string inicio, string tecla, string destino)
    {
        var cut = Renderizar();
        if (inicio != "roles")
            await Pestana(cut, inicio).ClickAsync(new MouseEventArgs());

        await Pestana(cut, inicio).KeyDownAsync(new KeyboardEventArgs { Key = tecla });

        var otra = destino == "roles" ? "pendientes" : "roles";
        Pestana(cut, destino).GetAttribute("aria-selected").Should().Be("true", $"{tecla} desde «{inicio}» lleva a «{destino}»");
        Pestana(cut, destino).GetAttribute("tabindex").Should().Be("0");
        Pestana(cut, otra).GetAttribute("aria-selected").Should().Be("false");
        Pestana(cut, otra).GetAttribute("tabindex").Should().Be("-1");
        cut.Find("[role=tabpanel]").GetAttribute("aria-labelledby").Should().Be($"pestana-roles-{destino}");

        var foco = JSInterop.VerifyFocusAsyncInvoke();
        var referenciaDestino = ReferenciasPestanas(cut)[destino == "roles" ? 0 : 1];
        referenciaDestino.Id.Should().NotBeNullOrEmpty("sin @ref capturado la comparación no distinguiría nada");
        foco.Arguments[0].Should().BeOfType<ElementReference>()
            .Which.Id.Should().Be(referenciaDestino.Id,
                "el foco se pide para el botón de la pestaña destino, no para la de origen");
    }

    [Fact]
    public async Task Una_tecla_ajena_al_patron_no_cambia_de_pestana_ni_mueve_el_foco()
    {
        var cut = Renderizar();

        await Pestana(cut, "roles").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        Pestana(cut, "roles").GetAttribute("aria-selected").Should().Be("true");
        JSInterop.Invocations.Where(i => i.Identifier is not ("import" or "fijarTitulo" or "liberar"))
            .Should().BeEmpty("sin pestaña destino no hay foco que pedir (el título de la pestaña del navegador importa y llama a su módulo, y eso no es foco)");
    }

    /// <summary>
    /// Dos cargas en vuelo: la más antigua responde DESPUÉS que la más nueva.
    /// Se disparan invocando dos veces el «Reintentar» de la pantalla de error,
    /// que es el hueco real en que se solapan: el segundo clic llega al
    /// servidor antes de que el navegador reciba el repintado que quita el
    /// botón.
    /// </summary>
    [Fact]
    public async Task Una_carga_superada_no_pisa_a_la_mas_reciente_aunque_responda_despues()
    {
        var segunda = new TaskCompletionSource<IReadOnlyDictionary<string, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tercera = new TaskCompletionSource<IReadOnlyDictionary<string, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fuente.Recuento = llamada => llamada switch
        {
            1 => throw new InvalidOperationException("PostgreSQL no responde"),
            2 => segunda.Task,
            _ => tercera.Task
        };

        var cut = Renderizar();
        // Se captura el manejador antes del primer clic: después el botón ya
        // no está en el árbol, igual que en el navegador tras el repintado.
        var alReintentar = cut.FindComponent<Boton>().Instance.OnClick;

        var clicAntiguo = cut.InvokeAsync(() => alReintentar.InvokeAsync());
        var clicNuevo = cut.InvokeAsync(() => alReintentar.InvokeAsync());

        cut.FindAll("[role=tablist]").Should().BeEmpty("mientras carga, el esqueleto sustituye a las pestañas");

        tercera.SetResult(new Dictionary<string, int> { [RolesIdentidad.Consulta] = 7 });
        await clicNuevo;
        Contador(cut, "Consulta").Should().Be("7 usuario(s)");

        segunda.SetResult(new Dictionary<string, int> { [RolesIdentidad.Consulta] = 1 });
        await clicAntiguo;

        Contador(cut, "Consulta").Should().Be("7 usuario(s)",
            "la respuesta de una carga ya superada se descarta aunque llegue la última");
    }

    // ---------------------------------------------------------------- asignar rol

    [Fact]
    public async Task Al_confirmar_no_sustituye_la_version_de_la_lista_por_una_lectura_reciente()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        var cut = await AbrirPendientesAsync();
        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        _usuarios.Cuentas[AitorId].ConcurrencyStamp = Guid.NewGuid().ToString();

        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().BeEmpty();
        _correo.Destinatarios.Should().BeEmpty();
        _fuente.LlamadasPendientes.Should().Be(2);
    }

    [Fact]
    public async Task Asignar_no_cambia_nada_hasta_confirmar_y_envia_el_rol_elegido_a_esa_cuenta()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = llamada => llamada == 1 ? [Aitor, Miren] : [Miren];
        var cut = await AbrirPendientesAsync();

        await cut.FindAll("tbody tr")[0].QuerySelector("select")!
            .ChangeAsync(new ChangeEventArgs { Value = RolesIdentidad.GestorCae });
        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().BeEmpty("cambiar el rol de alguien no sale de un solo clic");
        cut.Find(".modal-contenido h2").TextContent.Trim().Should().Be("¿Asignar el rol Gestor CAE?");
        cut.Find(".modal-cuerpo").TextContent.Should().Contain("Aitor Zabala (aitor.zabala@talveg.es)");

        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().Equal([(AitorId, RolesIdentidad.GestorCae)],
            "el rol enviado es el elegido en el selector de ESA fila, para ESA cuenta");
        _toasts.Mensajes.Should().ContainSingle(m =>
            m.Tono == TonoToast.Exito && m.Mensaje == "Rol \"Gestor CAE\" asignado a Aitor Zabala.");
        _correo.Destinatarios.Should().Equal("aitor.zabala@talveg.es");

        cut.FindAll(".modal-contenido").Should().BeEmpty();
        cut.FindAll("tbody tr").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Miren Echeverría", "tras asignar se recarga y la lista cambia");
        Pestana(cut, "pendientes").QuerySelector(".badge")!.TextContent.Trim().Should().Be("1");
    }

    [Fact]
    public async Task Cancelar_la_confirmacion_no_asigna_nada()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        var cut = await AbrirPendientesAsync();

        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Cancelar").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().BeEmpty();
        _usuarios.Busquedas.Should().BeEmpty();
        cut.FindAll(".modal-contenido").Should().BeEmpty();
    }

    /// <summary>
    /// Decisión del propietario, 2026-09-23: en el Context Workspace de otro
    /// Tenant, Administrador y Dirección CAE no se conceden. El selector no los
    /// ofrece (comodidad) y, si llegan igualmente, manda la respuesta de
    /// Application (<c>AsignarRolACuentaCommand</c>): no se escribe nada.
    /// </summary>
    [Fact]
    public async Task En_un_Context_Workspace_cruzado_no_se_ofrece_ni_se_asigna_un_rol_reservado()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        _mediador.RolesNoAsignables = [RolesIdentidad.Administrador, RolesIdentidad.DireccionCae];
        var cut = await AbrirPendientesAsync();

        var selector = cut.FindAll("tbody tr")[0].QuerySelector("select")!;
        selector.QuerySelectorAll("option").Select(o => o.GetAttribute("value"))
            .Should().NotContain([RolesIdentidad.Administrador, RolesIdentidad.DireccionCae])
            .And.Contain(RolesIdentidad.GestorCae);

        await selector.ChangeAsync(new ChangeEventArgs { Value = RolesIdentidad.Administrador });
        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().BeEmpty("Application rechaza el rol reservado");
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Error && m.Mensaje.Contains("solo se asignan desde tu propia organización"));
    }

    [Fact]
    public async Task En_el_Tenant_de_origen_se_ofrece_y_se_asigna_Administrador()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        var cut = await AbrirPendientesAsync();

        var selector = cut.FindAll("tbody tr")[0].QuerySelector("select")!;
        selector.QuerySelectorAll("option").Select(o => o.GetAttribute("value"))
            .Should().Contain([RolesIdentidad.Administrador, RolesIdentidad.DireccionCae]);

        await selector.ChangeAsync(new ChangeEventArgs { Value = RolesIdentidad.Administrador });
        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().Equal([(AitorId, RolesIdentidad.Administrador)]);
    }

    /// <summary>
    /// Comportamiento que el rediseño conserva: la autoridad se mide sobre la
    /// PROPIEDAD de la cuenta (un Operador Delegado se ve desde aquí, pero su
    /// cuenta es de otra organización). El doble de Identity sí la encontraría:
    /// lo único que impide asignarle el rol es que la página pregunte antes.
    /// </summary>
    [Fact]
    public async Task Una_cuenta_que_no_es_propia_del_tenant_no_recibe_el_rol()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        _fuente.EsPropia = _ => false;
        var cut = await AbrirPendientesAsync();

        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _fuente.ConsultasDePropiedad.Should().Equal(AitorId);
        _usuarios.Asignaciones.Should().BeEmpty();
        _usuarios.Busquedas.Should().BeEmpty("sin ser propia ni siquiera se busca la cuenta");
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Error && m.Mensaje == "No encontramos este usuario.");
    }

    [Fact]
    public async Task Si_asignar_lanza_la_pantalla_avisa_y_sigue_en_pie()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        _usuarios.FalloAlAsignar = new InvalidOperationException("La conexión con PostgreSQL se cerró");
        var cut = await AbrirPendientesAsync();

        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _toasts.Mensajes.Should().ContainSingle(m =>
            m.Tono == TonoToast.Error && m.Mensaje == "No pudimos asignar el rol. Revisa la lista e inténtalo de nuevo.");
        _toasts.Mensajes.Should().NotContain(m => m.Tono == TonoToast.Exito);
        _correo.Destinatarios.Should().BeEmpty();
        cut.FindAll(".modal-contenido").Should().BeEmpty();
        _fuente.LlamadasPendientes.Should().Be(2, "sin saber si el rol llegó a guardarse, la lista se vuelve a pedir");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: un error de Identity o de datos al asignar el rol cita la cuenta en su mensaje (y en el
    /// de su causa); al registro solo van el identificador de la cuenta y el tipo de la excepción. Captura
    /// todas las entradas de cualquier nivel: la pantalla se recarga tras el fallo y esa carga tampoco puede filtrar.
    /// </summary>
    [Fact]
    public async Task Si_asignar_lanza_el_registro_no_lleva_la_direccion_ni_el_mensaje_ni_la_excepcion()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        _usuarios.FalloAlAsignar = new InvalidOperationException(
            $"Violación de unicidad del correo {Aitor.Email}",
            new TimeoutException($"Sin respuesta de PostgreSQL para {Aitor.Email}"));
        var cut = await AbrirPendientesAsync();

        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido
            .Should().Contain(nameof(InvalidOperationException)).And.Contain(AitorId.ToString());
        _registro.DebeEstarLimpioDeDatosPersonales(
            Aitor.Email, "aitor.zabala", "Violación de unicidad", "Sin respuesta de PostgreSQL");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: el rol sale del selector sin validar y Application lo valida después de consultar el rol
    /// efectivo; si esa consulta lanza, un valor manipulado con una dirección no puede llegar a ninguna entrada.
    /// </summary>
    [Fact]
    public async Task Si_asignar_lanza_con_un_rol_manipulado_el_registro_no_lleva_el_valor_del_rol()
    {
        const string RolManipulado = "fuga@ejemplo.test";
        SembrarCuenta(Aitor);
        _fuente.Pendientes = _ => [Aitor];
        var cut = await AbrirPendientesAsync();
        _mediador.Asignar = _ => throw new InvalidOperationException("Fallo al consultar el rol efectivo");

        await cut.FindAll("tbody tr")[0].QuerySelector("select")!
            .ChangeAsync(new ChangeEventArgs { Value = RolManipulado });
        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido
            .Should().Contain(nameof(InvalidOperationException)).And.Contain(AitorId.ToString());
        _registro.DebeEstarLimpioDeDatosPersonales(RolManipulado, "ejemplo.test", "Fallo al consultar el rol efectivo");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: si la carga de roles y cuentas pendientes falla con un mensaje que cita una cuenta, el
    /// registro lleva el tipo de la excepción y nada de su mensaje ni de su causa.
    /// </summary>
    [Fact]
    public void Si_la_carga_falla_el_registro_no_lleva_la_direccion_ni_el_mensaje_ni_la_excepcion()
    {
        _fuente.Recuento = _ => throw new InvalidOperationException(
            $"La lectura de la cuenta {Aitor.Email} falló",
            new TimeoutException($"Sin respuesta de PostgreSQL para {Aitor.Email}"));

        var cut = Renderizar();

        cut.Markup.Should().Contain("No pudimos cargar los roles");
        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which.Contenido
            .Should().Contain(nameof(InvalidOperationException));
        _registro.DebeEstarLimpioDeDatosPersonales(
            Aitor.Email, "aitor.zabala", "La lectura de la cuenta", "Sin respuesta de PostgreSQL");
    }

    [Fact]
    public async Task Si_el_correo_de_bienvenida_lanza_la_asignacion_sigue_contando_como_hecha()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = llamada => llamada == 1 ? [Aitor] : [];
        _correo.Lanza = new HttpRequestException("Microsoft Graph devolvió 503");
        var cut = await AbrirPendientesAsync();

        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().Equal([(AitorId, RolesIdentidad.Consulta)]);
        _toasts.Mensajes.Should().NotContain(m => m.Tono == TonoToast.Error,
            "el rol ya se guardó: un correo que no sale no convierte la asignación en fallida");
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Exito);
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Advertencia && m.Mensaje.Contains("aitor.zabala@talveg.es"),
            "quien asigna tiene que saber que la persona no recibió el aviso");
        cut.Markup.Should().Contain("No hay nadie pendiente");
    }

    /// <summary>
    /// ASVS 4.0.3 V7.1.1: la excepción del servicio de correo cita la dirección en su mensaje (y en el de su
    /// causa); al registro solo va el tipo y el identificador de la cuenta. La advertencia a quien asigna, que
    /// sí lleva la dirección, es del propio Tenant y no va al registro.
    /// </summary>
    [Fact]
    public async Task Si_el_correo_de_bienvenida_lanza_el_registro_no_lleva_la_direccion_ni_el_mensaje_ni_la_excepcion()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = llamada => llamada == 1 ? [Aitor] : [];
        _correo.Lanza = new HttpRequestException(
            $"Microsoft Graph rechazó el envío a {Aitor.Email}",
            new TimeoutException($"Sin respuesta de {Aitor.Email}"));
        var cut = await AbrirPendientesAsync();

        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _registro.DebeEstarLimpioDeDatosPersonales(Aitor.Email, "Microsoft Graph rechazó", "Sin respuesta");
        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain(nameof(HttpRequestException)).And.Contain(AitorId.ToString());
    }

    [Fact]
    public async Task Si_el_correo_de_bienvenida_devuelve_fallo_quien_asigna_recibe_una_advertencia()
    {
        SembrarCuenta(Aitor);
        _fuente.Pendientes = llamada => llamada == 1 ? [Aitor] : [];
        _correo.Falla = true;
        var cut = await AbrirPendientesAsync();

        await BotonAsignar(cut, "Aitor Zabala").ClickAsync(new MouseEventArgs());
        await BotonDelDialogo(cut, "Asignar rol").ClickAsync(new MouseEventArgs());

        _usuarios.Asignaciones.Should().Equal([(AitorId, RolesIdentidad.Consulta)]);
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Exito);
        _toasts.Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Advertencia && m.Mensaje.Contains("aitor.zabala@talveg.es"));
        _toasts.Mensajes.Should().NotContain(m => m.Tono == TonoToast.Error);
    }

    // ---------------------------------------------------------------- atajos de lista (I-13)

    private static Task Atajo(IRenderedComponent<RolesControlados> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static List<string> CorreosEnfocados(IRenderedComponent<RolesControlados> cut) =>
        cut.FindAll(".tabla-pendientes tbody tr.fila-enfocada")
            .Select(f => f.QuerySelectorAll("td")[0].TextContent.Trim()).ToList();

    /// <summary>
    /// I-13: la pestaña "Pendientes" nunca tuvo recorrido por teclado. "j" y
    /// "k" recorren las cuentas pendientes sin tocar nada más.
    /// </summary>
    [Fact]
    public async Task j_y_k_recorren_las_cuentas_pendientes()
    {
        _fuente.Pendientes = _ => [Aitor, Miren];
        var cut = await AbrirPendientesAsync();

        CorreosEnfocados(cut).Should().BeEmpty();

        await Atajo(cut, "j");
        CorreosEnfocados(cut).Should().Equal([Aitor.Email]);

        await Atajo(cut, "j");
        CorreosEnfocados(cut).Should().Equal([Miren.Email]);

        await Atajo(cut, "j");
        CorreosEnfocados(cut).Should().Equal([Miren.Email], "la última fila es el tope");

        await Atajo(cut, "k");
        CorreosEnfocados(cut).Should().Equal([Aitor.Email]);

        await Atajo(cut, "k");
        CorreosEnfocados(cut).Should().Equal([Aitor.Email], "la primera fila es el otro tope");
    }

    /// <summary>
    /// Hueco declarado: aquí NO hay "Enter" ni "x". La fila no tiene nada que
    /// abrir y su única acción es asignar un rol —una escritura—, así que
    /// ninguna de las dos teclas puede hacer nada sin convertir "abrir" en
    /// "conceder permisos". Este test fija ese contrato: que no pasa nada, ni
    /// se abre el diálogo de confirmación ni se envía ningún comando.
    /// </summary>
    [Theory]
    [InlineData("Enter")]
    [InlineData("x")]
    public async Task Ni_Enter_ni_x_hacen_nada_sobre_una_cuenta_pendiente(string tecla)
    {
        _fuente.Pendientes = _ => [Aitor, Miren];
        SembrarCuenta(Aitor);
        var cut = await AbrirPendientesAsync();
        await Atajo(cut, "j");

        await Atajo(cut, tecla);

        CorreosEnfocados(cut).Should().Equal([Aitor.Email], "el foco no se mueve");
        cut.FindAll("[role=dialog]").Should().BeEmpty("ninguna de las dos teclas abre la confirmación de asignar rol");
        _usuarios.Asignaciones.Should().BeEmpty("no se asigna ningún rol");
    }
}
