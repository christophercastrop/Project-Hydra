using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Commands.EliminarEmpresa;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontrata;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Vehiculos;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.Vehiculos;

/// <summary>
/// Una Empresa con Vehículos no se da de baja, con PostgreSQL: qué Vehículos cuentan, y la baja contra el alta o la
/// restauración de un Vehículo a la vez. En las carreras una transacción testigo retiene el candado hasta que las dos
/// operaciones lo esperan: sin él, una de las dos terminaría sin esperar y la prueba falla ahí.
/// </summary>
public class BajaDeEmpresaConVehiculosTests : IAsyncLifetime
{
    private readonly string _conexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_conexion);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_Vehiculo_activo_impide_la_baja_y_uno_de_la_papelera_no(bool subcontrata)
    {
        var (empresa, vehiculo) = await SembrarAsync(_tenant, subcontrata, eliminado: false);

        (await DarDeBajaAsync(empresa, subcontrata)).Error.Codigo
            .Should().Be(subcontrata ? "Subcontrata.TieneVehiculos" : "Empresa.TieneVehiculos");
        (await EstadoAsync(empresa, vehiculo)).Should().Be((true, true));

        await using (var contexto = CrearContexto(_tenant))
        {
            (await contexto.Vehiculos.SingleAsync(v => v.Id == vehiculo)).MarcarComoEliminado(Guid.NewGuid());
            await contexto.SaveChangesAsync();
        }

        (await DarDeBajaAsync(empresa, subcontrata)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Los_Vehiculos_de_otra_Empresa_o_de_otro_Tenant_propietario_no_impiden_la_baja()
    {
        await SembrarAsync(Guid.NewGuid(), subcontrata: false, eliminado: false);
        await SembrarAsync(_tenant, subcontrata: true, eliminado: false);
        var (empresa, _) = await SembrarAsync(_tenant, subcontrata: false, eliminado: true, matricula: "5678DEF");

        (await DarDeBajaAsync(empresa, subcontrata: false)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_baja_y_el_alta_o_la_restauracion_de_un_Vehiculo_a_la_vez_no_confirman_las_dos(bool subcontrata, bool restaurar)
    {
        var (empresa, eliminado) = await SembrarAsync(_tenant, subcontrata, eliminado: true);
        await using var testigo = CrearContexto(_tenant);
        await using var transaccion = await testigo.Database.BeginTransactionAsync();
        var clave = CandadoEmpresaPropia.Espacio + _tenant;
        await testigo.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");

        var baja = DarDeBajaAsync(empresa, subcontrata);
        var vehiculo = restaurar ? RestaurarAsync(eliminado) : CrearAsync(empresa, subcontrata);
        var esperan = await EsperanElCandadoAsync(clave, 2, baja, vehiculo);
        await transaccion.CommitAsync();

        var resultados = await Task.WhenAll(baja, vehiculo);
        esperan.Should().BeTrue("las dos comprueban y guardan bajo el mismo candado");
        resultados.Count(r => r.EsExitoso).Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Vehiculos.AnyAsync(v => v.EmpresaId == empresa || v.SubcontrataId == empresa))
            .Should().Be(await lectura.Empresas.AnyAsync(e => e.Id == empresa), "un Vehículo activo tiene su Empresa activa");
    }

    private async Task<Result> DarDeBajaAsync(Guid empresa, bool subcontrata)
    {
        await using var contexto = CrearContexto(_tenant);
        var repositorio = new EmpresaRepository(contexto);
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        return subcontrata
            ? await new EliminarSubcontrataCommandHandler(repositorio, new AlcanceDatosServiceFalso(), contexto, usuario,
                Limite(contexto), new InvalidadorAlcanceInerte()).Handle(new(empresa), CancellationToken.None)
            : await new EliminarEmpresaCommandHandler(repositorio, new AlcanceDatosServiceFalso(), contexto, usuario,
                Limite(contexto), new InvalidadorAlcanceInerte()).Handle(new(empresa), CancellationToken.None);
    }

    private async Task<Result> CrearAsync(Guid empresa, bool subcontrata)
    {
        await using var contexto = CrearContexto(_tenant);
        return await new CrearVehiculoCommandHandler(new VehiculoRepository(contexto), contexto, new AlcanceDatosServiceFalso(), contexto,
                Limite(contexto), new InvalidadorAlcanceInerte())
            .Handle(new CrearVehiculoCommand(subcontrata ? null : empresa, subcontrata ? empresa : null, "Furgoneta", "Transit", "9999ZZZ"),
                CancellationToken.None);
    }

    private async Task<Result> RestaurarAsync(Guid vehiculo)
    {
        await using var contexto = CrearContexto(_tenant);
        return await new RestaurarVehiculoCommandHandler(contexto, new TenantActualAmbiental { TenantId = _tenant },
                new AlcanceDatosServiceFalso(), contexto, contexto, Limite(contexto), new InvalidadorAlcanceInerte())
            .Handle(new RestaurarVehiculoCommand(vehiculo), CancellationToken.None);
    }

    private LimiteEmpresaPropia Limite(CaeManagerDbContext contexto)
    {
        var actual = new TenantActualAmbiental { TenantId = _tenant };
        return new(contexto, actual, new AlertaOperativaInerte(),
            new CandadoEmpresaPropia(contexto, new TransaccionDeComando(contexto), actual));
    }

    private async Task<bool> EsperanElCandadoAsync(string clave, int esperados, params Task[] operaciones)
    {
        await using var lectura = CrearContexto(_tenant);
        for (var intento = 0; intento < 300 && !operaciones.Any(o => o.IsCompleted); intento++)
        {
            var esperando = await lectura.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value"
                FROM pg_locks l
                JOIN pg_database d ON d.oid = l.database
                WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = current_database()
                  AND ((l.classid::bigint << 32) | l.objid::bigint) = hashtextextended({clave}, 0)
                """).SingleAsync();
            if (esperando >= esperados) return true;
            await Task.Delay(100);
        }

        return false;
    }

    private async Task<(bool EmpresaActiva, bool VehiculoActivo)> EstadoAsync(Guid empresa, Guid vehiculo)
    {
        await using var lectura = CrearContexto(_tenant);
        return (await lectura.Empresas.AnyAsync(e => e.Id == empresa), await lectura.Vehiculos.AnyAsync(v => v.Id == vehiculo));
    }

    private async Task<(Guid Empresa, Guid Vehiculo)> SembrarAsync(
        Guid tenant, bool subcontrata, bool eliminado, string matricula = "1234ABC")
    {
        await using var contexto = CrearContexto(tenant);
        var empresa = subcontrata
            ? Empresa.CrearComoSubcontrata("Grúas Ficticias, S.L.", null, "Gestionada")
            : Empresa.CrearComoContraparte("Montajes Ficticios, S.L.", "B12345674");
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();
        var vehiculo = subcontrata
            ? Vehiculo.DeSubcontrata(empresa.Id, "Camión", "Atego", matricula)
            : Vehiculo.DeEmpresa(empresa.Id, "Camión", "Atego", matricula);
        if (eliminado)
            vehiculo.MarcarComoEliminado(Guid.NewGuid());
        contexto.Vehiculos.Add(vehiculo);
        await contexto.SaveChangesAsync();
        return (empresa.Id, vehiculo.Id);
    }

    private CaeManagerDbContext CrearContexto(Guid tenant)
    {
        var actual = new TenantActualAmbiental { TenantId = tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_conexion, o => o.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(actual)).Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), actual);
    }
}
