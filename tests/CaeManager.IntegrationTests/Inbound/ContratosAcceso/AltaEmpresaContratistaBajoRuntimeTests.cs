using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// B-06 bajo <c>cae_app_runtime</c> con contexto firmado: el selector de Empresas contratistas y su alta, con los handlers
/// reales sobre <see cref="EmpresaRepository"/> y el <see cref="CaeManagerDbContext"/>. X e Y son dos Tenants TCE con una
/// Empresa contratista del mismo CIF: ninguno la ve en el selector del otro, el alta en X no reutiliza la de Y (crea la suya)
/// y, ya creada, la reutiliza. Lo que prueba la base y no Application: que la búsqueda por CIF, que ignora los filtros de EF
/// para ver las bajas, sigue acotada al Tenant propietario y a la RLS de <c>Empresas</c>, y que el índice único
/// <c>(TenantId, Cif)</c> deja el mismo CIF en dos Tenants.
/// </summary>
public class AltaEmpresaContratistaBajoRuntimeTests : IAsyncLifetime
{
    private const string Cif = "B10380194";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tceX.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tceX, _tceY);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
        Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Un_Tenant_no_ve_ni_reutiliza_la_Empresa_contratista_de_otro_con_el_mismo_CIF()
    {
        var deY = await DarDeAltaAsync(_tceY.Id, _usuarioY, "Excavaciones Ebro S.L.");
        deY.Reutilizada.Should().BeFalse();

        (await SelectorAsync(_tceX.Id, _usuarioX)).Should().BeEmpty("la Empresa contratista de Y no existe para X");

        var deX = await DarDeAltaAsync(_tceX.Id, _usuarioX, "Excavaciones Ebro S.L.");
        deX.Reutilizada.Should().BeFalse("el mismo CIF en otro Tenant no es una Empresa de este");
        deX.Id.Should().NotBe(deY.Id);

        var otraVezEnX = await DarDeAltaAsync(_tceX.Id, _usuarioX, "Otro nombre");
        otraVezEnX.Should().Be(new EmpresaContratistaDadaDeAlta(deX.Id, "Excavaciones Ebro S.L.", Cif, Reutilizada: true));

        (await SelectorAsync(_tceX.Id, _usuarioX)).Select(o => o.Id).Should().Equal([deX.Id]);
        (await SelectorAsync(_tceY.Id, _usuarioY)).Select(o => o.Id).Should().Equal([deY.Id]);

        // Y la RLS sola, sin el filtro de EF: cada Tenant tiene una única Empresa, la suya, sin rol de Outbound.
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var filas = await contexto.Empresas.IgnoreQueryFilters()
            .Select(e => new { e.Id, e.TenantId, e.EsPropia, e.EsCritico, e.NivelServicio }).ToListAsync();
        filas.Should().ContainSingle().Which.Should().Be(new { Id = deX.Id, TenantId = _tceX.Id, EsPropia = false, EsCritico = (bool?)null, NivelServicio = (string?)null });
    }

    // Cartera acotada (opción (a)) y papel Inbound (opción 2) en SQL real: Clientes empresariales A y B, una Subcontrata de cada
    // uno (SA, SB) y una contraparte C sin Relación Empresarial; con papel Inbound, además, un contrato de acceso de B con SB.
    private sealed record Escenario(Guid A, Guid B, Guid SubcontrataA, Guid SubcontrataB, Guid SinRol);

    private const string CifClienteB = "B10380236";
    private const string CifClienteA = "B10380228";

    private async Task<Escenario> SembrarCarteraAsync(bool conContratoDeB = false)
    {
        await using var contexto = Contexto(_tceX.Id);
        var a = Empresa.CrearComoCliente("Alfa Cliente S.A.", CifClienteA, false, null, null);
        var b = Empresa.CrearComoCliente("Beta Cliente S.A.", CifClienteB, false, null, null);
        var sa = Empresa.CrearComoSubcontrata("Gamma Subcontrata de A S.L.", "B10380244", "Gestionada");
        var sb = Empresa.CrearComoSubcontrata("Delta Subcontrata de B S.L.", "B10380251", "Gestionada");
        var c = Empresa.CrearComoContraparte("Epsilon Contratista S.L.", Cif);
        contexto.Empresas.AddRange(a, b, sa, sb, c);
        var ahora = DateTime.UtcNow;
        contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(sa.Id, a.Id, ahora));
        contexto.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(sb.Id, b.Id, ahora));
        await contexto.SaveChangesAsync();
        if (conContratoDeB)
        {
            var centro = new Centro(b.Id, b.Id, "Centro de Beta");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            contexto.ContratosAcceso.Add(ContratoAcceso.Crear(b.Id, centro.Id, sb.Id, DateOnly.FromDateTime(ahora).AddDays(-10), null, null));
            await contexto.SaveChangesAsync();
        }
        return new Escenario(a.Id, b.Id, sa.Id, sb.Id, c.Id);
    }

    [Fact]
    public async Task Con_cartera_solo_sobre_A_el_selector_lista_A_su_Subcontrata_y_la_contraparte_sin_rol_y_el_CIF_de_B_no_se_nombra()
    {
        var e = await SembrarCarteraAsync();
        var alcance = new AlcanceDatosServiceFalso(clienteIds: [e.A], empresaIds: [], subcontrataIds: [e.SubcontrataA]);

        (await SelectorAsync(_tceX.Id, _usuarioX, alcance)).Select(o => o.Id).Should().Equal([e.A, e.SinRol, e.SubcontrataA],
            "por razón social: Alfa, Epsilon, Gamma; ni B ni su Subcontrata");

        var resultado = await AltaAsync(_tceX.Id, _usuarioX, CifClienteB, alcance);
        resultado.Error.Codigo.Should().Be("Empresa.CifDuplicado");
    }

    [Fact]
    public async Task Con_papel_Inbound_el_selector_lista_la_Empresa_contratista_del_contrato_y_la_contraparte_sin_rol_y_nada_de_Outbound()
    {
        var e = await SembrarCarteraAsync(conContratoDeB: true);

        (await SelectorAsync(_tceX.Id, _usuarioX, new AlcanceDatosServiceFalso(), PapelActivo.Inbound)).Select(o => o.Id)
            .Should().Equal([e.SubcontrataB, e.SinRol], "por razón social: Delta, Epsilon");

        var resultado = await AltaAsync(_tceX.Id, _usuarioX, CifClienteA, new AlcanceDatosServiceFalso(), PapelActivo.Inbound);
        resultado.Error.Codigo.Should().Be("Empresa.CifDuplicado");

        // El filtro por Cliente empresarial visible sobre los contratos de acceso, traducido a SQL: el único contrato es del
        // Cliente empresarial B, así que quien solo ve A no recibe a su Empresa contratista.
        var soloA = new AlcanceDatosServiceFalso(clienteIds: [e.A], empresaIds: [], subcontrataIds: []);
        (await SelectorAsync(_tceX.Id, _usuarioX, soloA, PapelActivo.Inbound)).Select(o => o.Id)
            .Should().Equal([e.SinRol], "el contrato de B no cuenta para quien solo ve A");
    }

    private async Task<EmpresaContratistaDadaDeAlta> DarDeAltaAsync(Guid tenantId, Guid usuario, string razonSocial)
    {
        var resultado = await AltaAsync(tenantId, usuario, Cif, new AlcanceDatosServiceFalso(), razonSocial: razonSocial);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        return resultado.Valor;
    }

    // El papel solo lo lee el handler (AlcanceEmpresasContratistas); la conexión sigue firmada como la cuenta del Tenant.
    private async Task<Result<EmpresaContratistaDadaDeAlta>> AltaAsync(
        Guid tenantId, Guid usuario, string cif, IAlcanceDatosService alcance, PapelActivo papel = PapelActivo.TenantDeOrigen,
        string razonSocial = "Nombre escrito a mano S.L.")
    {
        await using var contexto = Contexto(tenantId, usuario);
        var handler = new DarDeAltaEmpresaContratistaCommandHandler(
            new EmpresaRepository(contexto), contexto, new AutorizacionQuePermite(), contexto, contexto, alcance,
            new CurrentUserServiceFalso(usuario, Roles.GestorCae, tenantOrigenId: tenantId, papel: papel));
        return await handler.Handle(new DarDeAltaEmpresaContratistaCommand(cif, razonSocial, "43.21", "No tiene SPA"), CancellationToken.None);
    }

    private async Task<IReadOnlyList<EmpresaContratistaOpcionDto>> SelectorAsync(
        Guid tenantId, Guid usuario, IAlcanceDatosService? alcance = null, PapelActivo papel = PapelActivo.TenantDeOrigen)
    {
        await using var contexto = Contexto(tenantId, usuario);
        return await new ObtenerEmpresasContratistasQueryHandler(
                contexto, contexto, new AutorizacionQuePermite(), alcance ?? new AlcanceDatosServiceFalso(),
                new CurrentUserServiceFalso(usuario, Roles.GestorCae, tenantOrigenId: tenantId, papel: papel),
                new TenantActualAmbiental { TenantId = tenantId })
            .Handle(new ObtenerEmpresasContratistasQuery(), CancellationToken.None);
    }

    private sealed class AutorizacionQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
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
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (solo para migrar y sembrar Tenants y cuentas). Con usuario: cae_app_runtime con
    // contexto firmado, como en producción.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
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
