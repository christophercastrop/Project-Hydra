using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

/// <summary>
/// D7 (2026-11-17, con la excepción del certificado de aptitud del 2026-12-19): fuera de Development, un Tenant sembrado nace
/// sin los demás tipos de salud. Se ejecutan las siembras reales contra PostgreSQL, bajo el rol de runtime, y se lee como
/// propietario, sin RLS. Development es el control: ahí el catálogo es completo.
/// </summary>
public class SiembrasConCatalogoReducidoTests(SiembrasConCatalogoReducidoTests.SiembraDeDevelopment development)
    : IClassFixture<SiembrasConCatalogoReducidoTests.SiembraDeDevelopment>
{
    /// <summary>
    /// La siembra completa de Development, hecha una vez: la lee el control de la teoría y es el punto de partida de la repetición
    /// fuera de Development, que exige no cambiar nada. En cualquier orden, los dos ven el catálogo que dejó.
    /// </summary>
    public sealed class SiembraDeDevelopment : IAsyncLifetime
    {
        internal ArnesDeArranqueRuntime Arnes { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            Arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true, segundoTenantActivo: true);
            await SembrarAsync(Arnes, "Development", todas: true);
        }

        public async Task DisposeAsync()
        {
            if (Arnes is not null)
                await Arnes.DisposeAsync();
        }
    }

    private const string Aptitud = "Certificado de aptitud médica";

    /// <summary>
    /// Production es staging: solo corren las dos siembras que no se niegan ahí. Con otro nombre de entorno corren todas.
    /// </summary>
    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", true)]
    [InlineData("Development", true)]
    public async Task Cada_siembra_termina_con_el_catalogo_que_toca_a_su_entorno(string entorno, bool todas)
    {
        await using var propio = entorno == "Development"
            ? null
            : await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: true, segundoTenantActivo: true);
        if (propio is not null)
            await SembrarAsync(propio, entorno, todas);

        await using var conexion = new NpgsqlConnection((propio ?? development.Arnes).CadenaPropietario);
        await conexion.OpenAsync();
        // Solo los Tenants que crean las siembras: el inicial lleva el catálogo de las migraciones.
        var deSaludPorTenant = await LeerAsync(conexion, """
            SELECT t."Nombre", string_agg(d."Nombre", '|' ORDER BY d."Nombre")
            FROM "Tenants" t JOIN "TiposDocumento" d ON d."TenantId" = t."Id"
            WHERE d."Sensibilidad"::text = 'CategoriaEspecialSalud' AND t."Id" <> '00000000-0000-0000-0000-000000000001'
            GROUP BY t."Nombre"
            """);

        deSaludPorTenant.Keys.Should().Contain([DelegacionDemoSeeder.NombreTenantConsultora, DelegacionDemoSeeder.NombreTenantRefrielectric,
            DelegacionDemoSeeder.NombreTenantClienteDemo, DelegacionDemoSeeder.NombreTenantClienteDemo2,
            DelegacionDemoSeeder.NombreTenantClienteDemo3, SegundoTenantSeeder.NombreSegundoTenant]);
        if (todas)
            deSaludPorTenant.Keys.Should().Contain([.. CatalogoEscenariosDireccionDemo.Ramas.Select(r => r.NombreTenant),
                GestorCaeCarteraMultiTenantSeeder.NombreTenantOperador]);
        if (entorno == "Development")
            deSaludPorTenant.Values.Should().OnlyContain(n => n.Split('|', StringSplitOptions.None).Length == 3, "control: el completo trae tres");
        else
            deSaludPorTenant.Values.Should().OnlyContain(n => n == Aptitud);

        // La siembra llegó al final: los tres Tenants con datos quedan marcados como completos y con Documentos.
        var documentos = await LeerAsync(conexion, """
            SELECT t."Nombre", count(*)::text FROM "Tenants" t JOIN "Documentos" d ON d."TenantId" = t."Id"
            WHERE t."DatosDemoCompletadosEnUtc" IS NOT NULL GROUP BY t."Nombre"
            """);
        documentos.Keys.Should().Contain([DelegacionDemoSeeder.NombreTenantRefrielectric,
            DelegacionDemoSeeder.NombreTenantClienteDemo, DelegacionDemoSeeder.NombreTenantClienteDemo2]);
    }

    [Fact]
    public async Task Repetir_la_siembra_fuera_de_Development_no_toca_un_Tenant_que_ya_tiene_el_catalogo_completo()
    {
        var arnes = development.Arnes;
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        var antes = await HuellasAsync(conexion);

        await SembrarAsync(arnes, "Staging", todas: true);

        antes.Should().ContainKeys("TiposDocumento", "Documentos");
        antes.Count.Should().BeGreaterThan(5, "control: todo lo que apunta a un tipo de documento entra en la huella");
        (await HuellasAsync(conexion)).Should().BeEquivalentTo(antes);
    }

    private static async Task SembrarAsync(ArnesDeArranqueRuntime arnes, string entorno, bool todas)
    {
        // Fuera de Development las credenciales de demo se configuran explícitamente, con cualquier valor.
        var configuracion = new ConfigurationBuilder()
            .AddConfiguration(arnes.Servicios.GetRequiredService<IConfiguration>())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DatosPrueba:Contrasena"] = CredencialesDemo.ContrasenaPorDefecto,
                ["DatosPrueba:ClaveApiActiva"] = CredencialesDemo.ClaveApiActivaPorDefecto,
                ["DatosPrueba:ClaveApiRevocada"] = CredencialesDemo.ClaveApiRevocadaPorDefecto,
                [SegundoTenantSeeder.ClaveContrasenaConfiguracion] = SegundoTenantSeeder.ContrasenaAdministradorSegundoTenant,
                [EscenariosDireccionDemoSeeder.ClaveConfiguracion] = todas ? "true" : "false",
                [Fichas360DemoSeeder.ClaveConfiguracion] = todas ? "true" : "false",
                [GestorCaeCarteraMultiTenantSeeder.ClaveConfiguracion] = todas ? "true" : "false",
            })
            .Build();
        var host = new EntornoDePrueba(entorno);
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        var contexto = sp.GetRequiredService<CaeManagerDbContext>();
        var usuarios = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var cuentas = sp.GetRequiredService<IUserStore<ApplicationUser>>();

        // El orden de Program.cs.
        await DelegacionDemoSeeder.SeedAsync(contexto, usuarios, cuentas, configuracion, host, NullLogger.Instance);
        await EscenariosDireccionDemoSeeder.SeedAsync(contexto, usuarios, configuracion, host, NullLogger.Instance);
        await Fichas360DemoSeeder.SeedAsync(contexto, configuracion, host, NullLogger.Instance);
        await GestorCaeCarteraMultiTenantSeeder.SeedAsync(contexto, usuarios, configuracion, host, NullLogger.Instance);
        await SegundoTenantSeeder.SeedAsync(contexto, usuarios, cuentas, configuracion, host, NullLogger.Instance);
    }

    /// <summary>El contenido de los tipos de documento y de toda tabla que apunta a uno.</summary>
    private static async Task<Dictionary<string, string>> HuellasAsync(NpgsqlConnection conexion)
    {
        var tablas = await LeerAsync(conexion, """
            SELECT DISTINCT c.table_name::text, '' FROM information_schema.columns c
            JOIN information_schema.tables t USING (table_schema, table_name)
            WHERE c.table_schema = 'public' AND t.table_type = 'BASE TABLE'
              AND (c.column_name = 'TipoDocumentoId' OR c.table_name = 'TiposDocumento')
            """);
        var huellas = new Dictionary<string, string>();
        foreach (var tabla in tablas.Keys)
            huellas[tabla] = (await LeerAsync(conexion,
                $"""SELECT 'h', count(*)::text || ' ' || coalesce(md5(string_agg(f::text, '|' ORDER BY f::text)), '') FROM "{tabla}" f"""))["h"];
        return huellas;
    }

    private static async Task<Dictionary<string, string>> LeerAsync(NpgsqlConnection conexion, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexion);
        await using var lector = await comando.ExecuteReaderAsync();
        var filas = new Dictionary<string, string>();
        while (await lector.ReadAsync())
            filas[lector.GetString(0)] = lector.GetString(1);
        return filas;
    }
}
