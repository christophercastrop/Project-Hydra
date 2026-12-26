using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Durante la identificación todavía no hay Tenant: los claims, los accesos externos y los tokens de la cuenta se leen y se
/// guardan en el Tenant de la propia cuenta, igual que ya se hacía con la cuenta y sus roles. Usa el <c>UserManager</c>, el
/// <see cref="AlmacenUsuarios"/> y el <see cref="RegistroUltimoPasoTotpPostgres"/> reales; el observador anota qué Tenant
/// había en el contexto en cada orden que toca esas tablas.
/// </summary>
public class DatosDeCuentaEnSuTenantTests : IAsyncLifetime
{
    private static readonly UserLoginInfo Microsoft365 = new("Microsoft", "clave-de-la-persona", "Microsoft");

    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly TenantDeSesion _tenantDeSesion = new();
    private readonly Observador _observador;
    private readonly Guid _tenant = Guid.NewGuid();
    private ServiceProvider _servicios = null!;
    private Guid _cuentaId;
    private string _clave = null!;
    private string _codigoRecuperacion = null!;

    public DatosDeCuentaEnSuTenantTests() => _observador = new Observador(_tenantDeSesion);

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // En PostgreSQL es una función de la base; aquí basta con lo que devuelve.
        _conexion.CreateFunction("app_tenant_de_cuenta", (string _) => _tenant.ToString().ToUpperInvariant());

        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        servicios.AddSingleton<ITenantActual>(_tenantDeSesion);
        servicios.AddSingleton(TimeProvider.System);
        servicios.AddDbContext<CaeManagerDbContext>(o => o.UseSqlite(_conexion).AddInterceptors(_observador));
        servicios.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            .AddUserStore<AlmacenUsuarios>()
            .AddTokenProvider<ProveedorTotpDeUnSoloUso>(TokenOptions.DefaultAuthenticatorProvider);
        servicios.AddScoped<IRegistroUltimoPasoTotp, RegistroUltimoPasoTotpPostgres>();
        // Al guardar buscan por nombre con una función de PostgreSQL que devuelve una tabla; aquí no se mide la unicidad.
        servicios.RemoveAll<IUserValidator<ApplicationUser>>();
        _servicios = servicios.BuildServiceProvider();

        using var ambito = _servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        // Solo las tablas de la cuenta: el modelo entero lleva restricciones propias de PostgreSQL.
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in new[] { "AspNetUsers", "AspNetUserTokens", "AspNetUserLogins", "AspNetUserClaims" })
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            await using var orden = _conexion.CreateCommand();
            orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)];
            await orden.ExecuteNonQueryAsync();
        }

        using (AmbitoTenantExplicito.Establecer(_tenant))
        {
            var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var cuenta = new ApplicationUser
            {
                UserName = "persona@x.test",
                Email = "persona@x.test",
                NombreCompleto = "Persona",
                EmailConfirmed = true,
                TenantId = _tenant,
            };
            Comprobar(await usuarios.CreateAsync(cuenta, "Prueba#2026Segura"));
            Comprobar(await usuarios.AddClaimAsync(cuenta, new Claim("prueba", "valor")));
            Comprobar(await usuarios.AddLoginAsync(cuenta, Microsoft365));
            Comprobar(await usuarios.ResetAuthenticatorKeyAsync(cuenta));
            Comprobar(await usuarios.SetTwoFactorEnabledAsync(cuenta, true));
            _clave = (await usuarios.GetAuthenticatorKeyAsync(cuenta))!;
            _codigoRecuperacion = (await usuarios.GenerateNewTwoFactorRecoveryCodesAsync(cuenta, 1))!.Single();
            _cuentaId = cuenta.Id;
        }
        _observador.Ordenes.Clear();
    }

    public async Task DisposeAsync()
    {
        await _servicios.DisposeAsync();
        await _conexion.DisposeAsync();
    }

    [Fact]
    public async Task El_segundo_paso_con_TOTP_lee_la_clave_y_guarda_el_paso_en_el_Tenant_de_la_cuenta()
    {
        await IdentificandoAsync(async (usuarios, cuenta) =>
        {
            (await usuarios.GetValidTwoFactorProvidersAsync(cuenta)).Should().Contain(TokenOptions.DefaultAuthenticatorProvider,
                "con la clave a la vista el segundo paso se sigue pidiendo");
            (await usuarios.VerifyTwoFactorTokenAsync(cuenta, TokenOptions.DefaultAuthenticatorProvider, CodigoActual())).Should().BeTrue();
        });

        TodasEnElTenantDeLaCuenta("AspNetUserTokens");
        _observador.Ordenes.Should().Contain(o => o.Sql.Contains("INSERT INTO \"AspNetUserTokens\"", StringComparison.Ordinal),
            "control: el último paso aceptado se guardó");
    }

    [Fact]
    public async Task El_mismo_TOTP_sigue_sin_valer_dos_veces()
    {
        var codigo = CodigoActual();
        await IdentificandoAsync(async (usuarios, cuenta) =>
            (await usuarios.VerifyTwoFactorTokenAsync(cuenta, TokenOptions.DefaultAuthenticatorProvider, codigo)).Should().BeTrue());
        await IdentificandoAsync(async (usuarios, cuenta) =>
            (await usuarios.VerifyTwoFactorTokenAsync(cuenta, TokenOptions.DefaultAuthenticatorProvider, codigo)).Should().BeFalse());
    }

    [Fact]
    public async Task El_codigo_de_recuperacion_se_lee_y_se_gasta_en_el_Tenant_de_la_cuenta()
    {
        await IdentificandoAsync(async (usuarios, cuenta) =>
            Comprobar(await usuarios.RedeemTwoFactorRecoveryCodeAsync(cuenta, _codigoRecuperacion)));

        TodasEnElTenantDeLaCuenta("AspNetUserTokens");
        await IdentificandoAsync(async (usuarios, cuenta) =>
            (await usuarios.RedeemTwoFactorRecoveryCodeAsync(cuenta, _codigoRecuperacion)).Succeeded.Should().BeFalse("sirve una sola vez"));
    }

    [Fact]
    public async Task Los_accesos_externos_y_los_claims_se_leen_en_el_Tenant_de_la_cuenta()
    {
        await IdentificandoAsync(async (usuarios, cuenta) =>
        {
            (await usuarios.GetLoginsAsync(cuenta)).Should().ContainSingle().Which.ProviderKey.Should().Be(Microsoft365.ProviderKey);
            (await usuarios.GetClaimsAsync(cuenta)).Should().ContainSingle().Which.Value.Should().Be("valor");
        });

        TodasEnElTenantDeLaCuenta("AspNetUserLogins");
        TodasEnElTenantDeLaCuenta("AspNetUserClaims");
    }

    [Fact]
    public async Task El_vinculo_nuevo_se_guarda_en_el_Tenant_de_la_cuenta()
    {
        await IdentificandoAsync(async (usuarios, cuenta) =>
            Comprobar(await usuarios.AddLoginAsync(cuenta, new UserLoginInfo("Otro", "otra-clave", "Otro"))));

        _observador.Ordenes.Where(o => o.Sql.Contains("INSERT INTO \"AspNetUserLogins\"", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Tenant.Should().Be(_tenant);
    }

    [Fact]
    public async Task Con_un_Tenant_ya_en_el_contexto_no_se_cambia_a_el_de_la_cuenta()
    {
        // Quien ya tiene sesión y opera otro Tenant: decide el contexto que haya, también dentro del ámbito.
        var operado = Guid.NewGuid();
        using var ambito = _servicios.CreateScope();
        var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = new ApplicationUser { Id = _cuentaId, TenantId = _tenant };
        _tenantDeSesion.Fijo = operado;
        using (AmbitoIdentificacionSinTenant.Abrir())
        {
            await usuarios.GetAuthenticatorKeyAsync(cuenta);
            await usuarios.GetLoginsAsync(cuenta);
            await usuarios.GetClaimsAsync(cuenta);
            await ambito.ServiceProvider.GetRequiredService<IRegistroUltimoPasoTotp>().LeerAsync(cuenta);
        }

        _observador.Ordenes.Should().HaveCount(4).And.OnlyContain(o => o.Tenant == operado);
    }

    [Fact]
    public async Task Sin_ambito_de_identificacion_no_se_elige_ningun_Tenant()
    {
        using var ambito = _servicios.CreateScope();
        var cuenta = new ApplicationUser { Id = _cuentaId, TenantId = _tenant };
        await ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().GetAuthenticatorKeyAsync(cuenta);
        await ambito.ServiceProvider.GetRequiredService<IRegistroUltimoPasoTotp>().LeerAsync(cuenta);

        _observador.Ordenes.Should().HaveCount(2).And.OnlyContain(o => o.Tenant == null);
    }

    /// <summary>Una petición sin Tenant dentro del ámbito de identificación, con la cuenta cargada por su Id.</summary>
    private async Task IdentificandoAsync(Func<UserManager<ApplicationUser>, ApplicationUser, Task> accion)
    {
        using var ambito = _servicios.CreateScope();
        using var identificacion = AmbitoIdentificacionSinTenant.Abrir();
        var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        await accion(usuarios, (await usuarios.FindByIdAsync(_cuentaId.ToString()))!);
        AmbitoTenantExplicito.TenantIdActual.Should().BeNull("el ámbito de la cuenta no sale de cada operación");
    }

    private void TodasEnElTenantDeLaCuenta(string tabla) =>
        _observador.Ordenes.Where(o => o.Sql.Contains($"\"{tabla}\"", StringComparison.Ordinal))
            .Should().NotBeEmpty().And.OnlyContain(o => o.Tenant == _tenant);

    private string CodigoActual() => ProveedorTotpDeUnSoloUso.CalcularCodigo(
        ProveedorTotpDeUnSoloUso.DescodificarBase32(_clave)!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);

    private static void Comprobar(IdentityResult resultado) =>
        resultado.Succeeded.Should().BeTrue(string.Join(", ", resultado.Errors.Select(e => e.Code)));

    /// <summary>Como <c>TenantActual</c>: el ámbito explícito manda sobre el Tenant de la sesión.</summary>
    private sealed class TenantDeSesion : ITenantActual
    {
        public Guid? Fijo { get; set; }
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? Fijo;
    }

    private sealed record Orden(string Sql, Guid? Tenant);

    private sealed class Observador(ITenantActual tenant) : DbCommandInterceptor
    {
        private static readonly string[] Tablas = ["\"AspNetUserTokens\"", "\"AspNetUserLogins\"", "\"AspNetUserClaims\""];

        public ConcurrentQueue<Orden> Ordenes { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Anotar(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Anotar(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Anotar(DbCommand command)
        {
            if (Tablas.Any(t => command.CommandText.Contains(t, StringComparison.Ordinal)))
                Ordenes.Enqueue(new Orden(command.CommandText, tenant.TenantId));
        }
    }
}
