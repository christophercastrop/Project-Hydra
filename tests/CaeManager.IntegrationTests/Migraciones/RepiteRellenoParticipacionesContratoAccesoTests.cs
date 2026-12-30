using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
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
/// IN-44, parte 2a: el relleno repetido. Se deshace la migración, se siembra un contrato sin participación (como los que da de
/// alta la ranura anterior durante el relevo azul/verde) y otro que ya tiene la suya, con otra Empresa contratista, y se vuelve
/// a aplicar. Solo el primero gana una participación; el segundo no se duplica. Después, las consultas que usan los lectores de
/// Application (<c>SelectMany</c> y <c>Any</c> sobre las participaciones, con <c>Include</c>) se traducen y
/// devuelven lo esperado en PostgreSQL.
/// </summary>
public class RepiteRellenoParticipacionesContratoAccesoTests : IAsyncLifetime
{
    private const string Migracion = "RepiteRellenoParticipacionesContratoAcceso";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tenant = new("Tenant TCE");
    private readonly DateOnly _inicio = new(2026, 9, 1);

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Rellena_solo_los_contratos_sin_participacion_y_los_lectores_llegan_por_ellas()
    {
        await using (var contexto = Contexto())
        {
            var migraciones = contexto.Database.GetMigrations().ToList();
            var indice = migraciones.FindIndex(m => m.EndsWith($"_{Migracion}", StringComparison.Ordinal));
            indice.Should().BeGreaterThan(0);
            await contexto.GetService<IMigrator>().MigrateAsync(migraciones[indice - 1]);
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
            var centroTitular = new Centro(empresaCliente.Id, empresaCliente.Id, "Centro de trabajo del Cliente empresarial");
            contexto.Centros.Add(centroTitular);
            await contexto.SaveChangesAsync();
            (cliente, centro, contratista, otra) = (empresaCliente.Id, centroTitular.Id, empresaContratista.Id, empresaOtra.Id);
        }

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        var sinParticipacion = await ContratoAsync(conexion, cliente, centro, contratista);
        var conParticipacion = await ContratoAsync(conexion, cliente, centro, contratista);
        await ParticipacionAsync(conexion, conParticipacion, cliente, otra);

        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

        var filas = await ParticipacionesAsync(conexion);
        filas.Should().BeEquivalentTo(new[]
        {
            (sinParticipacion, contratista, "Activa", _inicio),
            (conParticipacion, otra, "Activa", _inicio.AddDays(3)),
        }, "el relleno solo crea la del contrato que no tenía ninguna, y no duplica ni corrige la que ya existía");

        await using var lectura = Contexto();
        var elegibles = await lectura.ContratosAcceso
            .SelectMany(c => c.Participaciones).Select(p => p.EmpresaContratistaId).Distinct().ToListAsync();
        elegibles.Should().BeEquivalentTo([contratista, otra]);

        var deOtra = await lectura.ContratosAcceso
            .Where(c => c.Participaciones.Any(p => p.EmpresaContratistaId == otra && p.Estado == EstadoParticipacionContrato.Activa))
            .Include(c => c.Participaciones)
            .ToListAsync();
        deOtra.Should().ContainSingle().Which.Id.Should().Be(conParticipacion);
        deOtra[0].EmpresaContratistaId.Should().Be(contratista, "la columna de compatibilidad no cambia");
        deOtra[0].Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal([otra]);
    }

    private async Task<Guid> ContratoAsync(NpgsqlConnection conexion, Guid cliente, Guid centro, Guid contratista)
    {
        var id = Guid.NewGuid();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            INSERT INTO "ContratosAcceso" ("Id", "TenantId", "ClienteEmpresarialId", "CentroId", "EmpresaContratistaId", "FechaInicio",
                                           "Estado", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, @tenant, @cliente, @centro, @contratista, @inicio, 'Activo', @version, now(), false);
            """;
        comando.Parameters.AddWithValue("id", id);
        comando.Parameters.AddWithValue("tenant", _tenant.Id);
        comando.Parameters.AddWithValue("cliente", cliente);
        comando.Parameters.AddWithValue("centro", centro);
        comando.Parameters.AddWithValue("contratista", contratista);
        comando.Parameters.AddWithValue("inicio", _inicio);
        comando.Parameters.AddWithValue("version", Guid.NewGuid());
        await comando.ExecuteNonQueryAsync();
        return id;
    }

    private async Task ParticipacionAsync(NpgsqlConnection conexion, Guid contrato, Guid cliente, Guid empresa)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                "EmpresaContratistaId", "Estado", "FechaAlta", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, @tenant, @contrato, @cliente, @empresa, 'Activa', @alta, @version, now(), false);
            """;
        comando.Parameters.AddWithValue("id", Guid.NewGuid());
        comando.Parameters.AddWithValue("tenant", _tenant.Id);
        comando.Parameters.AddWithValue("contrato", contrato);
        comando.Parameters.AddWithValue("cliente", cliente);
        comando.Parameters.AddWithValue("empresa", empresa);
        comando.Parameters.AddWithValue("alta", _inicio.AddDays(3));
        comando.Parameters.AddWithValue("version", Guid.NewGuid());
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task<List<(Guid Contrato, Guid Empresa, string Estado, DateOnly FechaAlta)>> ParticipacionesAsync(
        NpgsqlConnection conexion)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            SELECT "ContratoAccesoId", "EmpresaContratistaId", "Estado", "FechaAlta" FROM "ParticipacionesContratoAcceso";
            """;
        var filas = new List<(Guid, Guid, string, DateOnly)>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            filas.Add((lector.GetGuid(0), lector.GetGuid(1), lector.GetString(2), lector.GetFieldValue<DateOnly>(3)));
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
