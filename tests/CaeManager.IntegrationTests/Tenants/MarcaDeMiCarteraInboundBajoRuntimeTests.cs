using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Tenants;

/// <summary>
/// La marca «es de mi cartera» (<see cref="ClienteAutorizadoDto.EsDeMiCartera"/>; Q25, opción B, PR-4) bajo PostgreSQL y
/// la identidad de runtime, con el contexto firmado: la consulta de <c>MarcaDeMiCarteraInbound</c> se traduce y responde
/// bajo la RLS real de los catálogos de asignación por las dos vías que la usan, el selector de papel
/// (<see cref="ObtenerClientesAutorizadosQuery.PorPapel"/>, desde el Tenant de origen del Operador CAE externo) y la entrada
/// Inbound del Tenant activo (<see cref="ObtenerClientesAutorizadosQuery.ParaTenantActivo"/>, desde el Tenant TCE, la que
/// leen los lectores del Tenant activo). La regla de la marca la fijan los tests del handler sobre SQLite
/// (<c>ObtenerClientesAutorizadosMarcaDeMiCarteraTests</c>); aquí se prueba que EF la traduce y que la RLS no la rompe.
/// </summary>
public class MarcaDeMiCarteraInboundBajoRuntimeTests : IAsyncLifetime
{
    private const string DireccionCae = "DireccionCae";
    private const string GestorCae = "GestorCae";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _operador = new("Operador CAE externo de prueba");
    private readonly Tenant _tce = new("Tenant TCE de prueba con línea Inbound");
    private readonly Guid _persona = Guid.NewGuid();
    private readonly Guid _otraPersona = Guid.NewGuid();
    private Guid _operacionInbound;

    public async Task InitializeAsync()
    {
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadenaConexion);
        var ahora = DateTime.UtcNow;
        await using (var contexto = ContextoPropietarioDeLaBase(tenant: null))
        {
            contexto.Tenants.AddRange(_operador, _tce);
            // Asignación de Operación Inbound del Tenant entero, sin DelegacionTenant: la ampara la línea Inbound del TCE.
            var operacion = AsignacionOperacion.Externa(
                _tce.Id, _operador.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal, ahora.AddDays(-5), null, ahora);
            contexto.AsignacionesOperacion.Add(operacion);
            _operacionInbound = operacion.Id;
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = ContextoPropietarioDeLaBase(_tce.Id))
        {
            contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound,
                "cus_PagadorMarcaDeMiCartera", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual,
                ahora.AddDays(-30), ahora));
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Theory]
    [InlineData(DireccionCae)]
    [InlineData(GestorCae)]
    public async Task Por_papel_con_cartera_Inbound_vigente_propia_la_entrada_Inbound_es_de_mi_cartera(string rol)
    {
        await AsignarCarteraAsync(_persona);

        var entradas = await PorPapelDesdeElOrigenAsync(rol);

        EntradaInbound(entradas).EsDeMiCartera.Should().BeTrue(
            "la persona tiene una Asignación de Cartera vigente bajo la Asignación de Operación Inbound que autoriza la entrada");
        entradas.Where(c => c.Servicio != ServicioCae.Inbound).Should().OnlyContain(c => c.EsDeMiCartera == null);
    }

    [Fact]
    public async Task Por_papel_sin_cartera_la_entrada_Inbound_no_es_de_mi_cartera()
    {
        EntradaInbound(await PorPapelDesdeElOrigenAsync(DireccionCae)).EsDeMiCartera.Should().BeFalse(
            "la Dirección CAE llega por la Asignación de Operación del Tenant entero, sin cartera en ese Tenant");
    }

    [Fact]
    public async Task Por_papel_con_la_cartera_de_otra_persona_la_entrada_Inbound_no_es_de_mi_cartera()
    {
        await AsignarCarteraAsync(_otraPersona);

        EntradaInbound(await PorPapelDesdeElOrigenAsync(DireccionCae)).EsDeMiCartera.Should().BeFalse(
            "la cartera es de otra persona del mismo Operador CAE externo");
    }

    [Fact]
    public async Task Por_papel_la_marca_no_cambia_que_entradas_salen()
    {
        var sinCartera = await PorPapelDesdeElOrigenAsync(DireccionCae);
        await AsignarCarteraAsync(_persona);
        var conCartera = await PorPapelDesdeElOrigenAsync(DireccionCae);

        EntradaInbound(sinCartera).EsDeMiCartera.Should().BeFalse("control: sin cartera");
        EntradaInbound(conCartera).EsDeMiCartera.Should().BeTrue("control: con cartera");
        conCartera.Select(c => c with { EsDeMiCartera = null }).Should().Equal(
            sinCartera.Select(c => c with { EsDeMiCartera = null }),
            "la marca es presentación: las entradas, su orden y el resto de sus campos son los mismos con y sin cartera");
    }

    [Theory]
    [InlineData("propia", true)]
    [InlineData("ninguna", false)]
    [InlineData("de otra persona", false)]
    public async Task Para_el_Tenant_activo_la_entrada_Inbound_lleva_la_marca_de_mi_cartera(string cartera, bool esperada)
    {
        if (cartera == "propia") await AsignarCarteraAsync(_persona);
        if (cartera == "de otra persona") await AsignarCarteraAsync(_otraPersona);

        var usuario = new CurrentUserServiceFalso(_persona, DireccionCae, tenantOrigenId: _operador.Id, porOperacion: true,
            papel: PapelActivo.Inbound);
        var tenantActivo = new TenantActualAmbiental { TenantId = _tce.Id };
        await using var contexto = ContextoRuntime(tenantActivo, usuario);
        await ComprobarIdentidadDeRuntimeAsync(contexto);

        var entradas = await new ObtenerClientesAutorizadosQueryHandler(contexto, contexto, usuario, tenantActual: tenantActivo)
            .Handle(new ObtenerClientesAutorizadosQuery { ParaTenantActivo = true }, default);

        EntradaInbound(entradas).EsDeMiCartera.Should().Be(esperada, $"cartera {cartera}");
        entradas.Where(c => c.Servicio != ServicioCae.Inbound).Should().OnlyContain(c => c.EsDeMiCartera == null);
    }

    private async Task<IReadOnlyList<ClienteAutorizadoDto>> PorPapelDesdeElOrigenAsync(string rol)
    {
        var usuario = new CurrentUserServiceFalso(_persona, rol, tenantOrigenId: _operador.Id);
        var tenantActual = new TenantActualAmbiental { TenantId = _operador.Id };
        await using var contexto = ContextoRuntime(tenantActual, usuario);
        await ComprobarIdentidadDeRuntimeAsync(contexto);

        return await new ObtenerClientesAutorizadosQueryHandler(contexto, contexto, usuario, tenantActual: tenantActual)
            .Handle(new ObtenerClientesAutorizadosQuery { PorPapel = true }, default);
    }

    private ClienteAutorizadoDto EntradaInbound(IReadOnlyList<ClienteAutorizadoDto> entradas) =>
        entradas.Should().ContainSingle(c => c.TenantId == _tce.Id && c.Servicio == ServicioCae.Inbound,
            "la Asignación de Operación Inbound amparada por la línea Inbound del Tenant TCE autoriza la entrada").Subject;

    private async Task AsignarCarteraAsync(Guid usuario)
    {
        await using var propio = ContextoPropietarioDeLaBase(tenant: null);
        var operacion = await propio.AsignacionesOperacion.SingleAsync(o => o.Id == _operacionInbound);
        propio.AsignacionesCartera.Add(AsignacionCartera.Externa(
            operacion, usuario, GestorCae, AmbitoAsignacion.Universal, DateTime.UtcNow.AddDays(-1), null, DateTime.UtcNow));
        await propio.SaveChangesAsync();
    }

    /// <summary>La consulta corre como <c>cae_app_runtime</c>, no como el propietario de las tablas, que salta la RLS.</summary>
    private static async Task ComprobarIdentidadDeRuntimeAsync(CaeManagerDbContext contexto)
    {
        var conexion = (NpgsqlConnection)contexto.Database.GetDbConnection();
        await contexto.Database.OpenConnectionAsync();
        try
        {
            await using var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion);
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");
        }
        finally
        {
            await contexto.Database.CloseConnectionAsync();
        }
    }

    /// <summary>Contexto de runtime con el contexto firmado de <paramref name="usuario"/> en <paramref name="tenantActual"/>.</summary>
    private CaeManagerDbContext ContextoRuntime(TenantActualAmbiental tenantActual, CurrentUserServiceFalso usuario)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion),
                npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantActual),
                new TenantRlsConnectionInterceptor(tenantActual, new SinTenantSeleccionado(), usuario,
                    BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private CaeManagerDbContext ContextoPropietarioDeLaBase(Guid? tenant)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
