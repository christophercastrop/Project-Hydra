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
/// IN-44, parte 2b1: el relleno del Tenant TEC en las participaciones. Se deshace la migración y se siembran, como los deja
/// la versión anterior, un contrato vinculado con dos participaciones (la de su Empresa contratista y la de otra) y un
/// contrato sin vincular. Al aplicarla, solo la participación de la Empresa contratista del contrato vinculado toma su
/// Tenant TEC. Después, deshacerla y volver a aplicarla deja lo mismo.
/// </summary>
public class AnadeTenantContratistaAParticipacionesTests : IAsyncLifetime
{
    private const string Migracion = "AnadeTenantContratistaAParticipaciones";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tenant = new("Tenant TCE");
    private readonly Guid _tec = Guid.NewGuid();
    private readonly DateOnly _inicio = new(2026, 9, 1);

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Rellena_solo_las_participaciones_de_la_Empresa_contratista_de_un_contrato_vinculado()
    {
        string anterior;
        await using (var contexto = Contexto())
        {
            var migraciones = contexto.Database.GetMigrations().ToList();
            var indice = migraciones.FindIndex(m => m.EndsWith($"_{Migracion}", StringComparison.Ordinal));
            indice.Should().BeGreaterThan(0);
            anterior = migraciones[indice - 1];
            await contexto.GetService<IMigrator>().MigrateAsync(anterior);
            contexto.Tenants.Add(_tenant);
            await contexto.SaveChangesAsync();
        }

        Guid cliente, centro, contratista, otra;
        await using (var contexto = SiembraAnteriorAViaAlta.Crear(_cadena, _tenant.Id))
        {
            var empresaCliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
            var empresaContratista = new Empresa("Empresa contratista", "B10380194");
            var empresaOtra = new Empresa("Otra Empresa contratista", "B10380210");
            contexto.Empresas.AddRange(empresaCliente, empresaContratista, empresaOtra);
            var centroDelCliente = new Centro(empresaCliente.Id, empresaCliente.Id, "Centro de trabajo del Cliente empresarial");
            contexto.Centros.Add(centroDelCliente);
            await contexto.SaveChangesAsync();
            (cliente, centro, contratista, otra) = (empresaCliente.Id, centroDelCliente.Id, empresaContratista.Id, empresaOtra.Id);
        }

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        var vinculado = await ContratoAsync(conexion, cliente, centro, contratista, _tec);
        var sinVincular = await ContratoAsync(conexion, cliente, centro, contratista, null);
        await ParticipacionAsync(conexion, vinculado, cliente, contratista);
        await ParticipacionAsync(conexion, vinculado, cliente, contratista, retirada: true);
        await ParticipacionAsync(conexion, vinculado, cliente, contratista, eliminada: true);
        await ParticipacionAsync(conexion, vinculado, cliente, otra);
        await ParticipacionAsync(conexion, sinVincular, cliente, contratista);

        // También la retirada y la eliminada: el vínculo es de la Empresa contratista del contrato, no de un estado.
        (Guid, Guid, Guid?)[] esperado =
        [
            (vinculado, contratista, _tec),
            (vinculado, contratista, _tec),
            (vinculado, contratista, _tec),
            (vinculado, otra, null),
            (sinVincular, contratista, null),
        ];

        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);
        (await VinculosAsync(conexion)).Should().BeEquivalentTo(esperado,
            "solo la participación de la Empresa contratista del contrato vinculado toma su Tenant TEC");

        await using (var contexto = Contexto())
            await contexto.GetService<IMigrator>().MigrateAsync(anterior);
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);
        (await VinculosAsync(conexion)).Should().BeEquivalentTo(esperado, "deshacerla y volver a aplicarla deja lo mismo");

        await using var lectura = Contexto();
        (await lectura.ParticipacionesContratoAcceso
                .Where(p => p.TenantContratistaId == _tec).Select(p => p.EmpresaContratistaId).ToListAsync())
            .Should().Equal([contratista, contratista], "el modelo EF lee la columna nueva; el filtro global quita la eliminada");
    }

    private async Task<Guid> ContratoAsync(NpgsqlConnection conexion, Guid cliente, Guid centro, Guid contratista, Guid? tec)
    {
        var id = Guid.NewGuid();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            INSERT INTO "ContratosAcceso" ("Id", "TenantId", "ClienteEmpresarialId", "CentroId", "EmpresaContratistaId", "FechaInicio",
                                           "Estado", "TenantContratistaId", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, @tenant, @cliente, @centro, @contratista, @inicio, 'Activo', @tec, @version, now(), false);
            """;
        comando.Parameters.AddWithValue("id", id);
        comando.Parameters.AddWithValue("tenant", _tenant.Id);
        comando.Parameters.AddWithValue("cliente", cliente);
        comando.Parameters.AddWithValue("centro", centro);
        comando.Parameters.AddWithValue("contratista", contratista);
        comando.Parameters.AddWithValue("inicio", _inicio);
        comando.Parameters.Add(new NpgsqlParameter("tec", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)tec ?? DBNull.Value });
        comando.Parameters.AddWithValue("version", Guid.NewGuid());
        await comando.ExecuteNonQueryAsync();
        return id;
    }

    private async Task ParticipacionAsync(
        NpgsqlConnection conexion, Guid contrato, Guid cliente, Guid empresa, bool retirada = false, bool eliminada = false)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                "EmpresaContratistaId", "Estado", "FechaAlta", "FechaRetirada", "RetiradaPorUsuarioId", "RetiradaEnUtc",
                "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, @tenant, @contrato, @cliente, @empresa, CASE WHEN @retirada THEN 'Retirada' ELSE 'Activa' END, @alta,
                CASE WHEN @retirada THEN @alta END, CASE WHEN @retirada THEN @id END, CASE WHEN @retirada THEN now() END,
                @version, now(), @eliminada);
            """;
        comando.Parameters.AddWithValue("retirada", retirada);
        comando.Parameters.AddWithValue("eliminada", eliminada);
        comando.Parameters.AddWithValue("id", Guid.NewGuid());
        comando.Parameters.AddWithValue("tenant", _tenant.Id);
        comando.Parameters.AddWithValue("contrato", contrato);
        comando.Parameters.AddWithValue("cliente", cliente);
        comando.Parameters.AddWithValue("empresa", empresa);
        comando.Parameters.AddWithValue("alta", _inicio);
        comando.Parameters.AddWithValue("version", Guid.NewGuid());
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task<List<(Guid Contrato, Guid Empresa, Guid? Tec)>> VinculosAsync(NpgsqlConnection conexion)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            SELECT "ContratoAccesoId", "EmpresaContratistaId", "TenantContratistaId" FROM "ParticipacionesContratoAcceso";
            """;
        var filas = new List<(Guid, Guid, Guid?)>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            filas.Add((lector.GetGuid(0), lector.GetGuid(1), await lector.IsDBNullAsync(2) ? null : lector.GetGuid(2)));
        return filas;
    }

    private CaeManagerDbContext Contexto()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }
}
