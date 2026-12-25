using System.Security.Claims;
using System.Text.Encodings.Web;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Autenticacion;

/// <summary>
/// <c>ExtensionAuthenticationHandler</c> contra Identity de verdad.
///
/// <para>
/// <b>Qué protege esto y por qué no vale probarlo más arriba.</b> El handler
/// existe precisamente para NO parecerse a
/// <c>ApiKeyAuthenticationHandler</c>, que fija <c>Roles.Consulta</c> y por
/// tanto concede acceso total al tenant sin restricción de cartera. Si alguien
/// "simplificara" este handler copiando aquel, el token de un GestorCae
/// pasaría a ver todos los documentos del tenant desde el portátil donde vive.
/// Ningún test de Application o de Web observa eso: el rol se decide aquí, al
/// construir el principal, y solo un <c>UserManager</c> real con roles reales
/// puede distinguir "el rol del usuario" de "un rol fijo que se le parece".
/// </para>
///
/// <para>
/// Las tres vías de rechazo —stamp, bloqueo y activación pendiente— se prueban
/// una a una porque las tres fallan hacia el lado caro: sin ellas el token
/// sigue autenticando y no hay ningún síntoma visible.
/// </para>
/// </summary>
public class AutenticacionDeExtensionTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly IDataProtectionProvider _protector = new EphemeralDataProtectionProvider();
    private ServiceProvider _servicios = null!;
    private Guid _tenant;

    public async Task InitializeAsync()
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton(_protector);
        servicios.AddSingleton<ITenantActual>(new TenantActualFijo());
        servicios.AddScoped<PuertaAccesoDatos>();

        servicios.AddDbContext<CaeManagerDbContext>(opciones => opciones
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL")));

        servicios.AddScoped<ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<IGeneracionPoliticaExtension, GeneracionPoliticaExtension>();

        // La factory REAL, la misma que registra Program.cs — mismo criterio
        // que ClaimDeActivacionDeCuentaTests: sustituirla sería probar el test.
        servicios.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            .AddClaimsPrincipalFactory<TenantClaimsPrincipalFactory>();

        _servicios = servicios.BuildServiceProvider();

        using var ambito = _servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await contexto.Database.MigrateAsync();

        var tenant = new Tenant("Tenant de prueba");
        contexto.Tenants.Add(tenant);
        await contexto.SaveChangesAsync();
        _tenant = tenant.Id;

        var roleManager = ambito.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var rol in Roles.Todos)
            await roleManager.CreateAsync(new IdentityRole<Guid>(rol));

        await FijarPlazoAsync(_tenant, ParametroSistema.MinutosInactividadSesionPorDefecto);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// #2294: sin fila de ajustes visible para el Tenant propietario de la cuenta no hay generación que comparar, y el
    /// token se rechaza. No vale por la generación 0: una fila invisible no debe confundirse con una inexistente.
    /// </summary>
    [Fact]
    public async Task Sin_fila_de_ajustes_del_Tenant_propietario_el_token_se_rechaza()
    {
        Guid sinAjustes;
        using (var ambito = _servicios.CreateScope())
        {
            var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var otro = new Tenant("Tenant sin fila de ajustes");
            contexto.Tenants.Add(otro);
            await contexto.SaveChangesAsync();
            sinAjustes = otro.Id;
        }
        var cuenta = await CrearUsuarioAsync("sin-ajustes@x.test", Roles.GestorCae, tenant: sinAjustes);

        using (var ambito = _servicios.CreateScope())
            (await ambito.ServiceProvider.GetRequiredService<IGeneracionPoliticaExtension>().LeerAsync(sinAjustes)).Should().BeNull();

        var token = TokenSesionExtension.Proteger(
            _protector, cuenta.Id, cuenta.SecurityStamp!, Guid.NewGuid(),
            new MarcasSesionOrigen(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(30)), 0);
        var resultado = await AutenticarAsync(token);
        resultado.Succeeded.Should().BeFalse();
        resultado.Failure!.Message.Should().Be("Token inválido o caducado.");
    }

    [Fact]
    public async Task Un_token_recien_emitido_trae_el_rol_y_el_tenant_reales_del_usuario()
    {
        var usuario = await CrearUsuarioAsync("gestor@x.test", Roles.GestorCae);
        var resultado = await AutenticarAsync(await EmitirAsync(usuario));

        resultado.Succeeded.Should().BeTrue();

        // El corazón del incremento: GestorCae, NO Consulta. Con Consulta,
        // IAlcanceDatosService.TieneAccesoTotalAsync devuelve true y la
        // extensión vería el tenant entero en vez de la cartera del gestor.
        resultado.Principal!.IsInRole(Roles.GestorCae).Should().BeTrue();
        resultado.Principal.IsInRole(Roles.Consulta).Should().BeFalse();

        resultado.Principal.FindFirst(TenantClaimsPrincipalFactory.TipoClaimTenantId)!.Value
            .Should().Be(_tenant.ToString());
        resultado.Principal.FindFirst(ClaimTypes.NameIdentifier)!.Value
            .Should().Be(usuario.Id.ToString(), "ICurrentUserService resuelve el usuario por este claim");
    }

    [Fact]
    public async Task La_identidad_no_se_hace_pasar_por_una_sesion_de_cookie()
    {
        var usuario = await CrearUsuarioAsync("marca@x.test", Roles.CoordinadorCae);
        var resultado = await AutenticarAsync(await EmitirAsync(usuario));

        var identidad = (ClaimsIdentity)resultado.Principal!.Identity!;
        identidad.AuthenticationType.Should().Be(ExtensionAuthenticationSchemeOptions.NombreEsquema);
        identidad.AuthenticationType.Should().NotBe(IdentityConstants.ApplicationScheme);

        // Y el RoleClaimType sobrevive a rehacer la identidad. Si se perdiera,
        // IsInRole devolvería false para todo el mundo y la extensión se
        // quedaría sin autorización EN SILENCIO, que es peor que romperse.
        identidad.RoleClaimType.Should().Be(ClaimTypes.Role);
        resultado.Principal.IsInRole(Roles.CoordinadorCae).Should().BeTrue();
    }

    [Fact]
    public async Task Invalidar_el_security_stamp_revoca_los_tokens_ya_emitidos()
    {
        var usuario = await CrearUsuarioAsync("revocado@x.test", Roles.GestorCae);
        var token = await EmitirAsync(usuario);

        (await AutenticarAsync(token)).Succeeded.Should().BeTrue("el token vale antes de revocar");

        using (var ambito = _servicios.CreateScope())
        {
            var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var recargado = await userManager.FindByIdAsync(usuario.Id.ToString());
            (await userManager.UpdateSecurityStampAsync(recargado!)).Succeeded.Should().BeTrue();
        }

        (await AutenticarAsync(token)).Succeeded.Should().BeFalse(
            "cambiar el stamp es la única vía de revocación de un token sin estado");
    }

    [Fact]
    public async Task Una_cuenta_bloqueada_no_autentica()
    {
        var usuario = await CrearUsuarioAsync("bloqueado@x.test", Roles.GestorCae);
        var token = await EmitirAsync(usuario);

        using (var ambito = _servicios.CreateScope())
        {
            var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var recargado = await userManager.FindByIdAsync(usuario.Id.ToString());
            await userManager.SetLockoutEnabledAsync(recargado!, true);
            await userManager.SetLockoutEndDateAsync(recargado!, DateTimeOffset.UtcNow.AddHours(1));
        }

        // Identity NO toca el security stamp al bloquear: sin la comprobación
        // explícita del handler, el bloqueo no surtiría efecto hasta que el
        // token caducara solo.
        (await AutenticarAsync(token)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Una_cuenta_a_medio_activar_no_autentica()
    {
        var usuario = await CrearUsuarioAsync(
            "temporal@x.test", Roles.GestorCae, debeCambiarContrasena: true);

        (await AutenticarAsync(await EmitirAsync(usuario))).Succeeded.Should().BeFalse(
            "la extensión no puede ser la puerta que se salta lo que la UI exige en cada navegación");
    }

    [Fact]
    public async Task Un_token_manipulado_no_autentica()
    {
        var usuario = await CrearUsuarioAsync("manipulado@x.test", Roles.GestorCae);
        var token = await EmitirAsync(usuario);

        var alterado = token[..^2] + (token.EndsWith("aa", StringComparison.Ordinal) ? "bb" : "aa");

        (await AutenticarAsync(alterado)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task El_token_de_otro_proposito_no_sirve()
    {
        var usuario = await CrearUsuarioAsync("proposito@x.test", Roles.GestorCae);

        // Mismo contenido, protector distinto: si el handler no fijara el
        // propósito, cualquier token de otra parte del sistema valdría aquí.
        var ajeno = _protector.CreateProtector("CaeManager.OtroProposito.v1")
            .ToTimeLimitedDataProtector()
            .Protect($"{usuario.Id:N}|{usuario.SecurityStamp}", TimeSpan.FromHours(1));

        (await AutenticarAsync(ajeno)).Succeeded.Should().BeFalse();
    }

    /// <summary>
    /// Issue #1891 (ASVS 4.0.3 V3.3.2): el token cae con la inactividad de su sesión de origen, y el plazo es el que
    /// la fábrica real lee de la base para el Tenant propietario de la cuenta, no el de otro Tenant.
    /// </summary>
    [Fact]
    public async Task El_token_cae_con_el_plazo_de_inactividad_del_Tenant_propietario()
    {
        Guid otroTenant;
        using (var ambito = _servicios.CreateScope())
        {
            var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var otro = new Tenant("Tenant con plazo largo");
            contexto.Tenants.Add(otro);
            await contexto.SaveChangesAsync();
            otroTenant = otro.Id;
        }
        await FijarPlazoAsync(_tenant, minutos: 5);
        await FijarPlazoAsync(otroTenant, minutos: 30);

        var corto = await CrearUsuarioAsync("plazo-corto@x.test", Roles.GestorCae);
        var largo = await CrearUsuarioAsync("plazo-largo@x.test", Roles.GestorCae, tenant: otroTenant);
        var ahora = DateTimeOffset.UtcNow;

        (await AutenticarAsync(await EmitirAsync(corto, ultimaInteraccion: ahora.AddMinutes(-4)))).Succeeded.Should().BeTrue(
            "dentro de los 5 minutos de su Tenant propietario");
        (await AutenticarAsync(await EmitirAsync(corto, ultimaInteraccion: ahora.AddMinutes(-6)))).Succeeded.Should().BeFalse(
            "seis minutos sin interacción vencen la sesión de origen con el plazo de su Tenant propietario");
        (await AutenticarAsync(await EmitirAsync(largo, ultimaInteraccion: ahora.AddMinutes(-6)))).Succeeded.Should().BeTrue(
            "la cuenta del otro Tenant se rige por su propio plazo de 30 minutos");
    }

    /// <summary>
    /// #2294 (decisión del 2026-11-16): acortar el plazo de inactividad sube la generación de la política de la
    /// extensión del Tenant propietario, y el token emitido antes queda vencido para siempre, también cuando el plazo
    /// vuelve a ampliarse. El de la generación nueva vale, y el de otro Tenant propietario no se ve afectado. Contra la
    /// base real: la generación se lee con el lector de producción en el ámbito del Tenant propietario de la cuenta.
    /// </summary>
    [Fact]
    public async Task Subir_la_generacion_de_la_politica_vence_para_siempre_los_tokens_emitidos_antes()
    {
        Guid otroTenant;
        using (var ambito = _servicios.CreateScope())
        {
            var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var otro = new Tenant("Tenant que no cambia su ajuste");
            contexto.Tenants.Add(otro);
            await contexto.SaveChangesAsync();
            otroTenant = otro.Id;
        }
        await FijarPlazoAsync(_tenant, minutos: 20);
        await FijarPlazoAsync(otroTenant, minutos: 20);

        var cuenta = await CrearUsuarioAsync("generacion@x.test", Roles.GestorCae);
        var delOtro = await CrearUsuarioAsync("generacion-otro@x.test", Roles.GestorCae, tenant: otroTenant);
        var anterior = await EmitirAsync(cuenta);
        var tokenDelOtro = await EmitirAsync(delOtro);
        (await AutenticarAsync(anterior)).Succeeded.Should().BeTrue("control positivo: es de la generación vigente");

        await CambiarPlazoAsync(_tenant, minutos: 10);
        var tras = await AutenticarAsync(anterior);
        tras.Succeeded.Should().BeFalse("acortar el plazo sube la generación y el token es de la anterior");
        tras.Failure!.Message.Should().Be("Token inválido o caducado.");

        await CambiarPlazoAsync(_tenant, minutos: 20);
        (await AutenticarAsync(anterior)).Succeeded.Should().BeFalse("volver a ampliar el plazo no revive el token");
        (await AutenticarAsync(await EmitirAsync(cuenta))).Succeeded.Should().BeTrue("el token de la generación vigente vale");
        (await AutenticarAsync(tokenDelOtro)).Succeeded.Should().BeTrue("la generación de otro Tenant propietario no se mueve");
    }

    /// <summary>
    /// La misma secuencia que <c>ActualizarSeguridadAccesoCommandHandler</c>, con el repositorio y la transacción reales:
    /// la base sube la generación si el plazo nuevo acorta el confirmado, y después se guarda el plazo.
    /// </summary>
    private async Task CambiarPlazoAsync(Guid tenant, int minutos)
    {
        using var ambito = _servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var repositorio = new CaeManager.Infrastructure.Persistence.Repositories.ParametroSistemaRepository(contexto);
        using (AmbitoTenantExplicito.Establecer(tenant))
        {
            var resultado = await new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                (await repositorio.SubirGeneracionPoliticaExtensionSiAcortaAsync(minutos, ct)).Should().BeTrue();
                var parametros = await repositorio.ObtenerAsync(ct);
                parametros.ActualizarSeguridadAcceso(minutos, exigeSegundoFactorTodosLosPerfiles: false);
                await contexto.SaveChangesAsync(ct);
                return CaeManager.Domain.Common.Result.Exito();
            });
            resultado.EsExitoso.Should().BeTrue();
        }
    }

    /// <summary>
    /// Crea la fila de ajustes del Tenant con el plazo dado, o la ajusta si ya existe. Toda alta de Tenant la crea, y sin
    /// ella el lector de la política rechaza la credencial (#2294).
    /// </summary>
    private async Task FijarPlazoAsync(Guid tenant, int minutos)
    {
        using var ambito = _servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        using (AmbitoTenantExplicito.Establecer(tenant))
        {
            var parametros = await contexto.ParametrosSistema.SingleOrDefaultAsync(p => p.TenantId == tenant);
            if (parametros is null)
            {
                parametros = new ParametroSistema(30, 15);
                contexto.ParametrosSistema.Add(parametros);
                // Este contexto no lleva TenantSelladoInterceptor: como en ClaimDeActivacionDeCuentaTests, se sella a mano.
                contexto.Entry(parametros).Property(p => p.TenantId).CurrentValue = tenant;
            }
            parametros.ActualizarSeguridadAcceso(minutos, exigeSegundoFactorTodosLosPerfiles: false);
            await contexto.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Sin_cabecera_el_handler_se_aparta()
    {
        // NoResult, no Fail: la política nombra también el esquema de cookie, y
        // un Fail aquí tumbaría las peticiones legítimas del navegador.
        var resultado = await AutenticarAsync(token: null);

        resultado.None.Should().BeTrue();
        resultado.Failure.Should().BeNull();
    }

    private async Task<ApplicationUser> CrearUsuarioAsync(
        string email, string rol, bool debeCambiarContrasena = false, Guid? tenant = null)
    {
        using var ambito = _servicios.CreateScope();
        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var usuario = new ApplicationUser
        {
            UserName = email,
            Email = email,
            NombreCompleto = email,
            TenantId = tenant ?? _tenant,
            DebeCambiarContrasena = debeCambiarContrasena,
            TwoFactorEnabled = true,
        };

        (await userManager.CreateAsync(usuario)).Succeeded.Should().BeTrue();
        (await userManager.AddToRoleAsync(usuario, rol)).Succeeded.Should().BeTrue();

        return (await userManager.FindByIdAsync(usuario.Id.ToString()))!;
    }

    private async Task<string> EmitirAsync(ApplicationUser usuario, DateTimeOffset? ultimaInteraccion = null)
    {
        var interaccion = ultimaInteraccion ?? DateTimeOffset.UtcNow;

        // Con la generación vigente del Tenant propietario de la cuenta, leída de la base como hace EmisorTokenExtension.
        int generacion;
        using (var ambito = _servicios.CreateScope())
            generacion = (await ambito.ServiceProvider.GetRequiredService<IGeneracionPoliticaExtension>().LeerAsync(usuario.TenantId))!.Generacion;

        return TokenSesionExtension.Proteger(
            _protector, usuario.Id, usuario.SecurityStamp!, Guid.NewGuid(), new MarcasSesionOrigen(interaccion.AddMinutes(-1), interaccion, TimeSpan.FromMinutes(ParametroSistema.MaximoMinutosInactividadSesion)),
            generacion);
    }

    private async Task<AuthenticateResult> AutenticarAsync(string? token)
    {
        using var ambito = _servicios.CreateScope();
        var proveedor = ambito.ServiceProvider;

        var handler = new ExtensionAuthenticationHandler(
            new MonitorFijo(),
            proveedor.GetRequiredService<ILoggerFactory>(),
            UrlEncoder.Default,
            _protector,
            proveedor.GetRequiredService<UserManager<ApplicationUser>>(),
            proveedor.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>(),
            new SesionesExtensionFalsas(),
            new EstadoOperativoActivo(),
            new CaeManager.Web.Services.SesionOrigenExtension(new CaeManager.Web.Services.ActividadSesiones(), TimeProvider.System),
            proveedor.GetRequiredService<IGeneracionPoliticaExtension>());

        var contexto = new DefaultHttpContext { RequestServices = proveedor };
        if (token is not null)
            contexto.Request.Headers.Authorization = $"Extension {token}";

        await handler.InitializeAsync(
            new AuthenticationScheme(
                ExtensionAuthenticationSchemeOptions.NombreEsquema,
                displayName: null,
                typeof(ExtensionAuthenticationHandler)),
            contexto);

        return await handler.AuthenticateAsync();
    }

    private sealed class MonitorFijo : IOptionsMonitor<ExtensionAuthenticationSchemeOptions>
    {
        public ExtensionAuthenticationSchemeOptions CurrentValue { get; } = new();

        public ExtensionAuthenticationSchemeOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ExtensionAuthenticationSchemeOptions, string?> listener) => null;
    }

    private sealed class TenantActualFijo : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }
}

file sealed class EstadoOperativoActivo : CaeManager.Application.Tenants.IEstadoOperativoTenant
{
    public Task<bool> EstaSuspendidoAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(false);
}
