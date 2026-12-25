using CaeManager.Application.Common;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.DesbloquearCuentaUsuario;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Usuarios;

/// <summary>
/// Desbloquear una cuenta con el handler, Identity y el rol <c>cae_app_runtime</c> reales: levanta el bloqueo que
/// deja Identity tras varias contraseñas fallidas, queda auditado con su Actor real y nunca reactiva una cuenta
/// desactivada. Quién puede pedirlo está en <c>GestionCuentasCommandsTests</c> (Application).
/// </summary>
public class DesbloqueoDeCuentaBajoRuntimeTests
{
    private static readonly Guid TenantA = TenantSeedData.IdPorDefecto;

    [Fact]
    public async Task Levanta_el_bloqueo_por_contrasenas_fallidas_sin_tocar_el_sello_y_queda_auditado_con_su_Actor_real()
    {
        var adminId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(adminId);
        await CrearCuentaAsync(arnes, adminId, "admin@caemanager.local");
        await CrearCuentaAsync(arnes, cuentaId, "bloqueada@caemanager.local");
        await BloquearPorIntentosAsync(arnes, cuentaId);
        var sello = await SelloAsync(arnes, cuentaId);

        var resultado = await DesbloquearAsync(arnes, cuentaId);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        await ConCuentaAsync(arnes, cuentaId, async (um, u) =>
        {
            (await um.IsLockedOutAsync(u)).Should().BeFalse();
            u.AccessFailedCount.Should().Be(0);
        });
        (await SelloAsync(arnes, cuentaId)).Should().Be(sello, "el bloqueo temporal no cortó ninguna sesión");
        (await ActoresDelDesbloqueoAsync(arnes.CadenaPropietario, cuentaId)).Should().Equal([adminId]);

        (await DesbloquearAsync(arnes, cuentaId)).Error.Should().Be(AutoridadSobreCuentas.SinBloqueoTemporal);
        (await ActoresDelDesbloqueoAsync(arnes.CadenaPropietario, cuentaId)).Should().HaveCount(1, "sin desbloqueo no hay fila");
    }

    [Fact]
    public async Task No_reactiva_una_cuenta_desactivada()
    {
        var adminId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(adminId);
        await CrearCuentaAsync(arnes, adminId, "admin@caemanager.local");
        await CrearCuentaAsync(arnes, cuentaId, "desactivada@caemanager.local");
        await ConCuentaAsync(arnes, cuentaId, async (um, u) =>
        {
            u.Desactivar();
            (await um.UpdateAsync(u)).Succeeded.Should().BeTrue();
        });

        (await DesbloquearAsync(arnes, cuentaId)).Error.Should().Be(AutoridadSobreCuentas.SinBloqueoTemporal);

        await ConCuentaAsync(arnes, cuentaId, (_, u) =>
        {
            u.EstaDesactivada(DateTimeOffset.UtcNow).Should().BeTrue();
            u.FechaBajaUtc.Should().NotBeNull();
            return Task.CompletedTask;
        });
        (await ActoresDelDesbloqueoAsync(arnes.CadenaPropietario, cuentaId)).Should().BeEmpty();
    }

    /// <summary>
    /// Alguien desactiva la cuenta entre la lectura del desbloqueo y su escritura: gana la desactivación, y ni la cuenta
    /// ya cambiada en memoria ni la fila de auditoría se quedan en el contexto del circuito.
    /// </summary>
    [Fact]
    public async Task Si_se_desactiva_durante_el_desbloqueo_gana_la_desactivacion_y_no_quedan_restos()
    {
        var adminId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(adminId);
        await CrearCuentaAsync(arnes, adminId, "admin@caemanager.local");
        await CrearCuentaAsync(arnes, cuentaId, "carrera@caemanager.local");

        using var circuito = arnes.Servicios.CreateScope();
        var sp = circuito.ServiceProvider;
        // El circuito ya tenía la cuenta rastreada de antes del bloqueo: el desbloqueo tiene que leerla en fresco.
        await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(cuentaId.ToString());
        await BloquearPorIntentosAsync(arnes, cuentaId);
        var conCarrera = UserManagerQueSufreLaCarrera(sp, () => ConCuentaAsync(arnes, cuentaId, async (um, u) =>
        {
            u.Desactivar();
            (await um.UpdateAsync(u)).Succeeded.Should().BeTrue("premisa: la otra escritura llega");
        }));

        (await DesbloquearAsync(sp, conCarrera, cuentaId)).Error
            .Should().Be(AutoridadSobreCuentas.CuentaCambioMientrasDesbloqueabas);

        await sp.GetRequiredService<CaeManagerDbContext>().Invoking(c => c.SaveChangesAsync()).Should().NotThrowAsync();
        await ConCuentaAsync(arnes, cuentaId, (_, u) =>
        {
            u.EstaDesactivada(DateTimeOffset.UtcNow).Should().BeTrue();
            return Task.CompletedTask;
        });
        (await ActoresDelDesbloqueoAsync(arnes.CadenaPropietario, cuentaId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_escritura_lanza_el_siguiente_guardado_del_circuito_no_aplica_el_desbloqueo()
    {
        var adminId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(adminId);
        await CrearCuentaAsync(arnes, adminId, "admin@caemanager.local");
        await CrearCuentaAsync(arnes, cuentaId, "lanza@caemanager.local");
        await BloquearPorIntentosAsync(arnes, cuentaId);

        using var circuito = arnes.Servicios.CreateScope();
        var sp = circuito.ServiceProvider;
        var queLanza = UserManagerQueSufreLaCarrera(sp, () => throw new TimeoutException("se cortó la conexión"));
        await FluentActions.Awaiting(() => DesbloquearAsync(sp, queLanza, cuentaId)).Should().ThrowAsync<TimeoutException>();

        await sp.GetRequiredService<CaeManagerDbContext>().SaveChangesAsync();
        await ConCuentaAsync(arnes, cuentaId, (_, u) =>
        {
            u.EstaBloqueadaTemporalmente(DateTimeOffset.UtcNow).Should().BeTrue();
            return Task.CompletedTask;
        });
        (await ActoresDelDesbloqueoAsync(arnes.CadenaPropietario, cuentaId)).Should().BeEmpty();
    }

    // ---------- Arnés ----------

    private static Task BloquearPorIntentosAsync(ArnesDeArranqueRuntime arnes, Guid cuentaId) =>
        ConCuentaAsync(arnes, cuentaId, async (um, u) =>
        {
            for (var i = 0; i < um.Options.Lockout.MaxFailedAccessAttempts; i++) await um.AccessFailedAsync(u);
            (await um.IsLockedOutAsync(u)).Should().BeTrue("premisa: Identity la bloqueó");
            u.EstaBloqueadaTemporalmente(DateTimeOffset.UtcNow).Should().BeTrue();
        });

    private static Task<ArnesDeArranqueRuntime> CrearArnesAsync(Guid adminId) =>
        ArnesDeArranqueRuntime.CrearAsync(
            datosDePruebaActivos: false,
            tenantActualPersonalizado: new TenantFijo(TenantA),
            actorAuditoriaPersonalizado: new ActorFijo(ActorAuditoria.Normal(adminId)),
            currentUserServicePersonalizado: new UsuarioFijo(adminId, "Administrador", TenantA));

    private static async Task<Result> DesbloquearAsync(ArnesDeArranqueRuntime arnes, Guid usuarioId)
    {
        using var ambito = arnes.Servicios.CreateScope();
        return await DesbloquearAsync(
            ambito.ServiceProvider, ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), usuarioId);
    }

    private static async Task<Result> DesbloquearAsync(
        IServiceProvider sp, UserManager<ApplicationUser> usuarios, Guid usuarioId)
    {
        var contexto = sp.GetRequiredService<CaeManagerDbContext>();
        var puerta = new PuertaAccesoDatos();
        var puerto = new GestionCuentasUsuarioIdentity(
            usuarios, puerta,
            new DirectorioUsuariosTenant(usuarios, contexto, sp.GetRequiredService<ITenantActual>(), puerta, contexto, null!),
            contexto);
        return await new DesbloquearCuentaUsuarioCommandHandler(
                puerto, sp.GetRequiredService<ICurrentUserService>(), sp.GetRequiredService<ITenantActual>())
            .Handle(new DesbloquearCuentaUsuarioCommand(usuarioId), default);
    }

    /// <summary>El <c>UserManager</c> del arnés que, en mitad de su primera actualización, deja escribir a otra conexión.</summary>
    private static UserManager<ApplicationUser> UserManagerQueSufreLaCarrera(
        IServiceProvider sp, Func<Task> enMitadDeLaEscritura) => new(
        sp.GetRequiredService<IUserStore<ApplicationUser>>(),
        sp.GetRequiredService<IOptions<IdentityOptions>>(),
        sp.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
        [.. sp.GetServices<IUserValidator<ApplicationUser>>(), new ValidadorQueDejaPasarLaCarrera(enMitadDeLaEscritura)],
        sp.GetServices<IPasswordValidator<ApplicationUser>>(),
        sp.GetRequiredService<ILookupNormalizer>(),
        sp.GetRequiredService<IdentityErrorDescriber>(),
        sp,
        sp.GetRequiredService<ILogger<UserManager<ApplicationUser>>>());

    private sealed class ValidadorQueDejaPasarLaCarrera(Func<Task> enMitadDeLaEscritura) : IUserValidator<ApplicationUser>
    {
        private bool _yaOcurrio;

        public async Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user)
        {
            if (!_yaOcurrio)
            {
                _yaOcurrio = true;
                await enMitadDeLaEscritura();
            }

            return IdentityResult.Success;
        }
    }

    private static async Task ConCuentaAsync(
        ArnesDeArranqueRuntime arnes, Guid usuarioId, Func<UserManager<ApplicationUser>, ApplicationUser, Task> accion)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var um = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        await accion(um, (await um.FindByIdAsync(usuarioId.ToString()))!);
    }

    private static async Task<string?> SelloAsync(ArnesDeArranqueRuntime arnes, Guid usuarioId)
    {
        string? sello = null;
        await ConCuentaAsync(arnes, usuarioId, (_, u) => { sello = u.SecurityStamp; return Task.CompletedTask; });
        return sello;
    }

    private static Task CrearCuentaAsync(ArnesDeArranqueRuntime arnes, Guid id, string email) => EnAmbitoAsync(arnes, async um =>
    {
        var resultado = await um.CreateAsync(new ApplicationUser
        {
            Id = id,
            UserName = email,
            Email = email,
            NombreCompleto = email,
            EmailConfirmed = true,
            TenantId = TenantA,
        }, "Arnes#2026Seguro");
        resultado.Succeeded.Should().BeTrue(string.Join(", ", resultado.Errors.Select(e => e.Code)));
    });

    private static async Task EnAmbitoAsync(ArnesDeArranqueRuntime arnes, Func<UserManager<ApplicationUser>, Task> accion)
    {
        using var ambito = arnes.Servicios.CreateScope();
        await accion(ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
    }

    /// <summary>Actor real de cada fila de auditoría del desbloqueo, leída como propietario de la base (sin RLS).</summary>
    private static async Task<List<Guid?>> ActoresDelDesbloqueoAsync(string cadena, Guid usuarioId)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = @"
SELECT ""ActorRealUsuarioId"" FROM ""RegistrosAuditoria""
WHERE ""EntidadTipo"" = @entidadTipo AND ""EntidadId"" = @entidadId AND ""Accion"" = @accion;";
        comando.Parameters.AddWithValue("entidadTipo", EntidadTipoAuditoria.Usuario);
        comando.Parameters.AddWithValue("entidadId", usuarioId);
        comando.Parameters.AddWithValue("accion", RegistroAuditoria.AccionCuentaDesbloqueada);
        var actores = new List<Guid?>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            actores.Add(lector.IsDBNull(0) ? null : lector.GetGuid(0));
        return actores;
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantId;
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class UsuarioFijo(Guid usuarioId, string rol, Guid tenantOrigenId) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenantOrigenId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
