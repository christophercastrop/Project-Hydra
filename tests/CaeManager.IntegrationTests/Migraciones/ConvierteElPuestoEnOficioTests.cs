using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

/// <summary>
/// La migración de datos que convierte cada Puesto distinto de cada Empresa en un Oficio y lo asigna a sus Trabajadores.
/// Parte del esquema anterior, creado desde cero y con Puestos sembrados. Las pruebas solo leen el resultado, así que
/// comparten una base.
/// </summary>
public class ConvierteElPuestoEnOficioTests(ConvierteElPuestoEnOficioTests.BaseConvertida datos)
    : IClassFixture<ConvierteElPuestoEnOficioTests.BaseConvertida>
{
    [Fact]
    public async Task La_migracion_crea_un_oficio_por_puesto_distinto_de_cada_empresa_y_lo_asigna()
    {
        await using var db = datos.CrearContexto(datos.TenantA);

        var oficios = await db.OficiosEmpresa.Where(o => o.EmpresaId == datos.EmpresaA).Select(o => o.Nombre).ToListAsync();
        oficios.Should().HaveCount(2, "«Soldador» y «  SOLDADOR  » son el mismo oficio").And.Contain("Pintor");

        var trabajadores = await db.Trabajadores.ToListAsync();
        trabajadores.Where(t => t.EmpresaId == datos.EmpresaA).Should().OnlyContain(t => t.OficioEmpresaId != null);
        trabajadores.Single(t => t.Dni == "77189989B").Puesto.Should().Be("SOLDADOR", "la migración no toca el Puesto (el dominio ya lo guardó sin espacios en los extremos)");
        trabajadores.Single(t => t.SubcontrataId == datos.SubcontrataA).OficioEmpresaId.Should().BeNull();
        (await db.OficiosEmpresa.CountAsync(o => o.EmpresaId == datos.OtraEmpresaA)).Should().Be(0);
    }

    [Fact]
    public async Task La_migracion_separa_tenants_ignora_mayusculas_y_tabuladores_y_deja_fuera_eliminados_y_anonimizados()
    {
        await using var c = datos.CrearContexto(datos.TenantC);

        var oficios = await c.OficiosEmpresa.Where(o => o.EmpresaId == datos.EmpresaC).ToListAsync();
        oficios.Select(o => o.Nombre.ToLowerInvariant()).Should().BeEquivalentTo(["soldador", "peón"],
            "«Peón», «PEÓN» y «\\t peón \\t» son el mismo Oficio; el eliminado (Gruista) y el anonimizado (Encofrador) no crean ninguno");
        oficios.Should().OnlyContain(o => o.TenantId == datos.TenantC);

        await using var a = datos.CrearContexto(datos.TenantA);
        var soldadorA = await a.OficiosEmpresa.SingleAsync(o => o.EmpresaId == datos.EmpresaA && o.Nombre.ToLower() == "soldador");
        soldadorA.Id.Should().NotBe(oficios.Single(o => o.Nombre == "Soldador").Id, "el mismo Puesto en dos Tenants da dos Oficios");

        var trabajadores = await c.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == datos.TenantC).ToListAsync();
        var peon = oficios.Single(o => o.Nombre.ToLowerInvariant() == "peón").Id;
        trabajadores.Where(t => t.Dni is "22222222J" or "33333333P" or "55555555K").Should().OnlyContain(t => t.OficioEmpresaId == peon);
        trabajadores.Single(t => t.Dni == "44444444A").OficioEmpresaId.Should().BeNull("un Trabajador eliminado no recibe Oficio");
        trabajadores.Single(t => t.Dni == "66666666Q").OficioEmpresaId.Should().BeNull("un Trabajador anonimizado no recibe Oficio");
    }

    public sealed class BaseConvertida : IAsyncLifetime
    {
        private const string MigracionAnterior = "20261018182902_AnadeContactoEmergenciaATrabajador";

        private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia();

        internal Guid TenantA { get; } = Guid.NewGuid();
        internal Guid TenantC { get; } = Guid.NewGuid();
        internal Guid EmpresaA { get; private set; }
        internal Guid EmpresaC { get; private set; }
        internal Guid OtraEmpresaA { get; private set; }
        internal Guid SubcontrataA { get; private set; }

        public async Task InitializeAsync()
        {
            // Esquema anterior a la migración, con Puestos sembrados, para que la migración de datos tenga qué convertir.
            await using (var real = CrearContexto(TenantA))
                await real.GetService<IMigrator>().MigrateAsync(MigracionAnterior);

            await using (var anterior = CrearContextoAnterior(TenantA))
            {
                var empresa = new Empresa("Montajes A S.L.", "B12345674");
                var otra = new Empresa("Otra A S.L.", "B87654323");
                var subcontrata = new Empresa("Subcontrata A S.L.", "B10380186");
                anterior.Empresas.AddRange(empresa, otra, subcontrata);
                await anterior.SaveChangesAsync();
                anterior.Trabajadores.AddRange(
                    Trabajador.DeEmpresa(empresa.Id, "Ana", "Uno", "12345678Z", puesto: "Soldador"),
                    Trabajador.DeEmpresa(empresa.Id, "Luis", "Dos", "77189989B", puesto: "  SOLDADOR  "),
                    Trabajador.DeEmpresa(empresa.Id, "Eva", "Tres", "00000000T", puesto: "Pintor"),
                    Trabajador.DeSubcontrata(subcontrata.Id, "Sara", "Cuatro", "11111111H"));
                await anterior.SaveChangesAsync();
                (EmpresaA, OtraEmpresaA, SubcontrataA) = (empresa.Id, otra.Id, subcontrata.Id);
            }

            // Tenant C: el mismo Puesto que en el Tenant A (cada Tenant tiene su Oficio), mayúsculas con tilde, un
            // eliminado y un anonimizado (fuera de la migración) y un Puesto con tabuladores escrito por debajo del dominio.
            await using (var anterior = CrearContextoAnterior(TenantC))
            {
                var empresa = new Empresa("Montajes C S.L.", "B12345674");
                anterior.Empresas.Add(empresa);
                await anterior.SaveChangesAsync();
                var eliminado = Trabajador.DeEmpresa(empresa.Id, "Elio", "Borrado", "44444444A", puesto: "Gruista");
                anterior.Trabajadores.AddRange(
                    Trabajador.DeEmpresa(empresa.Id, "Carla", "Uno", "12345678Z", puesto: "Soldador"),
                    Trabajador.DeEmpresa(empresa.Id, "Pedro", "Dos", "22222222J", puesto: "Peón"),
                    Trabajador.DeEmpresa(empresa.Id, "Pablo", "Tres", "33333333P", puesto: "PEÓN"),
                    Trabajador.DeEmpresa(empresa.Id, "Tania", "Cuatro", "55555555K", puesto: "Peón"),
                    Trabajador.DeEmpresa(empresa.Id, "Ane", "Cinco", "66666666Q", puesto: "Encofrador"),
                    eliminado);
                await anterior.SaveChangesAsync();
                eliminado.MarcarComoEliminado(Guid.NewGuid());
                await anterior.SaveChangesAsync();
                EmpresaC = empresa.Id;
            }

            await EjecutarComoMigradorAsync("""
                UPDATE "Trabajadores" SET "Puesto" = E'\t peón \t' WHERE "Dni" = '55555555K';
                UPDATE "Trabajadores" SET "AnonimizadoEnUtc" = now() WHERE "Dni" = '66666666Q';
                """);

            await using (var real = CrearContexto(TenantA))
                await real.Database.MigrateAsync();
        }

        public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

        private DbContextOptions<CaeManagerDbContext> Opciones(TenantActualAmbiental tenant) =>
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadena, p => p.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor())
                .Options;

        internal CaeManagerDbContext CrearContexto(Guid tenantId)
        {
            var tenant = new TenantActualAmbiental { TenantId = tenantId };
            return new(Opciones(tenant), new EphemeralDataProtectionProvider(), tenant);
        }

        private ContextoAnteriorALaMarcaDePrincipal CrearContextoAnterior(Guid tenantId)
        {
            var tenant = new TenantActualAmbiental { TenantId = tenantId };
            return new(Opciones(tenant), new EphemeralDataProtectionProvider(), tenant);
        }

        private async Task EjecutarComoMigradorAsync(string sql)
        {
            await using var conexion = new NpgsqlConnection(_cadena);
            await conexion.OpenAsync();
            await using var comando = conexion.CreateCommand();
            comando.CommandText = sql;
            await comando.ExecuteNonQueryAsync();
        }
    }
}
