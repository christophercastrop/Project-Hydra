using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Autenticacion;

/// <summary>
/// <see cref="IdentidadParaUnaDecision"/> con el rol runtime y los interceptores de producción: el contexto firmado de la
/// conexión lleva al autor y su Tenant, y el ámbito siguiente empieza sin usuario.
/// </summary>
public class IdentidadParaUnaDecisionBajoRuntimeTests
{
    private const string Sello = "sello-de-la-prueba";
    private static readonly string HuellaDelSello = HuellaSelloSeguridad.De(Sello);

    [Fact]
    public async Task La_conexion_firma_al_autor_y_su_Tenant_y_el_siguiente_ambito_empieza_sin_usuario()
    {
        await using var arnes = await CrearArnesAsync();
        var (tenant, primero, segundo) = await SembrarAsync(arnes);
        using var enTenant = AmbitoTenantExplicito.Establecer(tenant);

        foreach (var autor in new[] { primero, segundo })
        {
            using var ambito = arnes.Servicios.CreateScope();
            (await SesionDeLaBaseAsync(ambito)).Should().Be(new Sesion(tenant, null, null), "control: sin abrirla no hay autor");

            (await ambito.ServiceProvider.GetRequiredService<AperturaIdentidadParaUnaDecision>()
                .AbrirAsync(autor, HuellaDelSello, CancellationToken.None)).Should().BeTrue();

            (await SesionDeLaBaseAsync(ambito)).Should().Be(new Sesion(tenant, tenant, autor));
        }
    }

    /// <summary>Con la conexión retenida, como dentro de la puerta de acceso a datos, el contexto se vuelve a firmar en ella.</summary>
    [Fact]
    public async Task Una_conexion_ya_abierta_pasa_a_firmar_al_autor()
    {
        await using var arnes = await CrearArnesAsync();
        var (tenant, autor, _) = await SembrarAsync(arnes);
        using var enTenant = AmbitoTenantExplicito.Establecer(tenant);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Database;
        await db.OpenConnectionAsync();
        var conexion = await ProcesoAsync(db);
        (await SesionDeLaBaseAsync(ambito)).Should().Be(new Sesion(tenant, null, null));

        (await ambito.ServiceProvider.GetRequiredService<AperturaIdentidadParaUnaDecision>()
            .AbrirAsync(autor, HuellaDelSello, CancellationToken.None)).Should().BeTrue();

        (await SesionDeLaBaseAsync(ambito)).Should().Be(new Sesion(tenant, tenant, autor));
        (await ProcesoAsync(db)).Should().Be(conexion, "control: es la misma conexión");
        await db.CloseConnectionAsync();
    }

    private static Task<int> ProcesoAsync(Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade db) =>
        db.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).SingleAsync();

    [Fact]
    public async Task La_cuenta_de_otro_Tenant_no_se_abre()
    {
        await using var arnes = await CrearArnesAsync();
        var (tenant, _, _) = await SembrarAsync(arnes);
        var (_, ajeno, _) = await SembrarAsync(arnes);
        using var enTenant = AmbitoTenantExplicito.Establecer(tenant);
        using var ambito = arnes.Servicios.CreateScope();

        (await ambito.ServiceProvider.GetRequiredService<AperturaIdentidadParaUnaDecision>()
            .AbrirAsync(ajeno, HuellaDelSello, CancellationToken.None)).Should().BeFalse();

        (await SesionDeLaBaseAsync(ambito)).Should().Be(new Sesion(tenant, null, null));
    }

    private sealed record Sesion(Guid? Tenant, Guid? Origen, Guid? Usuario);

    private static async Task<Sesion> SesionDeLaBaseAsync(IServiceScope ambito) =>
        await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Database.SqlQuery<Sesion>($"""
            SELECT tenant_id AS "Tenant", tenant_origen_id AS "Origen", usuario_id AS "Usuario"
            FROM public.app_contexto_validado() WHERE valido
            """).SingleAsync();

    // El usuario lo resuelve el servicio real en cada ámbito, no el doble fijo del arnés: es lo que se mide.
    private static Task<ArnesDeArranqueRuntime> CrearArnesAsync() => ArnesDeArranqueRuntime.CrearAsync(
        datosDePruebaActivos: false,
        serviciosAdicionales: servicios =>
        {
            servicios.AddIdentityCore<ApplicationUser>()
                .AddRoles<IdentityRole<Guid>>()
                .AddEntityFrameworkStores<CaeManagerDbContext>()
                .AddClaimsPrincipalFactory<TenantClaimsPrincipalFactory>();
            servicios.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
            servicios.AddSingleton<AuthenticationStateProvider, SinCircuito>();
            servicios.AddScoped<ICurrentUserService, CurrentUserService>();
            servicios.AddScoped<IEstadoOperativoTenant, EstadoOperativoTenant>();
            servicios.AddScoped<IdentidadParaUnaDecision>();
            servicios.AddScoped<AperturaIdentidadParaUnaDecision>();
        });

    private static async Task<(Guid Tenant, Guid Primero, Guid Segundo)> SembrarAsync(ArnesDeArranqueRuntime arnes)
    {
        using var ambito = arnes.Servicios.CreateScope();
        await using var contexto = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var tenant = new Tenant($"Tenant {Guid.NewGuid():N}");
        var cuentas = Enumerable.Range(0, 2).Select(_ => $"{Guid.NewGuid():N}@decision.local").Select(correo => new ApplicationUser
        {
            UserName = correo,
            NormalizedUserName = correo.ToUpperInvariant(),
            Email = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            NombreCompleto = "Autor de prueba",
            SecurityStamp = Sello,
            TenantId = tenant.Id,
        }).ToList();
        using (AmbitoTenantExplicito.Establecer(tenant.Id))
        {
            contexto.Tenants.Add(tenant);
            await contexto.SaveChangesAsync();
            contexto.Users.AddRange(cuentas);
            await contexto.SaveChangesAsync();
        }

        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand("""
            INSERT INTO "AspNetUserRoles" ("UserId", "RoleId")
            SELECT cuenta, r."Id" FROM unnest(@cuentas) AS cuenta CROSS JOIN "AspNetRoles" r WHERE r."Name" = @rol
            """, conexion);
        orden.Parameters.AddWithValue("cuentas", cuentas.Select(c => c.Id).ToArray());
        orden.Parameters.AddWithValue("rol", Roles.GestorCae);
        (await orden.ExecuteNonQueryAsync()).Should().Be(2, "barrera: el rol existe y las filas entraron");
        return (tenant.Id, cuentas[0].Id, cuentas[1].Id);
    }

    /// <summary>Fuera de un circuito, el proveedor de Blazor lanza.</summary>
    private sealed class SinCircuito : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => throw new InvalidOperationException();
    }
}
