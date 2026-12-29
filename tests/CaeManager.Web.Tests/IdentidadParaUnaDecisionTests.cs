using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un ámbito sin sesión toma el usuario de quien decidió, comprobado en ese momento. Con el <see cref="CurrentUserService"/>,
/// la fábrica de claims e Identity reales sobre SQLite; la RLS se prueba con PostgreSQL en
/// <c>IdentidadParaUnaDecisionBajoRuntimeTests</c>.
/// </summary>
public sealed class IdentidadParaUnaDecisionTests : IAsyncLifetime
{
    private static readonly string[] Tablas =
        ["Tenants", "AspNetUsers", "AspNetRoles", "AspNetUserRoles", "AspNetUserClaims", "AspNetRoleClaims", "ParametrosSistema"];

    private const string Sello = "sello-de-la-prueba";
    private static readonly string HuellaDelSello = HuellaSelloSeguridad.De(Sello);

    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly HttpContextAccessor _http = new();
    private readonly CircuitoDePrueba _circuito = new();
    private ServiceProvider _servicios = null!;
    private Guid _tenant;
    private Guid _otroTenant;

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        servicios.AddScoped<ITenantActual, TenantActual>();
        servicios.AddSingleton<IHttpContextAccessor>(_http);
        servicios.AddSingleton<AuthenticationStateProvider>(_circuito);
        servicios.AddScoped<IClienteActivoSeleccionado, ClienteActivoSeleccionado>();
        servicios.AddScoped<ICurrentUserService, CurrentUserService>();
        servicios.AddSingleton(TimeProvider.System);
        servicios.AddDbContext<CaeManagerDbContext>(o => o.UseSqlite(_conexion));
        servicios.AddScoped<ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<IEstadoOperativoTenant, EstadoOperativoTenant>();
        servicios.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            .AddClaimsPrincipalFactory<TenantClaimsPrincipalFactory>();
        servicios.AddScoped<IdentidadParaUnaDecision>();
        servicios.AddScoped<AperturaIdentidadParaUnaDecision>();
        _servicios = servicios.BuildServiceProvider(validateScopes: true);

        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var guion = db.Database.GenerateCreateScript();
        foreach (var tabla in Tablas)
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await using var orden = _conexion.CreateCommand();
            orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)];
            await orden.ExecuteNonQueryAsync();
        }
        var (propio, otro) = (new Tenant("Tenant propietario de prueba"), new Tenant("Otro Tenant de prueba"));
        db.Tenants.AddRange(propio, otro);
        (_tenant, _otroTenant) = (propio.Id, otro.Id);
        foreach (var rol in Roles.Todos)
            if (!await db.Roles.AnyAsync(r => r.Name == rol))
                db.Roles.Add(new IdentityRole<Guid>(rol) { Id = Guid.NewGuid(), NormalizedName = rol.ToUpperInvariant() });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _servicios.DisposeAsync();
        await _conexion.DisposeAsync();
    }

    private static ClaimsPrincipal UsuarioDelCircuito(Guid id) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], "prueba"));

    [Fact]
    public async Task El_ambito_actua_como_quien_decidio_con_su_rol_de_hoy_y_su_Tenant()
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();
        var usuario = ambito.ServiceProvider.GetRequiredService<ICurrentUserService>();
        (await usuario.ObtenerUsuarioActualIdAsync()).Should().BeNull("control: sin abrirla no hay usuario");

        (await AbrirAsync(ambito, autor)).Should().BeTrue();

        (await usuario.ObtenerUsuarioActualIdAsync()).Should().Be(autor);
        (await usuario.ObtenerTenantOrigenIdAsync()).Should().Be(_tenant);
        (await usuario.ObtenerRolEfectivoAsync()).Should().Be(Roles.GestorCae);
        (await usuario.ObtenerPapelActivoAsync()).Should().Be(PapelActivo.TenantDeOrigen);
        ambito.ServiceProvider.GetRequiredService<ITenantActual>().TenantId.Should().Be(_tenant);
    }

    [Fact]
    public async Task El_rol_es_el_guardado_al_abrirla_y_no_el_que_tenia_al_decidir()
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        await ConAsync(async db =>
        {
            db.UserRoles.RemoveRange(await db.UserRoles.Where(r => r.UserId == autor).ToListAsync());
            db.UserRoles.Add(new() { UserId = autor, RoleId = await db.Roles.Where(r => r.Name == Roles.Consulta).Select(r => r.Id).SingleAsync() });
        });
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();

        (await AbrirAsync(ambito, autor)).Should().BeTrue();

        (await ambito.ServiceProvider.GetRequiredService<ICurrentUserService>().ObtenerRolEfectivoAsync()).Should().Be(Roles.Consulta);
    }

    [Theory]
    [InlineData("no existe")]
    [InlineData("de otro Tenant")]
    [InlineData("desactivada")]
    [InlineData("contraseña pendiente")]
    [InlineData("segundo factor pendiente")]
    [InlineData("segundo factor que exige el Tenant")]
    [InlineData("sin rol")]
    [InlineData("dos roles")]
    [InlineData("Tenant suspendido")]
    public async Task Sin_las_condiciones_de_una_sesion_el_ambito_se_queda_sin_usuario(string caso)
    {
        var autor = caso switch
        {
            "no existe" => Guid.NewGuid(),
            "de otro Tenant" => await CuentaAsync(_otroTenant, Roles.GestorCae),
            "desactivada" => await CuentaAsync(_tenant, Roles.GestorCae, c => c.Desactivar()),
            "contraseña pendiente" => await CuentaAsync(_tenant, Roles.GestorCae, c => c.DebeCambiarContrasena = true),
            "segundo factor pendiente" => await CuentaAsync(_tenant, Roles.Administrador),
            "sin rol" => await CuentaAsync(_tenant, null),
            _ => await CuentaAsync(_tenant, Roles.GestorCae),
        };
        if (caso == "dos roles")
            await ConAsync(async db => db.UserRoles.Add(new()
            {
                UserId = autor,
                RoleId = await db.Roles.Where(r => r.Name == Roles.Consulta).Select(r => r.Id).SingleAsync(),
            }));
        if (caso == "Tenant suspendido")
            await ConAsync(db => db.Tenants.Where(t => t.Id == _tenant)
                .ExecuteUpdateAsync(c => c.SetProperty(t => t.Estado, EstadoTenant.Suspendido)));
        if (caso == "segundo factor que exige el Tenant")
            await ConAsync(db =>
            {
                var ajuste = new ParametroSistema(30, 7);
                ajuste.ActualizarSeguridadAcceso(ParametroSistema.MinutosInactividadSesionPorDefecto, exigeSegundoFactorTodosLosPerfiles: true);
                db.Add(ajuste).Property(p => p.TenantId).CurrentValue = _tenant;
                return Task.CompletedTask;
            });
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();

        (await AbrirAsync(ambito, autor)).Should().BeFalse();

        _circuito.Usuario = UsuarioDelCircuito(Guid.NewGuid());
        var usuario = ambito.ServiceProvider.GetRequiredService<ICurrentUserService>();
        (await usuario.ObtenerUsuarioActualIdAsync()).Should().BeNull();
        (await usuario.ObtenerRolEfectivoAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Fuera_del_Tenant_de_la_decision_no_hay_usuario()
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();
        (await AbrirAsync(ambito, autor)).Should().BeTrue();
        var usuario = ambito.ServiceProvider.GetRequiredService<ICurrentUserService>();

        _circuito.Usuario = UsuarioDelCircuito(Guid.NewGuid());
        using (AmbitoTenantExplicito.Establecer(_otroTenant))
            (await usuario.ObtenerUsuarioActualIdAsync()).Should().BeNull("tampoco se busca en otra fuente");

        (await usuario.ObtenerUsuarioActualIdAsync()).Should().Be(autor, "control: de vuelta en su Tenant, sí");
    }

    [Fact]
    public async Task Dos_decisiones_seguidas_no_comparten_autor()
    {
        var (primero, segundo) = (await CuentaAsync(_tenant, Roles.GestorCae), await CuentaAsync(_tenant, Roles.CoordinadorCae));
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using (var ambito = _servicios.CreateScope())
            (await AbrirAsync(ambito, primero)).Should().BeTrue();

        using var siguiente = _servicios.CreateScope();
        var usuario = siguiente.ServiceProvider.GetRequiredService<ICurrentUserService>();
        (await usuario.ObtenerUsuarioActualIdAsync()).Should().BeNull();
        (await AbrirAsync(siguiente, segundo)).Should().BeTrue();
        (await usuario.ObtenerUsuarioActualIdAsync()).Should().Be(segundo);
        (await usuario.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_mismo_ambito_de_servicios_no_la_pide_dos_veces(bool primeraConcedida)
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();
        (await AbrirAsync(ambito, primeraConcedida ? autor : Guid.NewGuid())).Should().Be(primeraConcedida);

        var otraVez = () => AbrirAsync(ambito, autor);

        await otraVez.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Una_peticion_anonima_tampoco_la_abre()
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        _http.HttpContext = new DefaultHttpContext();
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();

        var abrir = () => AbrirAsync(ambito, autor);

        await abrir.Should().ThrowAsync<InvalidOperationException>();
        (await ambito.ServiceProvider.GetRequiredService<ICurrentUserService>().ObtenerUsuarioActualIdAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Nunca_sustituye_al_usuario_de_una_peticion()
    {
        var (deLaPeticion, autor) = (await CuentaAsync(_tenant, Roles.Consulta), await CuentaAsync(_tenant, Roles.GestorCae));
        _http.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, deLaPeticion.ToString())], "prueba")),
        };
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();

        var abrir = () => AbrirAsync(ambito, autor);

        await abrir.Should().ThrowAsync<InvalidOperationException>();
        (await ambito.ServiceProvider.GetRequiredService<ICurrentUserService>().ObtenerUsuarioActualIdAsync()).Should().Be(deLaPeticion);
    }

    [Fact]
    public async Task Nunca_sustituye_al_usuario_de_un_circuito_sin_peticion()
    {
        var (delCircuito, autor) = (await CuentaAsync(_tenant, Roles.Consulta), await CuentaAsync(_tenant, Roles.GestorCae));
        _circuito.Usuario = UsuarioDelCircuito(delCircuito);
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();

        var abrir = () => AbrirAsync(ambito, autor);

        await abrir.Should().ThrowAsync<InvalidOperationException>();
        ambito.ServiceProvider.GetRequiredService<IdentidadParaUnaDecision>().Pedida.Should().BeFalse();
        (await ambito.ServiceProvider.GetRequiredService<ICurrentUserService>().ObtenerUsuarioActualIdAsync()).Should().Be(delCircuito);
    }

    [Fact]
    public async Task Con_una_transaccion_empezada_no_se_abre()
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();
        var abrir = () => AbrirAsync(ambito, autor);

        await using (await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Database.BeginTransactionAsync())
            await abrir.Should().ThrowAsync<InvalidOperationException>();

        (await abrir()).Should().BeTrue("control: acabada la transacción, sí");
    }

    [Fact]
    public async Task El_bloqueo_por_contrasenas_fallidas_no_la_impide_igual_que_no_corta_una_sesion()
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae, c => c.LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(15));
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();

        (await AbrirAsync(ambito, autor)).Should().BeTrue();
    }

    [Fact]
    public async Task Sin_el_Tenant_de_la_decision_no_se_abre()
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        using var ambito = _servicios.CreateScope();

        var abrir = () => AbrirAsync(ambito, autor);

        await abrir.Should().ThrowAsync<InvalidOperationException>();
    }

    private static Task<bool> AbrirAsync(IServiceScope ambito, Guid autor) => AbrirAsync(ambito, autor, HuellaDelSello);

    private static Task<bool> AbrirAsync(IServiceScope ambito, Guid autor, string? huellaSello) =>
        ambito.ServiceProvider.GetRequiredService<AperturaIdentidadParaUnaDecision>()
            .AbrirAsync(autor, huellaSello, CancellationToken.None);

    [Theory]
    [InlineData("decisión sin sello")]
    [InlineData("sello cambiado")]
    [InlineData("cuenta sin sello")]
    public async Task Sin_el_sello_de_la_sesion_que_decidio_no_se_abre(string caso)
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        if (caso != "decisión sin sello")
            await ConAsync(async db => (await db.Users.SingleAsync(u => u.Id == autor)).SecurityStamp =
                caso == "sello cambiado" ? "otro-sello" : null);
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();

        (await AbrirAsync(ambito, autor, caso == "decisión sin sello" ? null : HuellaDelSello)).Should().BeFalse();

        (await ambito.ServiceProvider.GetRequiredService<ICurrentUserService>().ObtenerUsuarioActualIdAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData(Sello)]
    [InlineData(null)]
    public async Task La_huella_de_la_sesion_sale_de_su_claim_y_no_de_la_cuenta(string? selloDeLaSesion)
    {
        var autor = await CuentaAsync(_tenant, Roles.GestorCae);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, autor.ToString()) };
        if (selloDeLaSesion is not null)
            claims.Add(new(new ClaimsIdentityOptions().SecurityStampClaimType, selloDeLaSesion));
        _circuito.Usuario = new ClaimsPrincipal(new ClaimsIdentity(claims, "prueba"));
        await ConAsync(async db => (await db.Users.SingleAsync(u => u.Id == autor)).SecurityStamp = "rotado-despues");
        using var ambito = _servicios.CreateScope();

        var huella = await ambito.ServiceProvider.GetRequiredService<ICurrentUserService>().ObtenerHuellaSelloDeLaSesionAsync();

        huella.Should().Be(selloDeLaSesion is null ? null : HuellaDelSello);
    }

    private async Task<Guid> CuentaAsync(Guid tenant, string? rol, Action<ApplicationUser>? preparar = null)
    {
        var correo = $"{Guid.NewGuid():N}@decision.local";
        var cuenta = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = correo,
            NormalizedUserName = correo.ToUpperInvariant(),
            Email = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString(),
            TenantId = tenant,
        };
        preparar?.Invoke(cuenta);
        // Desactivar rota el sello: se deja el de siempre para que cada caso mida su condición y no el sello.
        cuenta.SecurityStamp = Sello;
        await ConAsync(async db =>
        {
            db.Users.Add(cuenta);
            if (rol is not null)
                db.UserRoles.Add(new() { UserId = cuenta.Id, RoleId = await db.Roles.Where(r => r.Name == rol).Select(r => r.Id).SingleAsync() });
        });
        return cuenta.Id;
    }

    private async Task ConAsync(Func<CaeManagerDbContext, Task> cambio)
    {
        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await cambio(db);
        await db.SaveChangesAsync();
    }

    /// <summary>Sin <see cref="Usuario"/>, como fuera de un circuito: el proveedor de Blazor lanza.</summary>
    private sealed class CircuitoDePrueba : AuthenticationStateProvider
    {
        public ClaimsPrincipal? Usuario { get; set; }

        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Usuario is { } usuario ? Task.FromResult(new AuthenticationState(usuario)) : throw new InvalidOperationException();
    }
}
