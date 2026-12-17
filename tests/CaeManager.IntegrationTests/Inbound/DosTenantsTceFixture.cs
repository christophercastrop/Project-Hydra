using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound;

public sealed class DosTenantsTceFixture : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly EphemeralDataProtectionProvider _proteccion = new();

    public Tenant X { get; } = new("Tenant TCE X");
    public Tenant Y { get; } = new("Tenant TCE Y");
    public Guid AdministradorX { get; } = Guid.NewGuid();
    public Guid AdministradorY { get; } = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(X, null);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(X, Y);
        var rol = await contexto.Roles.SingleAsync(r => r.Name == Roles.Administrador);
        Cuenta(contexto, X, AdministradorX, rol.Id);
        Cuenta(contexto, Y, AdministradorY, rol.Id);
        await contexto.SaveChangesAsync();

        await using var runtime = Runtime(X);
        Assert.Equal("cae_app_runtime", await runtime.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync());
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    public async Task<Guid> CrearCuentaAsync(Tenant tenant, string rol)
    {
        await using var contexto = Contexto(tenant, null);
        var id = Guid.NewGuid();
        Cuenta(contexto, tenant, id, (await contexto.Roles.SingleAsync(r => r.Name == rol)).Id);
        await contexto.SaveChangesAsync();
        return id;
    }

    private static void Cuenta(CaeManagerDbContext contexto, Tenant tenant, Guid id, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenant.Id,
            NombreCompleto = "Cuenta de prueba",
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    public async Task<Guid> CrearCentroAsync(Tenant tenant, string cif, string nombre)
    {
        await using var contexto = Contexto(tenant, null);
        var empresa = Empresa.CrearComoCliente($"Cliente empresarial de {nombre}", cif, false, null, null);
        var centro = new Centro(empresa.Id, empresa.Id, nombre);
        contexto.Empresas.Add(empresa);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        return centro.Id;
    }

    public CurrentUserServiceFalso Administrador(Tenant tenant) =>
        new(tenant.Id == X.Id ? AdministradorX : AdministradorY, Roles.Administrador, tenant.Id,
            papel: PapelActivo.TenantDeOrigen);

    internal CaeManagerDbContext ParaComprobarReversion() => Contexto(X, null);

    public CaeManagerDbContext Runtime(Tenant tenant, ICurrentUserService? cuenta = null) =>
        Contexto(tenant, cuenta ?? Administrador(tenant));

    // Solo la migración y la siembra inicial usan la conexión propietaria.
    private CaeManagerDbContext Contexto(Tenant tenant, ICurrentUserService? cuenta)
    {
        var actual = new TenantActualAmbiental { TenantId = tenant.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            cuenta is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(actual));
        if (cuenta is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(actual, new SinTenantSeleccionado(), cuenta,
                BaseDatosPostgresDePruebas.FirmanteContextoRls), new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, _proteccion, actual);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
