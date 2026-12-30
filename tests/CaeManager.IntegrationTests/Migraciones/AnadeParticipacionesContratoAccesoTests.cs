using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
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
/// IN-44, parte 1: relleno de las participaciones. Se deshace la migración, se siembran contratos como los que ya hay en
/// staging y producción (de dos Tenants, uno eliminado y uno finalizado) y se vuelve a aplicar. Cada contrato tiene que
/// quedar con una participación activa con su Empresa contratista, desde su inicio, visible solo en su Tenant.
/// </summary>
public class AnadeParticipacionesContratoAccesoTests : IAsyncLifetime
{
    private const string Migracion = "AnadeParticipacionesContratoAcceso";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tenantA = new("Tenant TCE A");
    private readonly Tenant _tenantB = new("Tenant TCE B");
    private readonly DateOnly _inicio = new(2026, 9, 1);

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Crea_una_participacion_activa_por_contrato_incluidos_los_eliminados_y_los_finalizados()
    {
        await using (var contexto = Contexto(_tenantA.Id))
        {
            var migrador = contexto.GetService<IMigrator>();
            var migraciones = contexto.Database.GetMigrations().ToList();
            var indice = migraciones.FindIndex(m => m.EndsWith($"_{Migracion}", StringComparison.Ordinal));
            indice.Should().BeGreaterThan(0);
            await migrador.MigrateAsync(migraciones[indice - 1]);
            contexto.Tenants.AddRange(_tenantA, _tenantB);
            await contexto.SaveChangesAsync();
        }

        var (clienteA, centroA, contratistaA, otraA) = await SembrarEmpresasAsync(_tenantA.Id);
        var (clienteB, centroB, contratistaB, _) = await SembrarEmpresasAsync(_tenantB.Id);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        var vigente = await ContratoAsync(conexion, _tenantA.Id, clienteA, centroA, contratistaA, "Activo", cierre: null, eliminado: false);
        var finalizado = await ContratoAsync(conexion, _tenantA.Id, clienteA, centroA, otraA, "Finalizado", cierre: _inicio.AddDays(20), eliminado: false);
        var eliminado = await ContratoAsync(conexion, _tenantA.Id, clienteA, centroA, contratistaA, "Cancelado", cierre: null, eliminado: true);
        var deB = await ContratoAsync(conexion, _tenantB.Id, clienteB, centroB, contratistaB, "Activo", cierre: null, eliminado: false);

        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

        var filas = await ParticipacionesAsync(conexion);
        filas.Select(f => f.Contrato).Should().BeEquivalentTo([vigente, finalizado, eliminado, deB], "una por contrato, sin excepción");
        filas.Should().OnlyContain(f => f.Estado == "Activa" && f.FechaAlta == _inicio && f.FechaRetirada == null && !f.EstaEliminado);
        filas.Single(f => f.Contrato == vigente).Should().Be(
            new Fila(vigente, _tenantA.Id, clienteA, contratistaA, "Activa", _inicio, null, false));
        filas.Single(f => f.Contrato == finalizado).Empresa.Should().Be(otraA, "cada participación lleva la Empresa de su contrato");
        filas.Single(f => f.Contrato == deB).Should().Match<Fila>(f => f.Tenant == _tenantB.Id && f.Cliente == clienteB && f.Empresa == contratistaB);

        // Bajo el runtime, cada Tenant ve solo las suyas.
        await using var runtime = new NpgsqlConnection(_cadena);
        await runtime.OpenAsync();
        await using (var rol = runtime.CreateCommand())
        {
            rol.CommandText = "SET ROLE cae_app_runtime;";
            await rol.ExecuteNonQueryAsync();
        }
        await ContextoRlsDePruebas.FijarAsync(runtime, tenantId: _tenantB.Id);
        (await ParticipacionesAsync(runtime)).Select(f => f.Contrato).Should().Equal([deB]);
    }

    private async Task<(Guid Cliente, Guid Centro, Guid Contratista, Guid Otra)> SembrarEmpresasAsync(Guid tenantId)
    {
        var ordenes = new List<string>();
        await using var contexto = SiembraAnteriorAViaAlta.Crear(_cadena, tenantId, ordenes.Add);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial titular", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380194");
        var otra = new Empresa("Otra Empresa contratista", "B10380210");
        contexto.Empresas.AddRange(cliente, contratista, otra);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del titular");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        ordenes.Single(sql => sql.Contains("INSERT INTO \"Centros\"", StringComparison.Ordinal))
            .Should().NotContain("\"ViaAlta\"");
        return (cliente.Id, centro.Id, contratista.Id, otra.Id);
    }

    private async Task<Guid> ContratoAsync(
        NpgsqlConnection conexion, Guid tenant, Guid cliente, Guid centro, Guid contratista, string estado, DateOnly? cierre, bool eliminado)
    {
        var id = Guid.NewGuid();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            INSERT INTO "ContratosAcceso" ("Id", "TenantId", "ClienteEmpresarialId", "CentroId", "EmpresaContratistaId", "FechaInicio",
                                           "FechaCierreReal", "Estado", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, @tenant, @cliente, @centro, @contratista, @inicio, @cierre, @estado, @version, now(), @eliminado);
            """;
        comando.Parameters.AddWithValue("id", id);
        comando.Parameters.AddWithValue("tenant", tenant);
        comando.Parameters.AddWithValue("cliente", cliente);
        comando.Parameters.AddWithValue("centro", centro);
        comando.Parameters.AddWithValue("contratista", contratista);
        comando.Parameters.AddWithValue("inicio", _inicio);
        comando.Parameters.AddWithValue("cierre", cierre is { } c ? c : DBNull.Value);
        comando.Parameters.AddWithValue("estado", estado);
        comando.Parameters.AddWithValue("version", Guid.NewGuid());
        comando.Parameters.AddWithValue("eliminado", eliminado);
        await comando.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<List<Fila>> ParticipacionesAsync(NpgsqlConnection conexion)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            SELECT "ContratoAccesoId", "TenantId", "ClienteEmpresarialId", "EmpresaContratistaId", "Estado", "FechaAlta",
                   "FechaRetirada", "EstaEliminado"
              FROM "ParticipacionesContratoAcceso";
            """;
        var filas = new List<Fila>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            filas.Add(new Fila(
                lector.GetGuid(0), lector.GetGuid(1), lector.GetGuid(2), lector.GetGuid(3), lector.GetString(4),
                lector.GetFieldValue<DateOnly>(5), lector.IsDBNull(6) ? null : lector.GetFieldValue<DateOnly>(6), lector.GetBoolean(7)));
        }
        return filas;
    }

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed record Fila(
        Guid Contrato, Guid Tenant, Guid Cliente, Guid Empresa, string Estado, DateOnly FechaAlta, DateOnly? FechaRetirada, bool EstaEliminado);
}
