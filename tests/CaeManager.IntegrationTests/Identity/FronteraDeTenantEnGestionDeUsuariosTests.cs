using System.Reflection;
using System.Security.Claims;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.CorregirCorreoCuentaPendiente;
using CaeManager.Application.Usuarios.Commands.EditarUsuario;
using CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Alertas;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Email;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using PaginaUsuarios = CaeManager.Web.Features.Usuarios.Pages.Usuarios;
using UsuarioListaDto = CaeManager.Web.Features.Usuarios.Pages.UsuarioListaDto;

namespace CaeManager.IntegrationTests.Identity;

/// <summary>
/// <c>AspNetUsers</c> es la única tabla del sistema sin filtro global de
/// tenant y sin política RLS (ver <c>FronteraDeTenantEnGestionDeRolesTests</c>,
/// que cerró el mismo hueco en <c>/roles</c>): su aislamiento depende, entera
/// y únicamente, de que el código de aplicación filtre.
///
/// <para>
/// <c>/usuarios</c> tenía el mismo hueco que tenía <c>/roles</c> antes de su
/// fix, sin haberlo heredado de ahí — es una recurrencia independiente del
/// mismo error, no una regresión. <c>AbrirEditarAsync</c>,
/// <c>EditarUsuarioAsync</c> y <c>CambiarActivacionAsync</c> recuperaban la
/// cuenta con <c>UserManager.FindByIdAsync(id)</c> sin preguntar nunca por
/// <c>DirectorioUsuariosTenant.EsCuentaPropiaDelTenantActualAsync</c> — el
/// mismo predicado que <c>/roles</c> ya usa y que estos tests reutilizan tal
/// cual, sin fingir un tenant ni debilitar el filtro que lo implementa.
/// </para>
///
/// <para>
/// El vector es más directo que en <c>/roles</c>: un Operador Delegado
/// aparece en <c>/usuarios</c> del tenant que opera, marcado "Delegado" (ADR-004
/// § 5.3, ver <c>DirectorioUsuariosTenant.ObtenerVisiblesAsync</c>), con menú
/// de "Editar" y "Desactivar/Reactivar" en la misma fila que cualquier cuenta
/// propia — no hace falta adivinar un Guid ajeno, el Id de ataque es el de una
/// fila real y visible.
/// </para>
///
/// <para>
/// Por qué no bUnit: <c>UsuariosGen2Tests</c> sustituye las lecturas del
/// directorio por dobles y la escritura por un <c>UserManagerFalso</c> sin
/// concepto de tenant — no podría distinguir una cuenta propia de una ajena
/// aunque el guardián faltara. Aquí se instancia la página real (sin bUnit,
/// sin renderer) y sus Commands de <c>Usuarios/Commands</c> corren con sus
/// handlers reales (P1-I2: el guardián vive ahí desde entonces) sobre
/// <c>GestionCuentasUsuarioIdentity</c>, <c>UserManager</c>,
/// <c>PuertaAccesoDatos</c> y <c>DirectorioUsuariosTenant</c> reales en
/// PostgreSQL — la única combinación que puede fallar por la razón real.
/// </para>
/// </summary>
public class FronteraDeTenantEnGestionDeUsuariosTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualPorAmbito _tenantActual = new();

    private ServiceProvider _servicios = null!;
    private Guid _tenantPropio;
    private Guid _tenantAjeno;
    private Guid _actorAdministrador;
    private Guid _usuarioAjenoDelegado;

    public async Task InitializeAsync()
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        servicios.AddSingleton<ITenantActual>(_tenantActual);
        servicios.AddScoped<PuertaAccesoDatos>();

        servicios.AddDbContext<CaeManagerDbContext>(opciones => opciones
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL")));

        servicios.AddScoped<ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<DirectorioUsuariosTenant>();
        // El directorio exige la sesión (Ámbito efectivo); el arnés que no la registra recibe la de por defecto.
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<CaeManager.Application.Common.ICurrentUserService>(servicios, new CurrentUserServiceFalso());

        servicios.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            // Sin esto, GenerarEnlaceActivacionAsync (GeneratePasswordResetTokenAsync)
            // lanza NotSupportedException por falta del proveedor "Default" — un
            // fallo del arnés, no de la propiedad bajo prueba: enmascararía a
            // ReenviarCredencialesAsync llegando a intentar el envío igual de bien
            // que un NotSupportedException real por falta de guardián.
            .AddDefaultTokenProviders();

        _servicios = servicios.BuildServiceProvider();

        using var ambito = _servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await contexto.Database.MigrateAsync();

        var propio = new Tenant("Tenant propio");
        var ajeno = new Tenant("Consultora externa");
        contexto.Tenants.AddRange(propio, ajeno);
        await contexto.SaveChangesAsync();

        _tenantPropio = propio.Id;
        _tenantAjeno = ajeno.Id;

        var roleManager = ambito.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var rol in Roles.Todos)
            await roleManager.CreateAsync(new IdentityRole<Guid>(rol));

        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        _actorAdministrador = await CrearAsync(userManager, "admin-propio@x.test", _tenantPropio, Roles.Administrador);
        _usuarioAjenoDelegado = await CrearAsync(userManager, "gestor-ajeno@x.test", _tenantAjeno, Roles.GestorCae);

        // Delegación viva de la consultora (tenant ajeno) sobre el tenant
        // propio: es lo que hace que la fila del gestor ajeno aparezca en
        // /usuarios del tenant propio marcada "Delegado" — el vector real,
        // no un Id inventado.
        var delegacion = new DelegacionTenant(_tenantAjeno, _tenantPropio);
        contexto.DelegacionesTenant.Add(delegacion);
        contexto.AsignacionesOperadorDelegadoConRevocadas.Add(
            new AsignacionOperadorDelegado(delegacion.Id, _usuarioAjenoDelegado, Roles.GestorCae));
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task El_gestor_ajeno_delegado_es_visible_en_el_tenant_propio()
    {
        // Confirma la premisa del ataque antes de probar la defensa: el Id no
        // se inventa, sale de una fila real que /usuarios del tenant propio
        // muestra hoy con la marca "Delegado".
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var directorio = ambito.ServiceProvider.GetRequiredService<DirectorioUsuariosTenant>();

        (await directorio.ObtenerVisiblesAsync()).Select(u => u.Id).Should().Contain(_usuarioAjenoDelegado);
        (await directorio.ObtenerRolesDeOperadoresDelegadosAsync()).Should().ContainKey(_usuarioAjenoDelegado);
    }

    [Fact]
    public async Task El_selector_por_rol_proyecta_la_cuenta_delegada_y_excluye_la_ajena_sin_delegacion()
    {
        Guid ajenoSinDelegacion;
        using (var ambitoSiembra = _servicios.CreateScope())
        {
            var cuentas = ambitoSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            ajenoSinDelegacion = await CrearAsync(cuentas, "gestor-sin-delegacion@x.test", _tenantAjeno, Roles.GestorCae);

            // Nombre distinto del correo, para que un cruce de columnas no pase desapercibido.
            var delegada = await cuentas.FindByIdAsync(_usuarioAjenoDelegado.ToString());
            delegada!.NombreCompleto = "Gestor Ajeno";
            delegada.Avatar = "zorro-verde";
            (await cuentas.UpdateAsync(delegada)).Succeeded.Should().BeTrue();
        }

        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var directorio = ambito.ServiceProvider.GetRequiredService<DirectorioUsuariosTenant>();

        var gestores = await directorio.ObtenerVisiblesEnRolAsync(Roles.GestorCae);

        gestores.Should().ContainSingle(u => u.Id == _usuarioAjenoDelegado).Which.Should().Be(
            new CuentaVisibleEnRol(_usuarioAjenoDelegado, "Gestor Ajeno", "gestor-ajeno@x.test", "zorro-verde"));
        gestores.Select(u => u.Id).Should().NotContain(ajenoSinDelegacion);
        (await directorio.ObtenerVisiblesEnRolAsync(Roles.Administrador)).Select(u => u.Id)
            .Should().ContainSingle().Which.Should().Be(_actorAdministrador);
        ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>()
            .ChangeTracker.Entries<ApplicationUser>().Should().BeEmpty();
    }

    [Fact]
    public async Task El_resumen_llega_a_administracion_y_direccion_cae_activas_y_excluye_consulta()
    {
        using (var siembra = _servicios.CreateScope())
        {
            var cuentas = siembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var db = siembra.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await CrearAsync(cuentas, "consulta-propia@x.test", _tenantPropio, Roles.Consulta);
            await CrearAsync(cuentas, "gestora-propia@x.test", _tenantPropio, Roles.GestorCae);
            await CrearAsync(cuentas, "direccion-propia@x.test", _tenantPropio, Roles.DireccionCae);
            var baja = await CrearAsync(cuentas, "direccion-desactivada@x.test", _tenantPropio, Roles.DireccionCae);
            var desactivada = (await cuentas.FindByIdAsync(baja.ToString()))!;
            desactivada.Desactivar();
            (await cuentas.UpdateAsync(desactivada)).Succeeded.Should().BeTrue();

            var dobleRol = await CrearAsync(cuentas, "rol-ambiguo@x.test", _tenantPropio, Roles.Administrador);
            var ambigua = (await cuentas.FindByIdAsync(dobleRol.ToString()))!;
            (await cuentas.AddToRoleAsync(ambigua, Roles.GestorCae)).Succeeded.Should().BeTrue();

            var externo = await CrearAsync(cuentas, "admin-externo@x.test", _tenantAjeno, Roles.Administrador);
            var autorizacion = await db.DelegacionesTenant.SingleAsync(d => d.TenantClienteId == _tenantPropio);
            db.AsignacionesOperadorDelegadoConRevocadas.Add(new AsignacionOperadorDelegado(autorizacion.Id, externo, Roles.GestorCae));
            await db.SaveChangesAsync();
        }

        var correo = new EmailServiceEspia();
        await EnviarResumenAsync(correo);

        correo.Destinatarios.Should().BeEquivalentTo(new[] { "admin-propio@x.test", "direccion-propia@x.test" });
    }

    [Fact]
    public async Task El_resumen_relee_el_rol_de_la_siguiente_cuenta_despues_del_primer_envio()
    {
        Guid direccion;
        using (var siembra = _servicios.CreateScope())
            direccion = await CrearAsync(siembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                "direccion-propia@x.test", _tenantPropio, Roles.DireccionCae);

        var adminPrimero = _actorAdministrador.CompareTo(direccion) < 0;
        var siguiente = adminPrimero ? direccion : _actorAdministrador;
        var correo = new EmailServiceEspia(async () =>
        {
            using var cambio = _servicios.CreateScope();
            var cuentas = cambio.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var usuario = (await cuentas.FindByIdAsync(siguiente.ToString()))!;
            (await cuentas.RemoveFromRoleAsync(usuario, adminPrimero ? Roles.DireccionCae : Roles.Administrador)).Succeeded.Should().BeTrue();
            (await cuentas.AddToRoleAsync(usuario, Roles.GestorCae)).Succeeded.Should().BeTrue();
        });

        await EnviarResumenAsync(correo);

        correo.Destinatarios.Should().ContainSingle().Which.Should().Be(adminPrimero ? "admin-propio@x.test" : "direccion-propia@x.test");
    }

    private CaeManagerDbContext CrearRegistroDeEntregas() => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new CaeManager.Infrastructure.MultiTenancy.TenantSelladoInterceptor(_tenantActual))
            .Options, new EphemeralDataProtectionProvider(), _tenantActual);

    [Fact]
    public async Task Dos_instancias_y_un_reinicio_comparten_la_reserva_del_resumen_antes_del_correo()
    {
        using var tenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        await using var a = CrearRegistroDeEntregas();
        await using var b = CrearRegistroDeEntregas();
        var dia = new DateOnly(2026, 12, 24);
        var huella = new string('A', 64);
        var primero = new RegistroResumen(a);
        var segundo = new RegistroResumen(b);
        var reservas = await Task.WhenAll(primero.ReservarAsync(_tenantPropio, dia, huella, default),
            segundo.ReservarAsync(_tenantPropio, dia, huella, default));
        reservas.Should().BeEquivalentTo(new[] { EstadoReserva.Nueva, EstadoReserva.Incierta });
        var ganador = reservas[0] == EstadoReserva.Nueva ? primero : segundo;
        await ganador.FinalizarAsync(_tenantPropio, dia, huella, true, default);

        await using var c = CrearRegistroDeEntregas();
        var reinicio = new RegistroResumen(c);
        (await reinicio.ReservarAsync(_tenantPropio, dia, huella, default)).Should().Be(EstadoReserva.Confirmada);
        (await reinicio.ReservarAsync(_tenantPropio, dia.AddDays(1), huella, default)).Should().Be(EstadoReserva.Nueva);
        await reinicio.FinalizarAsync(_tenantPropio, dia.AddDays(1), huella, false, default);
        (await primero.ReservarAsync(_tenantPropio, dia.AddDays(1), huella, default)).Should().Be(EstadoReserva.Nueva);
    }

    private async Task EnviarResumenAsync(EmailServiceEspia correo)
    {
        using var tenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var servicio = new EnvioAlertasVencimientoHostedService(
            _servicios.GetRequiredService<IServiceScopeFactory>(), null!, Options.Create(new AlertasPorCorreoOptions()),
            TimeProvider.System, NullLogger<EnvioAlertasVencimientoHostedService>.Instance);
        var directorio = ambito.ServiceProvider.GetRequiredService<DirectorioUsuariosTenant>();

        await using var registro = CrearRegistroDeEntregas();
        var error = await servicio.EnviarResumenAsync(correo, directorio, "Asunto", "Cuerpo", _tenantPropio,
            CancellationToken.None, new RegistroResumen(registro));
        error.Should().BeNull();
    }

    /// <summary>
    /// El universo del selector de Responsable de Buzones: todas las cuentas visibles sea cual sea su rol (una propia de
    /// Consulta incluida), las propias y la delegada vigente, ni una ajena sin delegación (tampoco de Consulta); el mismo
    /// conjunto que <c>ObtenerVisiblesAsync</c>, proyectado y sin materializar cuentas.
    /// </summary>
    [Fact]
    public async Task Las_cuentas_visibles_sin_filtro_de_rol_son_las_propias_y_la_delegada_y_ninguna_ajena()
    {
        Guid propiaConsulta, ajenaSinDelegacion;
        using (var ambitoSiembra = _servicios.CreateScope())
        {
            var cuentas = ambitoSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            propiaConsulta = await CrearAsync(cuentas, "consulta-propia@x.test", _tenantPropio, Roles.Consulta);
            ajenaSinDelegacion = await CrearAsync(cuentas, "consulta-ajena@x.test", _tenantAjeno, Roles.Consulta);
        }

        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var directorio = ambito.ServiceProvider.GetRequiredService<DirectorioUsuariosTenant>();

        var visibles = (await directorio.ObtenerCuentasVisiblesAsync()).Select(u => u.Id).ToList();

        visibles.Should().Contain([_actorAdministrador, propiaConsulta, _usuarioAjenoDelegado]);
        visibles.Should().NotContain(ajenaSinDelegacion);
        ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>()
            .ChangeTracker.Entries<ApplicationUser>().Should().BeEmpty();
        visibles.Should().BeEquivalentTo((await directorio.ObtenerVisiblesAsync()).Select(u => u.Id));
    }

    [Fact]
    public async Task AbrirEditarAsync_rechaza_la_ficha_de_un_operador_delegado()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var pagina = CrearPagina(ambito.ServiceProvider, _actorAdministrador, esAdministrador: true);

        await InvocarAsync(pagina, "AbrirEditarAsync", _usuarioAjenoDelegado);

        LeerCampoPrivado<bool>(pagina, "_drawerVisible").Should().BeFalse(
            "el Id del gestor ajeno viene de una fila real (\"Delegado\") de esta lista, y su ficha se gobierna en su propio tenant");
        LeerCampoPrivado<Guid?>(pagina, "_editandoId").Should().BeNull();
    }

    [Fact]
    public async Task GuardarAsync_no_edita_la_ficha_de_un_operador_delegado()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var pagina = CrearPagina(ambito.ServiceProvider, _actorAdministrador, esAdministrador: true);

        EscribirCampoPrivado(pagina, "_nombreCompleto", "Nombre Suplantado");
        EscribirCampoPrivado(pagina, "_rol", Roles.Administrador);
        EscribirCampoPrivado(pagina, "_usuarioActualEsAdministrador", true);
        EscribirCampoPrivado(pagina, "_usuarioActualId", (Guid?)_actorAdministrador);

        await InvocarToleraRecargaSinRendererAsync(pagina, "EditarUsuarioAsync", _usuarioAjenoDelegado);

        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var usuarioTrasElAtaque = await userManager.FindByIdAsync(_usuarioAjenoDelegado.ToString());

        usuarioTrasElAtaque!.NombreCompleto.Should().Be("gestor-ajeno@x.test",
            "editar la ficha de un Operador Delegado desde aquí escribiría sobre la identidad de otra organización");
        (await userManager.GetRolesAsync(usuarioTrasElAtaque)).Should().BeEquivalentTo(
            [Roles.GestorCae],
            because: "el rol de un Operador Delegado se gobierna en su propio tenant, nunca desde el que lo ve operar");
    }

    [Fact]
    public async Task CambiarActivacionAsync_no_desactiva_la_cuenta_de_un_operador_delegado()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var pagina = CrearPagina(ambito.ServiceProvider, _actorAdministrador, esAdministrador: true);

        var filaDelegada = new UsuarioListaDto(
            _usuarioAjenoDelegado, "gestor-ajeno@x.test", "Gestor Ajeno", Roles.GestorCae,
            Activo: true, EsOperadorDelegado: true, PendienteActivacion: false, Alcance: null!, Version: Guid.NewGuid());

        // Los mismos argumentos que manda el diálogo de desactivar al confirmar «A nadie por ahora»
        // (ConfirmarDesactivacionAsync): sin destino, SinDestinoConfirmado y los errores de decisión de
        // cartera devueltos al llamante. Es la decisión de cartera que, sobre un Gestor CAE del Tenant
        // propio, sí desactivaría la cuenta; así lo único que puede impedirlo aquí es la frontera entre
        // Tenants, no la falta de una decisión de cartera.
        await InvocarToleraRecargaSinRendererAsync(
            pagina, "CambiarActivacionAsync", filaDelegada,
            /* gestorCaeDestinoId */ null, /* sinDestinoConfirmado */ true, /* erroresDeDecisionALlamante */ true);

        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var usuarioTrasElAtaque = await userManager.FindByIdAsync(_usuarioAjenoDelegado.ToString());

        usuarioTrasElAtaque!.LockoutEnd.Should().BeNull(
            "desactivar la cuenta de un Operador Delegado desde el tenant que opera sería una denegación de servicio contra otra organización");
    }

    [Fact]
    public async Task ReenviarCredencialesAsync_no_envia_correo_para_la_cuenta_de_un_operador_delegado()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var espia = new EmailServiceEspia();
        var pagina = CrearPagina(ambito.ServiceProvider, _actorAdministrador, esAdministrador: true, espia);

        var filaDelegada = new UsuarioListaDto(
            _usuarioAjenoDelegado, "gestor-ajeno@x.test", "Gestor Ajeno", Roles.GestorCae,
            Activo: true, EsOperadorDelegado: true, PendienteActivacion: true, Alcance: null!, Version: Guid.NewGuid());

        await InvocarAsync(pagina, "ReenviarCredencialesAsync", filaDelegada);

        espia.Llamadas.Should().Be(0,
            "reenviar el correo de activación de un Operador Delegado desde el tenant que opera filtraría un enlace de un solo uso a la cuenta de otra organización");
    }

    /// <summary>
    /// Revisión puente de H9 (2/2): la cuenta del Gestor CAE del Operador CAE externo
    /// sigue pendiente —no tiene contraseña—, así que lo único que impide corregirle el
    /// correo desde el Tenant que opera es la regla de propiedad sobre la cuenta real.
    /// Cambiárselo desviaría su enlace de activación a una dirección elegida por otro.
    /// </summary>
    [Fact]
    public async Task GuardarCorreoCorregidoAsync_no_cambia_el_correo_de_la_cuenta_de_un_operador_delegado()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var espia = new EmailServiceEspia();
        var pagina = CrearPagina(ambito.ServiceProvider, _actorAdministrador, esAdministrador: true, espia);

        var filaDelegada = new UsuarioListaDto(
            _usuarioAjenoDelegado, "gestor-ajeno@x.test", "Gestor Ajeno", Roles.GestorCae,
            Activo: true, EsOperadorDelegado: true, PendienteActivacion: true, Alcance: null!, Version: Guid.NewGuid());
        EscribirCampoPrivado(pagina, "_usuarioACorregirCorreo", filaDelegada);
        EscribirCampoPrivado(pagina, "_correoCorregido", "desviado@x.test");

        // Si la frontera fallara, la página seguiría adelante hacia piezas que este arnés no
        // monta (textos localizados, recarga) y reventaría ahí. Lo que decide la prueba es el
        // estado de la cuenta, así que se afirma primero y la excepción, si la hubo, después.
        var excepcion = await Record.ExceptionAsync(() => InvocarAsync(pagina, "GuardarCorreoCorregidoAsync"));

        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuentaTrasElAtaque = await userManager.FindByIdAsync(_usuarioAjenoDelegado.ToString());
        cuentaTrasElAtaque!.Email.Should().Be("gestor-ajeno@x.test",
            "corregir el correo de la cuenta de un Operador Delegado desde el tenant que opera desviaría su activación a una dirección de otra organización");
        espia.Llamadas.Should().Be(0);
        excepcion.Should().BeNull();
    }

    [Fact]
    public async Task EliminarUsuarioAsync_no_elimina_la_cuenta_de_un_operador_delegado()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        using var ambito = _servicios.CreateScope();
        var pagina = CrearPagina(ambito.ServiceProvider, _actorAdministrador, esAdministrador: true);

        var filaDelegada = new UsuarioListaDto(
            _usuarioAjenoDelegado, "gestor-ajeno@x.test", "Gestor Ajeno", Roles.GestorCae,
            Activo: true, EsOperadorDelegado: true, PendienteActivacion: true, Alcance: null!, Version: Guid.NewGuid());
        EscribirCampoPrivado(pagina, "_usuarioAEliminar", filaDelegada);

        await InvocarToleraRecargaSinRendererAsync(pagina, "EliminarUsuarioAsync");

        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        (await userManager.FindByIdAsync(_usuarioAjenoDelegado.ToString())).Should().NotBeNull(
            "eliminar la cuenta de un Operador Delegado desde el tenant que opera borraría un usuario real de otra organización");
    }

    /// <summary>
    /// Revisión puente de P1-I2: el <c>DbContext</c> del circuito ya tiene rastreada
    /// la cuenta desde que la lista se pintó. Si entretanto su sello de concurrencia
    /// cambia —la persona abre la aplicación y <c>ActividadUsuarioService</c> la
    /// actualiza—, desactivarla con la instancia rastreada fallaría por concurrencia:
    /// justo la cuenta en uso, que es el caso de seguridad. El adaptador la lee en
    /// fresco antes de escribir.
    /// </summary>
    [Fact]
    public async Task Desactivar_una_cuenta_cuyo_sello_cambio_tras_pintar_la_lista_se_escribe()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        Guid cuentaEnUso;
        using (var alta = _servicios.CreateScope())
            cuentaEnUso = await CrearAsync(
                alta.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), "en-uso@x.test", _tenantPropio, Roles.GestorCae);

        using var circuito = _servicios.CreateScope();
        var sp = circuito.ServiceProvider;
        (await sp.GetRequiredService<DirectorioUsuariosTenant>().ObtenerVisiblesAsync())
            .Select(u => u.Id).Should().Contain(cuentaEnUso, "premisa: la lista deja la cuenta rastreada en el contexto del circuito");

        using (var otroCircuito = _servicios.CreateScope())
        {
            var usuarios = otroCircuito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var cuenta = await usuarios.FindByIdAsync(cuentaEnUso.ToString());
            cuenta!.UltimaActividadUtc = DateTime.UtcNow;
            (await usuarios.UpdateAsync(cuenta)).Succeeded.Should().BeTrue("premisa: el sello de concurrencia cambia en la base");
        }

        var cuentas = new GestionCuentasUsuarioIdentity(
            sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<PuertaAccesoDatos>(),
            sp.GetRequiredService<DirectorioUsuariosTenant>(),
            sp.GetRequiredService<CaeManagerDbContext>());
        var administrador = new AdministradorEnSuTenant(_actorAdministrador, sp.GetRequiredService<ITenantActual>());
        var resultado = await new CambiarActivacionUsuarioCommandHandler(
                cuentas, administrador, sp.GetRequiredService<ITenantActual>(),
                new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()),
                new CaeManager.Infrastructure.Persistence.BloqueoCarteraUsuario(sp.GetRequiredService<CaeManagerDbContext>()),
                new CaeManager.Infrastructure.Operaciones.CatalogoIncorporacionCartera(sp.GetRequiredService<CaeManagerDbContext>(), administrador),
                sp.GetRequiredService<DirectorioUsuariosTenant>(), sp.GetRequiredService<DirectorioUsuariosTenant>(),
                new CaeManager.Infrastructure.Persistence.AdministradoresDelTenant(
                    sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<DirectorioUsuariosTenant>()),
                new AvisoSinGestorCaeAnotado(), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia, new CaeManager.Infrastructure.Operaciones.ResponsabilidadInbound(sp.GetRequiredService<CaeManagerDbContext>()))
            .Handle(new CambiarActivacionUsuarioCommand(cuentaEnUso, Activar: false), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        using var comprobacion = _servicios.CreateScope();
        var tras = await comprobacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .FindByIdAsync(cuentaEnUso.ToString());
        tras!.LockoutEnd.Should().NotBeNull("la cuenta en uso queda desactivada");
    }

    /// <summary>
    /// Revisión Codex de P1-I2: el Command comprueba «pendiente» en una lectura y el
    /// adaptador escribe en otra. Si la persona se activa entre las dos, el borrado o
    /// el token irían contra una cuenta que ya tiene contraseña. El adaptador vuelve a
    /// comprobarlo sobre la instancia que usa, cuyo sello ata la escritura.
    /// </summary>
    [Fact]
    public async Task El_adaptador_no_borra_ni_emite_token_para_una_cuenta_que_ya_se_activo()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        Guid activada;
        using (var alta = _servicios.CreateScope())
        {
            var usuarios = alta.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            activada = await CrearAsync(usuarios, "ya-activada@x.test", _tenantPropio, Roles.Consulta);
            var cuenta = await usuarios.FindByIdAsync(activada.ToString());
            (await usuarios.AddPasswordAsync(cuenta!, "Contrasena-De-Prueba-1")).Succeeded.Should().BeTrue(
                "premisa: la cuenta deja de estar pendiente");
        }

        using var ambito = _servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        var cuentas = new GestionCuentasUsuarioIdentity(
            sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<PuertaAccesoDatos>(),
            sp.GetRequiredService<DirectorioUsuariosTenant>(),
            sp.GetRequiredService<CaeManagerDbContext>());

        (await cuentas.EliminarAsync(activada, (await cuentas.ObtenerAsync(activada))!.Version)).Error.Should().Be(AutoridadSobreCuentas.YaNoPendiente);
        (await cuentas.GenerarTokenActivacionAsync(activada)).Error.Should().Be(AutoridadSobreCuentas.YaNoPendiente);

        using var comprobacion = _servicios.CreateScope();
        (await comprobacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .FindByIdAsync(activada.ToString())).Should().NotBeNull("la cuenta activada no se borra");
    }

    /// <summary>
    /// SEG-1 (auditoría 2026-10-29): Identity no rota el sello de seguridad al cambiar
    /// roles, y la cookie y el circuito Blazor abiertos conservaban el rol anterior hasta
    /// el tope de 12 h. <c>ProveedorAutenticacionRevalidada</c> y la cookie dan por
    /// caducada una sesión cuyo sello ya no es el de la base
    /// (<c>SignInManager.ValidateSecurityStampAsync</c> compara exactamente esto), así
    /// que la propiedad observable es que el sello persistido cambie con el rol y en la
    /// misma escritura: se relee en un ámbito nuevo, desde PostgreSQL.
    /// </summary>
    [Fact]
    public async Task Cambiar_el_rol_rota_el_sello_de_seguridad_persistido()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        Guid cuentaId;
        string selloAnterior;
        using (var alta = _servicios.CreateScope())
        {
            var usuarios = alta.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            cuentaId = await CrearAsync(usuarios, "cambia-de-rol@x.test", _tenantPropio, Roles.GestorCae);
            var activada = await usuarios.FindByIdAsync(cuentaId.ToString());
            (await usuarios.AddPasswordAsync(activada!, "Contrasena-De-Prueba-1")).Succeeded.Should().BeTrue(
                "premisa: una cuenta activada, la única que puede tener sesión abierta");
            selloAnterior = (await usuarios.FindByIdAsync(cuentaId.ToString()))!.SecurityStamp!;
        }

        using (var ambito = _servicios.CreateScope())
        {
            var cuentas = CrearCuentas(ambito.ServiceProvider);
            var cambio = await cuentas.CambiarRolAsync(cuentaId, Roles.Consulta, (await cuentas.ObtenerAsync(cuentaId))!.Version);
            cambio.Desenlace.Should().Be(DesenlaceCambioRol.Cambiado);
        }

        using var comprobacion = _servicios.CreateScope();
        var releidos = comprobacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = await releidos.FindByIdAsync(cuentaId.ToString());
        (await releidos.GetRolesAsync(cuenta!)).Should().Equal(Roles.Consulta);
        cuenta!.SecurityStamp.Should().NotBe(selloAnterior,
            "con el sello anterior la sesión abierta seguiría valiendo con el rol GestorCae");
    }

    /// <summary>
    /// La cuenta que entró por SSO y espera rol (pestaña «Pendientes» de /roles) sí puede
    /// tener una sesión abierta sin rol: asignárselo también rota el sello.
    /// </summary>
    [Fact]
    public async Task Asignar_rol_a_una_cuenta_SSO_sin_rol_rota_el_sello_de_seguridad_persistido()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        Guid cuentaId;
        string selloAnterior;
        using (var alta = _servicios.CreateScope())
        {
            var usuarios = alta.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var usuario = new ApplicationUser
            {
                UserName = "sso-sin-rol@x.test",
                Email = "sso-sin-rol@x.test",
                NombreCompleto = "SSO sin rol",
                TenantId = _tenantPropio,
            };
            (await usuarios.CreateAsync(usuario)).Succeeded.Should().BeTrue();
            (await usuarios.AddLoginAsync(usuario, new UserLoginInfo("Microsoft", "sso-sin-rol", "Microsoft"))).Succeeded
                .Should().BeTrue("premisa: acceso externo, así que puede tener sesión sin contraseña");
            cuentaId = usuario.Id;
            selloAnterior = (await usuarios.FindByIdAsync(cuentaId.ToString()))!.SecurityStamp!;
        }

        using (var ambito = _servicios.CreateScope())
        {
            var cuentas = CrearCuentas(ambito.ServiceProvider);
            (await cuentas.AsignarRolAsync(cuentaId, Roles.Consulta, (await cuentas.ObtenerAsync(cuentaId))!.Version))
                .EsExitoso.Should().BeTrue();
        }

        using var comprobacion = _servicios.CreateScope();
        var releidos = comprobacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = await releidos.FindByIdAsync(cuentaId.ToString());
        (await releidos.GetRolesAsync(cuenta!)).Should().Equal(Roles.Consulta);
        cuenta!.SecurityStamp.Should().NotBe(selloAnterior);
    }

    /// <summary>
    /// Revisión Codex del incremento: el enlace de activación lleva el sello con el que se
    /// emitió. Una cuenta pendiente no puede tener sesión, así que cambiarle el rol no rota
    /// el sello y el enlace ya enviado sigue valiendo.
    /// </summary>
    [Fact]
    public async Task Cambiar_el_rol_de_una_cuenta_pendiente_no_invalida_su_enlace_de_activacion()
    {
        using var ambitoTenant = AmbitoTenantExplicito.Establecer(_tenantPropio);
        Guid cuentaId;
        using (var alta = _servicios.CreateScope())
            cuentaId = await CrearAsync(alta.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                "pendiente-cambia-de-rol@x.test", _tenantPropio, Roles.GestorCae);

        string token;
        using (var emision = _servicios.CreateScope())
        {
            var generado = await CrearCuentas(emision.ServiceProvider).GenerarTokenActivacionAsync(cuentaId);
            generado.EsExitoso.Should().BeTrue();
            // El puerto lo devuelve en Base64Url para el enlace; Identity verifica el token en claro.
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(generado.Valor.TokenCodificado));
        }

        using (var ambito = _servicios.CreateScope())
        {
            var cuentas = CrearCuentas(ambito.ServiceProvider);
            (await cuentas.CambiarRolAsync(cuentaId, Roles.Consulta, (await cuentas.ObtenerAsync(cuentaId))!.Version))
                .Desenlace.Should().Be(DesenlaceCambioRol.Cambiado);
        }

        using var comprobacion = _servicios.CreateScope();
        var releidos = comprobacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = await releidos.FindByIdAsync(cuentaId.ToString());
        (await releidos.GetRolesAsync(cuenta!)).Should().Equal(Roles.Consulta);
        (await releidos.VerifyUserTokenAsync(cuenta!, releidos.Options.Tokens.PasswordResetTokenProvider,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token)).Should().BeTrue(
            "el enlace ya enviado tiene que seguir activando la cuenta");
    }

    private static GestionCuentasUsuarioIdentity CrearCuentas(IServiceProvider sp) => new(
        sp.GetRequiredService<UserManager<ApplicationUser>>(),
        sp.GetRequiredService<PuertaAccesoDatos>(),
        sp.GetRequiredService<DirectorioUsuariosTenant>(),
        sp.GetRequiredService<CaeManagerDbContext>());

    private static PaginaUsuarios CrearPagina(
        IServiceProvider servicios, Guid actorId, bool esAdministrador, EmailServiceEspia? emailService = null)
    {
        var pagina = new PaginaUsuarios();

        EscribirPropiedadInyectada(pagina, "PuertaAccesoDatos", servicios.GetRequiredService<PuertaAccesoDatos>());
        EscribirPropiedadInyectada(pagina, "DirectorioUsuarios", servicios.GetRequiredService<DirectorioUsuariosTenant>());
        EscribirPropiedadInyectada(pagina, "ToastService", new ToastService());
        EscribirPropiedadInyectada(pagina, "Logger", NullLogger<PaginaUsuarios>.Instance);
        EscribirPropiedadInyectada(pagina, "AuthenticationStateProvider", new AutenticacionFalsa(actorId, esAdministrador));
        EscribirPropiedadInyectada(pagina, "EmailService", emailService ?? new EmailServiceEspia());
        // El tope del envío del correo se arma con este reloj: sin él el envío fallaría antes de llamar al servicio y el espía quedaría en 0.
        EscribirPropiedadInyectada(pagina, "Reloj", TimeProvider.System);
        EscribirPropiedadInyectada(pagina, "NavigationManager", new NavigationManagerFalsa());
        // Con URL pública configurada: sin ella la página no emite ningún enlace y la
        // frontera de tenant, que es lo que estos tests observan, ni se llegaría a ejercer.
        EscribirPropiedadInyectada(pagina, "EnlacesPublicos", new EnlacesPublicos(
            Options.Create(new SmtpEmailOptions { UrlBasePublica = "https://cuentas.example/" }),
            new HostingEnvironment { EnvironmentName = "Production" },
            NullLogger<EnlacesPublicos>.Instance));
        // Los Commands de cuentas con sus handlers reales. El actor opera en su
        // Tenant de origen, así que la regla de roles reservados no interviene y
        // la frontera de tenant es la única barrera que estos tests observan.
        var cuentas = new GestionCuentasUsuarioIdentity(
            servicios.GetRequiredService<UserManager<ApplicationUser>>(),
            servicios.GetRequiredService<PuertaAccesoDatos>(),
            servicios.GetRequiredService<DirectorioUsuariosTenant>(),
            servicios.GetRequiredService<CaeManagerDbContext>());
        var tenantActual = servicios.GetRequiredService<ITenantActual>();
        var administrador = new AdministradorEnSuTenant(actorId, tenantActual);
        EscribirPropiedadInyectada(pagina, "Mediator",
            new MediatorDeCuentas(cuentas, administrador, tenantActual,
                new CaeManager.Infrastructure.Operaciones.CatalogoIncorporacionCartera(
                    servicios.GetRequiredService<CaeManagerDbContext>(), administrador),
                servicios.GetRequiredService<DirectorioUsuariosTenant>()));

        return pagina;
    }

    private static async Task<Guid> CrearAsync(
        UserManager<ApplicationUser> userManager, string email, Guid tenantId, string rol)
    {
        var usuario = new ApplicationUser
        {
            UserName = email,
            Email = email,
            NombreCompleto = email,
            TenantId = tenantId,
        };

        (await userManager.CreateAsync(usuario)).Succeeded.Should().BeTrue();
        (await userManager.AddToRoleAsync(usuario, rol)).Succeeded.Should().BeTrue();

        return usuario.Id;
    }

    // ── Reflexión: los tres métodos bajo prueba son privados en la página, a
    // propósito (no exponen ninguna API que no sea el propio marcado Razor).
    // Invocarlos así ejercita el código de producción tal cual, sin bUnit y
    // sin necesitar un RenderHandle real — ninguno de los tres llama a
    // StateHasChanged.

    private static void EscribirPropiedadInyectada(object instancia, string nombre, object? valor) =>
        (instancia.GetType().GetProperty(nombre, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró la propiedad inyectada '{nombre}'."))
            .SetValue(instancia, valor);

    private static void EscribirCampoPrivado(object instancia, string nombre, object? valor) =>
        (instancia.GetType().GetField(nombre, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró el campo '{nombre}'."))
            .SetValue(instancia, valor);

    private static T LeerCampoPrivado<T>(object instancia, string nombre) =>
        (T)(instancia.GetType().GetField(nombre, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró el campo '{nombre}'."))
            .GetValue(instancia)!;

    private static async Task InvocarAsync(object instancia, string metodo, params object?[] argumentos)
    {
        var mi = instancia.GetType().GetMethod(metodo, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró el método '{metodo}'.");
        await (Task)mi.Invoke(instancia, argumentos)!;
    }

    /// <summary>
    /// Si el guardián bajo prueba falta (mutación, o el hallazgo reaparece), el
    /// camino de ÉXITO de la operación llega a <c>CargarAsync</c>, que llama a
    /// <c>StateHasChanged</c>: sin un <c>RenderHandle</c> real —la página no se
    /// renderiza aquí a propósito, ver la cabecera de esta clase— esa llamada
    /// lanza <see cref="InvalidOperationException"/>. Es una limitación del
    /// arnés, no la propiedad bajo prueba: para cuando lanza, la escritura
    /// sobre la cuenta ajena ya ocurrió, y son las aserciones posteriores a
    /// esta llamada las que tienen que fallar, no esta excepción.
    /// </summary>
    private static async Task InvocarToleraRecargaSinRendererAsync(object instancia, string metodo, params object?[] argumentos)
    {
        try
        {
            await InvocarAsync(instancia, metodo, argumentos);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("render handle", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>
    /// Cuenta cuántas veces se intentó enviar, sin tocar red de verdad: si el
    /// ataque llegara a disparar el envío, sería la prueba de que la frontera
    /// de tenant falló antes de la escritura, no solo antes del correo.
    /// </summary>
    private sealed class EmailServiceEspia(Func<Task>? alPrimerEnvio = null) : IEmailService
    {
        public List<string> Destinatarios { get; } = [];
        public int Llamadas => Destinatarios.Count;

        public async Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo, string? responderA = null, CancellationToken cancellationToken = default)
        {
            Destinatarios.Add(destinatarioEmail);
            if (Llamadas == 1 && alPrimerEnvio is not null)
                await alPrimerEnvio();
            return Result.Exito();
        }
    }

    private sealed class NavigationManagerFalsa : NavigationManager
    {
        public NavigationManagerFalsa() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
        }
    }

    /// <summary>Un Administrador que opera en su Tenant de origen.</summary>
    private sealed class AdministradorEnSuTenant(Guid actorId, ITenantActual tenantActual) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(actorId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Roles.Administrador);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(tenantActual.TenantId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    /// <summary>
    /// Las peticiones de cuentas que la página envía, a sus handlers reales. Sin
    /// pipeline de MediatR: lo que se prueba es la regla de propiedad del handler
    /// sobre la base real, no los behaviors.
    /// </summary>
    private sealed class MediatorDeCuentas(
        IGestionCuentasUsuario cuentas, ICurrentUserService actor, ITenantActual tenantActual,
        CaeManager.Application.Operaciones.ICatalogoIncorporacionCartera catalogo, DirectorioUsuariosTenant directorio) : IMediator
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object respuesta = request switch
            {
                ObtenerCuentaUsuarioQuery q => await new ObtenerCuentaUsuarioQueryHandler(cuentas, actor).Handle(q, cancellationToken),
                EditarUsuarioCommand c => await new EditarUsuarioCommandHandler(cuentas, actor, tenantActual, new TransaccionDirecta(), new AsignacionAutomaticaInerte(), new OtroAdministradorSiempre(), new SinBloqueoCartera()).Handle(c, cancellationToken),
                CambiarActivacionUsuarioCommand c => await new CambiarActivacionUsuarioCommandHandler(
                    cuentas, actor, tenantActual, new TransaccionDirecta(), new SinBloqueoCartera(), catalogo, directorio, directorio,
                    new OtroAdministradorSiempre(), new AvisoSinGestorCaeAnotado(), CaeManager.IntegrationTests.OutboundTenantTecAbierto.Instancia, CaeManager.IntegrationTests.ResponsabilidadInboundSinCarteras.Instancia).Handle(c, cancellationToken),
                EliminarUsuarioPendienteCommand c => await new EliminarUsuarioPendienteCommandHandler(
                    cuentas, actor, tenantActual, new TransaccionDirecta(), new OtroAdministradorSiempre(), new SinBloqueoCartera()).Handle(c, cancellationToken),
                GenerarActivacionUsuarioCommand c => await new GenerarActivacionUsuarioCommandHandler(cuentas, actor, tenantActual).Handle(c, cancellationToken),
                CorregirCorreoCuentaPendienteCommand c => await new CorregirCorreoCuentaPendienteCommandHandler(cuentas, actor, tenantActual).Handle(c, cancellationToken),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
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

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class AutenticacionFalsa(Guid usuarioId, bool esAdministrador) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, usuarioId.ToString()) };
            if (esAdministrador)
                claims.Add(new Claim(ClaimTypes.Role, Roles.Administrador));

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "prueba"));
            return Task.FromResult(new AuthenticationState(principal));
        }
    }

    /// <summary>Para el mediador de esta pantalla, que no abre transacción: ejecuta la operación tal cual.</summary>
    private sealed class TransaccionDirecta : ITransaccionDeComando
    {
        public Task<Domain.Common.Result> EjecutarAsync(
            Func<CancellationToken, Task<Domain.Common.Result>> operacion, CancellationToken cancellationToken = default) =>
            operacion(cancellationToken);
    }

    private sealed class SinBloqueoCartera : CaeManager.Application.Clientes.IBloqueoCarteraUsuario
    {
        public Task BloquearExclusivoAsync(Guid usuarioId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task BloquearCompartidoAsync(IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>
    /// La regla del último Administrador, sin candado: este mediador no abre transacción. Aquí
    /// siempre hay otro Administrador; la regla se prueba en <c>UltimoAdministradorBajoRuntimeTests</c>.
    /// </summary>
    private sealed class OtroAdministradorSiempre : CaeManager.Application.Usuarios.IAdministradoresDelTenant
    {
        public Task BloquearAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EsElUltimoAdministradorAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }
}
