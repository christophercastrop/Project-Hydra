using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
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
/// IN-44, parte 2b2: el relleno de la participación en los registros de acceso que ya existían. Se deshace la migración y se
/// siembran, como los deja la versión anterior, registros de tres contratos: uno con su participación activa, uno sin
/// ninguna participación (dado de alta por una ranura anterior a la parte 1) y uno cuya Empresa contratista salió y volvió.
/// Al aplicarla, cada registro cita la participación que había empezado el día del registro, ninguno queda sin ella y la
/// tabla sigue siendo de solo inserción. Después, deshacerla y volver a aplicarla deja lo mismo.
/// </summary>
public class AnadeParticipacionARegistrosAccesoTests : IAsyncLifetime
{
    private const string Migracion = "AnadeParticipacionARegistrosAcceso";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tenant = new("Tenant TCE");
    private readonly Tenant _tec = new("Tenant TEC");
    private readonly Guid _trabajador = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly DateOnly _inicio = new(2026, 9, 1);

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Cada_registro_existente_cita_la_participacion_que_habia_empezado_y_la_tabla_sigue_siendo_de_solo_insercion()
    {
        string anterior;
        await using (var contexto = Contexto())
        {
            var migraciones = contexto.Database.GetMigrations().ToList();
            var indice = migraciones.FindIndex(m => m.EndsWith($"_{Migracion}", StringComparison.Ordinal));
            indice.Should().BeGreaterThan(0);
            anterior = migraciones[indice - 1];
            await contexto.GetService<IMigrator>().MigrateAsync(anterior);
            contexto.Tenants.AddRange(_tenant, _tec);
            await contexto.SaveChangesAsync();
        }

        Guid cliente, centro, contratista, credencial;
        await using (var contexto = SiembraAnteriorAViaAlta.Crear(_cadena, _tenant.Id))
        {
            var empresaCliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
            var empresaContratista = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(empresaCliente, empresaContratista);
            var centroDelCliente = new Centro(empresaCliente.Id, empresaCliente.Id, "Centro de trabajo del Cliente empresarial");
            contexto.Centros.Add(centroDelCliente);
            var emitida = CredencialAcceso.Emitir(
                new CredencialAcceso.Sujeto(_tec.Id, _trabajador, "Ana Pérez", "12345678Z"), _usuario, DateTime.UtcNow, serieAnterior: null);
            contexto.CredencialesAcceso.Add(emitida);
            await contexto.SaveChangesAsync();
            (cliente, centro, contratista, credencial) = (empresaCliente.Id, centroDelCliente.Id, empresaContratista.Id, emitida.Id);
        }

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();

        var conActiva = await ContratoAsync(conexion, cliente, centro, contratista);
        var activa = await ParticipacionAsync(conexion, conActiva, cliente, contratista, "Activa", _inicio);
        var deActiva = await RegistroAsync(conexion, centro, conActiva, contratista, credencial, _inicio.AddDays(2));

        var sinParticipacion = await ContratoAsync(conexion, cliente, centro, contratista);
        var deSinParticipacion = await RegistroAsync(conexion, centro, sinParticipacion, contratista, credencial, _inicio.AddDays(2));

        var conVuelta = await ContratoAsync(conexion, cliente, centro, contratista);
        var primera = await ParticipacionAsync(conexion, conVuelta, cliente, contratista, "Retirada", _inicio);
        var segunda = await ParticipacionAsync(conexion, conVuelta, cliente, contratista, "Activa", _inicio.AddDays(10));
        await ParticipacionAsync(conexion, conVuelta, cliente, contratista, "Anulada", _inicio.AddDays(1));
        var antesDeVolver = await RegistroAsync(conexion, centro, conVuelta, contratista, credencial, _inicio.AddDays(2));
        var trasVolver = await RegistroAsync(conexion, centro, conVuelta, contratista, credencial, _inicio.AddDays(12));
        // Las 23:30 UTC del día anterior a la vuelta son ya el día de la vuelta en Europe/Madrid.
        var laNocheDeLaVuelta = await RegistroAsync(
            conexion, centro, conVuelta, contratista, credencial, _inicio.AddDays(9), new TimeOnly(23, 30));

        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

        var creada = await ParticipacionUnicaAsync(conexion, sinParticipacion);
        var esperado = new Dictionary<Guid, Guid?>
        {
            [deActiva] = activa,
            [deSinParticipacion] = creada,
            [antesDeVolver] = primera,
            [trasVolver] = segunda,
            [laNocheDeLaVuelta] = segunda,
        };
        (await CitadasAsync(conexion)).Should().BeEquivalentTo(esperado,
            "cada registro cita la participación que había empezado ese día de negocio, la activa antes que la retirada, y nunca la anulada");

        await using (var corregir = new NpgsqlCommand("""UPDATE "RegistrosAcceso" SET "SujetoNombre" = 'Otro nombre';""", conexion))
        {
            var fallo = (await FluentActions.Awaiting(() => corregir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>()).Which;
            fallo.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "el relleno deja activo registro_acceso_solo_insercion");
        }

        await using (var contexto = Contexto())
            await contexto.GetService<IMigrator>().MigrateAsync(anterior);
        await BaseDatosPostgresDePruebas.MigrarAsync(_cadena);
        (await CitadasAsync(conexion)).Should().BeEquivalentTo(esperado, "deshacerla y volver a aplicarla deja lo mismo");

        await using var lectura = Contexto();
        (await lectura.RegistrosAcceso.Where(r => r.Id == trasVolver).Select(r => r.ParticipacionContratoAccesoId).SingleAsync())
            .Should().Be(segunda, "el modelo EF lee la columna nueva");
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

    private async Task<Guid> ParticipacionAsync(
        NpgsqlConnection conexion, Guid contrato, Guid cliente, Guid empresa, string estado, DateOnly alta)
    {
        var id = Guid.NewGuid();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                "EmpresaContratistaId", "Estado", "FechaAlta", "FechaRetirada", "RetiradaPorUsuarioId", "RetiradaEnUtc",
                "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, @tenant, @contrato, @cliente, @empresa, @estado, @alta,
                CASE WHEN @estado = 'Retirada' THEN @alta END, CASE WHEN @estado <> 'Activa' THEN @usuario END,
                CASE WHEN @estado <> 'Activa' THEN now() END, @version, now(), false);
            """;
        comando.Parameters.AddWithValue("id", id);
        comando.Parameters.AddWithValue("tenant", _tenant.Id);
        comando.Parameters.AddWithValue("contrato", contrato);
        comando.Parameters.AddWithValue("cliente", cliente);
        comando.Parameters.AddWithValue("empresa", empresa);
        comando.Parameters.AddWithValue("estado", estado);
        comando.Parameters.AddWithValue("alta", alta);
        comando.Parameters.AddWithValue("usuario", _usuario);
        comando.Parameters.AddWithValue("version", Guid.NewGuid());
        await comando.ExecuteNonQueryAsync();
        return id;
    }

    // Sin la columna de la participación: es el esquema de la versión anterior.
    private async Task<Guid> RegistroAsync(
        NpgsqlConnection conexion, Guid centro, Guid contrato, Guid empresa, Guid credencial, DateOnly dia, TimeOnly? hora = null)
    {
        var id = Guid.NewGuid();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            INSERT INTO "RegistrosAcceso"
                ("Id", "TenantId", "CentroId", "ContratoAccesoId", "EmpresaContratistaId", "CredencialId", "TenantOrigenId",
                 "TrabajadorOrigenId", "SujetoNombre", "Tipo", "Medio", "VeredictoAlRegistrar", "OcurridoEnUtc", "RegistradoEnUtc",
                 "RegistradoPorUsuarioId", "ClaveIdempotencia")
            VALUES (@id, @tenant, @centro, @contrato, @empresa, @credencial, @origen, @trabajador, 'Ana Pérez',
                    'Entrada', 'PorteriaWeb', 'Autorizado', @ocurrido, @ocurrido, @usuario, gen_random_uuid());
            """;
        comando.Parameters.AddWithValue("id", id);
        comando.Parameters.AddWithValue("tenant", _tenant.Id);
        comando.Parameters.AddWithValue("centro", centro);
        comando.Parameters.AddWithValue("contrato", contrato);
        comando.Parameters.AddWithValue("empresa", empresa);
        comando.Parameters.AddWithValue("credencial", credencial);
        comando.Parameters.AddWithValue("origen", _tec.Id);
        comando.Parameters.AddWithValue("trabajador", _trabajador);
        comando.Parameters.AddWithValue("ocurrido", dia.ToDateTime(hora ?? new TimeOnly(10, 0), DateTimeKind.Utc));
        comando.Parameters.AddWithValue("usuario", _usuario);
        await comando.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<Guid> ParticipacionUnicaAsync(NpgsqlConnection conexion, Guid contrato)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """SELECT "Id" FROM "ParticipacionesContratoAcceso" WHERE "ContratoAccesoId" = @contrato;""";
        comando.Parameters.AddWithValue("contrato", contrato);
        var ids = new List<Guid>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            ids.Add(lector.GetGuid(0));
        return ids.Should().ContainSingle("el relleno de participaciones se repite antes de rellenar los registros").Subject;
    }

    private static async Task<Dictionary<Guid, Guid?>> CitadasAsync(NpgsqlConnection conexion)
    {
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """SELECT "Id", "ParticipacionContratoAccesoId" FROM "RegistrosAcceso";""";
        var filas = new Dictionary<Guid, Guid?>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            filas[lector.GetGuid(0)] = await lector.IsDBNullAsync(1) ? null : lector.GetGuid(1);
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
