using CaeManager.Application.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.Web.Components.Account;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Autenticacion;

/// <summary>
/// Cada forma de entrar en TALVEG contra PostgreSQL real, con el rol <c>cae_app_runtime</c> y sin Tenant en el contexto: solo
/// el ámbito de identificación que abren las pantallas de acceso. Una petición nueva (otro contenedor de ámbito) por paso, como
/// en producción. Un disparador de la base de pruebas rechaza guardar un token o un acceso externo si el contexto firmado de la
/// conexión no es el del Tenant de la cuenta; así se mide lo que ve la base y no solo lo que cree la aplicación.
/// Qué Tenant hay en cada lectura lo mide <c>DatosDeCuentaEnSuTenantTests</c> (Web.Tests).
/// </summary>
public class EntradaDeCuentasBajoRuntimeTests : IAsyncLifetime
{
    private const string Contrasena = "Entrada#2026Segura";

    private readonly Guid _tenant = Guid.NewGuid();
    private ArnesDeArranqueRuntime _arnes = null!;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        await using var conexion = new NpgsqlConnection(_arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            CREATE FUNCTION prueba_exige_tenant_de_la_cuenta() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN
                IF app_ctx_tenant_id() IS DISTINCT FROM (SELECT "TenantId" FROM "AspNetUsers" WHERE "Id" = NEW."UserId") THEN
                    RAISE EXCEPTION 'El contexto no es el del Tenant de la cuenta';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER prueba_tenant_tokens BEFORE INSERT OR UPDATE ON "AspNetUserTokens"
                FOR EACH ROW EXECUTE FUNCTION prueba_exige_tenant_de_la_cuenta();
            CREATE TRIGGER prueba_tenant_accesos BEFORE INSERT OR UPDATE ON "AspNetUserLogins"
                FOR EACH ROW EXECUTE FUNCTION prueba_exige_tenant_de_la_cuenta();
            """, conexion);
        await orden.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    /// <summary>La cuenta de un Tenant y la de Soporte TALVEG (Tenant de plataforma) entran por el mismo camino.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contrasena_y_segundo_factor(bool soporteTalveg)
    {
        var (id, clave, recuperacion) = await AltaCon2faAsync(soporteTalveg ? TenantSeedData.IdPorDefecto : _tenant);
        var codigo = Codigo(clave);

        await IdentificandoAsync(id, async (usuarios, cuenta) =>
        {
            (await usuarios.CheckPasswordAsync(cuenta, "otra")).Should().BeFalse();
            (await usuarios.CheckPasswordAsync(cuenta, Contrasena)).Should().BeTrue();
            (await usuarios.GetTwoFactorEnabledAsync(cuenta)).Should().BeTrue();
            (await usuarios.GetValidTwoFactorProvidersAsync(cuenta)).Should().Contain(TokenOptions.DefaultAuthenticatorProvider);
        });
        await IdentificandoAsync(id, async (usuarios, cuenta) =>
            (await VerificarAsync(usuarios, cuenta, codigo)).Should().BeTrue("control positivo: el código vigente entra"));
        await IdentificandoAsync(id, async (usuarios, cuenta) =>
            (await VerificarAsync(usuarios, cuenta, codigo)).Should().BeFalse("un código ya aceptado no vuelve a valer"));

        await IdentificandoAsync(id, async (usuarios, cuenta) =>
            Comprobar(await usuarios.RedeemTwoFactorRecoveryCodeAsync(cuenta, recuperacion)));
        await IdentificandoAsync(id, async (usuarios, cuenta) =>
            (await usuarios.RedeemTwoFactorRecoveryCodeAsync(cuenta, recuperacion)).Succeeded.Should().BeFalse("sirve una sola vez"));
    }

    [Fact]
    public async Task De_dos_envios_simultaneos_del_mismo_codigo_entra_uno()
    {
        var (id, clave, _) = await AltaCon2faAsync(_tenant);
        var codigo = Codigo(clave);

        async Task<bool> EntrarAsync()
        {
            var entra = false;
            await IdentificandoAsync(id, async (usuarios, cuenta) => entra = await VerificarAsync(usuarios, cuenta, codigo));
            return entra;
        }

        (await Task.WhenAll(EntrarAsync(), EntrarAsync())).Count(entra => entra).Should().Be(1);
    }

    /// <summary>La invitación y la recuperación de contraseña usan el mismo enlace; la invitación, con la cuenta aún sin contraseña.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invitacion_y_recuperacion_de_contrasena(bool invitacion)
    {
        const string nueva = "Nueva#2026Segura";
        var id = await AltaAsync(_tenant, invitacion ? null : Contrasena);
        string enlace = null!;
        await IdentificandoAsync(id, async (usuarios, cuenta) => enlace = await usuarios.GeneratePasswordResetTokenAsync(cuenta));

        await IdentificandoAsync(id, async (usuarios, cuenta) => Comprobar(await usuarios.ResetPasswordAsync(cuenta, enlace, nueva)));

        await IdentificandoAsync(id, async (usuarios, cuenta) =>
        {
            (await usuarios.CheckPasswordAsync(cuenta, nueva)).Should().BeTrue();
            (await usuarios.ResetPasswordAsync(cuenta, enlace, Contrasena)).Succeeded.Should().BeFalse("el enlace se gasta al usarlo");
        });
    }

    [Fact]
    public async Task Microsoft_por_invitacion_y_despues_con_el_vinculo()
    {
        var id = await AltaAsync(_tenant, contrasena: null);
        var identidad = new UserLoginInfo("Microsoft", $"{Guid.NewGuid()}.{Guid.NewGuid()}", "Microsoft");

        await IdentificandoAsync(id, async (usuarios, cuenta) =>
        {
            var (decision, _) = await InicioSesionMicrosoft.ResolverCuentaAsync(usuarios, identidad, cuenta.Email, _tenant);
            decision.Should().Be(DecisionCuentaMicrosoft.VincularCuentaExistente);
            Comprobar(await usuarios.AddLoginAsync(cuenta, identidad));
        });

        await IdentificandoAsync(id, async (usuarios, cuenta) =>
        {
            var (decision, hallada) = await InicioSesionMicrosoft.ResolverCuentaAsync(usuarios, identidad, email: null, _tenant);
            decision.Should().Be(DecisionCuentaMicrosoft.EntrarConCuentaVinculada);
            hallada!.Id.Should().Be(id);
            (await usuarios.GetLoginsAsync(cuenta)).Should().ContainSingle().Which.ProviderKey.Should().Be(identidad.ProviderKey);
        });
    }

    [Fact]
    public async Task El_instrumento_rechaza_un_token_guardado_sin_el_Tenant_de_la_cuenta()
    {
        // Control del disparador: sin ámbito de identificación no se elige Tenant y la base lo ve.
        var id = await AltaAsync(_tenant, Contrasena);
        using var ambito = _arnes.Servicios.CreateScope();
        var registro = ambito.ServiceProvider.GetRequiredService<IRegistroUltimoPasoTotp>();
        var cuenta = new ApplicationUser { Id = id, TenantId = _tenant };

        await FluentActions.Awaiting(() => registro.SustituirAsync(cuenta, null, "1:AAAA")).Should().ThrowAsync<PostgresException>();
        using (AmbitoIdentificacionSinTenant.Abrir())
            (await registro.SustituirAsync(cuenta, null, "1:AAAA")).Should().BeTrue();
    }

    private async Task IdentificandoAsync(Guid id, Func<UserManager<ApplicationUser>, ApplicationUser, Task> paso)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        using var identificacion = AmbitoIdentificacionSinTenant.Abrir();
        var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = await usuarios.FindByEmailAsync(Correo(id));
        cuenta.Should().NotBeNull();
        await paso(usuarios, cuenta!);
    }

    private async Task<(Guid Id, string Clave, string Recuperacion)> AltaCon2faAsync(Guid tenant)
    {
        var id = await AltaAsync(tenant, Contrasena);
        using var ambito = _arnes.Servicios.CreateScope();
        using var enTenant = AmbitoTenantExplicito.Establecer(tenant);
        var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = (await usuarios.FindByIdAsync(id.ToString()))!;
        Comprobar(await usuarios.ResetAuthenticatorKeyAsync(cuenta));
        Comprobar(await usuarios.SetTwoFactorEnabledAsync(cuenta, true));
        var recuperacion = (await usuarios.GenerateNewTwoFactorRecoveryCodesAsync(cuenta, 1))!.Single();
        return (id, (await usuarios.GetAuthenticatorKeyAsync(cuenta))!, recuperacion);
    }

    private async Task<Guid> AltaAsync(Guid tenant, string? contrasena)
    {
        var id = Guid.NewGuid();
        using var ambito = _arnes.Servicios.CreateScope();
        using var enTenant = AmbitoTenantExplicito.Establecer(tenant);
        var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var cuenta = new ApplicationUser
        {
            Id = id, UserName = Correo(id), Email = Correo(id), NombreCompleto = "Persona de prueba", EmailConfirmed = true, TenantId = tenant,
        };
        Comprobar(contrasena is null ? await usuarios.CreateAsync(cuenta) : await usuarios.CreateAsync(cuenta, contrasena));
        return id;
    }

    private static string Correo(Guid id) => $"{id:N}@entrada.local";

    private static Task<bool> VerificarAsync(UserManager<ApplicationUser> usuarios, ApplicationUser cuenta, string codigo) =>
        usuarios.VerifyTwoFactorTokenAsync(cuenta, TokenOptions.DefaultAuthenticatorProvider, codigo);

    private static string Codigo(string clave) => ProveedorTotpDeUnSoloUso.CalcularCodigo(
        ProveedorTotpDeUnSoloUso.DescodificarBase32(clave)!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);

    private static void Comprobar(IdentityResult resultado) =>
        resultado.Succeeded.Should().BeTrue(string.Join(", ", resultado.Errors.Select(e => e.Code)));
}
