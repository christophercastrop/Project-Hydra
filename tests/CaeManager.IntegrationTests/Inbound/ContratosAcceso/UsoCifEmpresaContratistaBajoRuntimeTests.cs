using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// DECISION_LOG 2026-12-05: <see cref="UsoCifEmpresaContratistaEnBase"/> bajo <c>cae_app_runtime</c> con contexto firmado.
/// El criterio se traduce a SQL (contrato vinculado y no finalizado de la Empresa contratista) y solo ve los contratos del
/// Tenant activo: un contrato vinculado y activo de otro Tenant no bloquea nada aquí, y sí en su propio Tenant.
/// </summary>
public class UsoCifEmpresaContratistaBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _propietario = new("Tenant propietario del contrato");
    private readonly Tenant _ajeno = new("Tenant propietario ajeno");
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _administradorAjeno = Guid.NewGuid();
    private Guid _contratistaVinculada;
    private Guid _contratistaFinalizada;
    private Guid _contratistaSinVincular;
    private Guid _contratistaAjena;
    private Guid _contratistaPendiente;
    private Guid _contratistaSuspendida;

    public async Task InitializeAsync()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_propietario, _ajeno);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _administrador, _propietario.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _administradorAjeno, _ajeno.Id, roles[Roles.Administrador]);
            var cliente = Empresa.CrearComoCliente("Cliente empresarial titular", "B10380186", false, null, null);
            var vinculada = new Empresa("Empresa contratista vinculada", "B10380194");
            var finalizada = new Empresa("Empresa contratista con contrato finalizado", "B10380210");
            var sinVincular = new Empresa("Empresa contratista sin vincular", "B10380202");
            var pendiente = new Empresa("Empresa contratista pendiente de confirmar", "B10380244");
            var suspendida = new Empresa("Empresa contratista suspendida", "B10380921");
            contexto.Empresas.AddRange(cliente, vinculada, finalizada, sinVincular, pendiente, suspendida);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del titular");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            var activo = ContratoAcceso.Crear(cliente.Id, centro.Id, vinculada.Id, hoy.AddDays(-10), null, null);
            activo.VincularTenantContratista(Guid.NewGuid());
            var cerrado = ContratoAcceso.Crear(cliente.Id, centro.Id, finalizada.Id, hoy.AddDays(-30), null, null);
            cerrado.VincularTenantContratista(Guid.NewGuid());
            cerrado.Finalizar(hoy.AddDays(-1));
            var libre = ContratoAcceso.Crear(cliente.Id, centro.Id, sinVincular.Id, hoy.AddDays(-10), null, null);
            var porConfirmar = ContratoAcceso.Crear(cliente.Id, centro.Id, pendiente.Id, hoy.AddDays(-10), null, null, pendienteDeConfirmar: true);
            porConfirmar.VincularTenantContratista(Guid.NewGuid());
            var enSuspenso = ContratoAcceso.Crear(cliente.Id, centro.Id, suspendida.Id, hoy.AddDays(-10), null, null);
            enSuspenso.VincularTenantContratista(Guid.NewGuid());
            enSuspenso.Suspender();
            contexto.ContratosAcceso.AddRange(activo, cerrado, libre, porConfirmar, enSuspenso);
            await contexto.SaveChangesAsync();
            _contratistaVinculada = vinculada.Id;
            _contratistaFinalizada = finalizada.Id;
            _contratistaSinVincular = sinVincular.Id;
            _contratistaPendiente = pendiente.Id;
            _contratistaSuspendida = suspendida.Id;
        }
        await using (var contexto = Contexto(_ajeno.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial ajeno", "B10380186", false, null, null);
            var contratista = new Empresa("Empresa contratista ajena", "B10380194");
            contexto.Empresas.AddRange(cliente, contratista);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo ajeno");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var ajeno = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), null, null);
            ajeno.VincularTenantContratista(Guid.NewGuid());
            contexto.ContratosAcceso.Add(ajeno);
            await contexto.SaveChangesAsync();
            _contratistaAjena = contratista.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Bajo_runtime_bloquea_solo_el_contrato_vinculado_y_no_finalizado_del_Tenant_activo()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var puerto = new UsoCifEmpresaContratistaEnBase(contexto);

        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaVinculada)).Should().BeTrue("vinculado y Activo");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaPendiente)).Should().BeTrue("vinculado y Pendiente de confirmar");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaSuspendida)).Should().BeTrue("vinculado y Suspendido");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaFinalizada)).Should().BeFalse("vinculado pero Finalizado");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaSinVincular)).Should().BeFalse("Activo pero sin vincular");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaAjena))
            .Should().BeFalse("el contrato vinculado y Activo de otro Tenant no se ve desde este");
    }

    [Fact]
    public async Task El_contrato_de_otro_Tenant_bloquea_en_su_propio_Tenant()
    {
        // Control positivo de la prueba de aislamiento: el mismo contrato sí bloquea desde su Tenant propietario.
        await using var contexto = Contexto(_ajeno.Id, _administradorAjeno);

        (await new UsoCifEmpresaContratistaEnBase(contexto).CifBloqueadoPorContratoVinculadoAsync(_contratistaAjena))
            .Should().BeTrue();
    }

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Administrador",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuario is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                new CurrentUserServiceFalso(usuario.Value, Roles.Administrador, tenantOrigenId: tenantId), BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
