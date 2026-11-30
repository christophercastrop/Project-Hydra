using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Plataforma;

/// <summary>
/// Auditoría de plataforma (<c>RegistrosAuditoriaPlataforma</c>, O0-2) contra los roles restringidos con
/// <c>SET ROLE</c>: como superusuario las políticas no se evalúan. Se afirma que solo un AdminPlataforma
/// global vigente la lee y la registra, y solo a su propio nombre; que ni él puede reescribirla ni
/// borrarla (42501 del privilegio, no un UPDATE de cero filas); que Soporte TALVEG y Aprovisionamiento no
/// tienen ningún privilegio sobre ella; y que la base rechaza una acción desconocida o un motivo vacío.
/// </summary>
public class AuditoriaPlataformaBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenantPlataforma = Guid.NewGuid();
    private readonly Guid _tenantA = Guid.NewGuid();
    private readonly Guid _usuarioDelTenant = Guid.NewGuid();
    private readonly Guid _adminPlataformaGlobal = Guid.NewGuid();
    private readonly Guid _adminPlataformaPorTenant = Guid.NewGuid();
    private Guid _registroSembrado;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var ahora = DateTime.UtcNow;
        contexto.ConcesionesPrivilegio.AddRange(
            ConcesionPrivilegio.Global(_adminPlataformaGlobal, ahora.AddMinutes(-10), ahora.AddHours(4)),
            ConcesionPrivilegio.SobreTenants(_adminPlataformaPorTenant, CapacidadPrivilegio.AdminPlataforma, [_tenantA],
                vigenciaDesde: ahora.AddMinutes(-10), vigenciaHasta: ahora.AddHours(4)));

        // El alta por EF como propietario prueba el mapeo del modelo contra la tabla migrada.
        var sembrado = RegistroAuditoriaPlataforma.Registrar(
            _adminPlataformaGlobal, AccionAuditoriaPlataforma.RotacionClaveFirmaCredenciales, "Rotación anual",
            segundoFactorVerificado: true, ahora, detalle: "kid nuevo k2; retirado k1");
        contexto.RegistrosAuditoriaPlataforma.Add(sembrado);
        await contexto.SaveChangesAsync();
        _registroSembrado = sembrado.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task El_AdminPlataforma_global_registra_a_su_nombre_y_lee_la_auditoria()
    {
        await using var conexion = await AbrirRestringidaComoAsync(_adminPlataformaGlobal, _tenantPlataforma);

        (await InsertarAsync(conexion, _adminPlataformaGlobal)).Should().Be(1);

        (await ContarAsync(conexion)).Should().Be(2, "ve la fila sembrada y la que acaba de registrar");
    }

    [Fact]
    public async Task Ni_el_AdminPlataforma_global_registra_a_nombre_de_otro()
    {
        await using var conexion = await AbrirRestringidaComoAsync(_adminPlataformaGlobal, _tenantPlataforma);

        var intento = () => InsertarAsync(conexion, _usuarioDelTenant);

        (await intento.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501",
            "el WITH CHECK exige ActorUsuarioId = app_ctx_usuario_id(): el rastro lleva al Actor real que firma el contexto");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_concesion_global_no_se_lee_ni_se_registra(bool acotadaAUnTenant)
    {
        var usuario = acotadaAUnTenant ? _adminPlataformaPorTenant : _usuarioDelTenant;
        await using var conexion = await AbrirRestringidaComoAsync(usuario, _tenantA);

        (await ContarAsync(conexion)).Should().Be(0,
            "la auditoría de plataforma no es de ningún Tenant: ni una concesión acotada a un Tenant la abre");

        var intento = () => InsertarAsync(conexion, usuario);
        (await intento.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
    }

    [Theory]
    [InlineData("""UPDATE "RegistrosAuditoriaPlataforma" SET "Motivo" = 'Reescrito'""")]
    [InlineData("""DELETE FROM "RegistrosAuditoriaPlataforma" """)]
    [InlineData("""TRUNCATE "RegistrosAuditoriaPlataforma" """)]
    public async Task Ni_el_AdminPlataforma_global_reescribe_ni_borra_la_auditoria(string sql)
    {
        await using var conexion = await AbrirRestringidaComoAsync(_adminPlataformaGlobal, _tenantPlataforma);

        // Control positivo: el mismo rol y contexto ven la fila, así que el 42501 es del privilegio.
        (await ContarAsync(conexion)).Should().Be(1);

        var intento = () => EjecutarAsync(conexion, sql);
        (await intento.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501",
            "cae_app_runtime no tiene UPDATE, DELETE ni TRUNCATE: una política que no autorizara el verbo dejaría " +
            "la orden en cero filas sin error");

        await using var propietario = await AbrirAsync();
        await using var consulta = new NpgsqlCommand(
            """SELECT "Motivo" FROM "RegistrosAuditoriaPlataforma" WHERE "Id" = @id""", propietario);
        consulta.Parameters.AddWithValue("id", _registroSembrado);
        ((string)(await consulta.ExecuteScalarAsync())!).Should().Be("Rotación anual");
    }

    [Theory]
    [InlineData("cae_app_soporte", "SELECT count(*) FROM \"RegistrosAuditoriaPlataforma\"")]
    [InlineData("cae_app_aprovisionamiento", "SELECT count(*) FROM \"RegistrosAuditoriaPlataforma\"")]
    [InlineData("cae_app_soporte", "INSERT")]
    [InlineData("cae_app_aprovisionamiento", "INSERT")]
    public async Task Soporte_y_Aprovisionamiento_no_tienen_privilegio_alguno(string rol, string sql)
    {
        await using var conexion = await AbrirRestringidaComoAsync(_adminPlataformaGlobal, _tenantPlataforma, rol);

        Func<Task> intento = sql == "INSERT"
            ? () => InsertarAsync(conexion, _adminPlataformaGlobal)
            : () => EjecutarAsync(conexion, sql);

        (await intento.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501",
            $"{rol} no recibe la lectura por defecto de la línea base: la migración retira todo privilegio");
    }

    [Theory]
    [InlineData("AccionInventada", "Motivo")]
    [InlineData("RotacionClaveFirmaCredenciales", "   ")]
    public async Task La_base_rechaza_una_accion_desconocida_o_un_motivo_vacio(string accion, string motivo)
    {
        await using var propietario = await AbrirAsync();

        var intento = () => InsertarAsync(propietario, _adminPlataformaGlobal, accion, motivo);

        (await intento.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23514");
    }

    private static async Task<int> InsertarAsync(
        NpgsqlConnection conexion, Guid actor, string accion = "RotacionEmergenciaClaveFirmaCredenciales",
        string motivo = "Clave comprometida")
    {
        await using var comando = new NpgsqlCommand(
            """
            INSERT INTO "RegistrosAuditoriaPlataforma"
                ("Id", "FechaUtc", "ActorUsuarioId", "Accion", "Motivo", "SegundoFactorVerificado", "TenantObjetivoId", "Detalle")
            VALUES (@id, now(), @actor, @accion, @motivo, true, NULL, NULL)
            """, conexion);
        comando.Parameters.AddWithValue("id", Guid.CreateVersion7());
        comando.Parameters.AddWithValue("actor", actor);
        comando.Parameters.AddWithValue("accion", accion);
        comando.Parameters.AddWithValue("motivo", motivo);
        return await comando.ExecuteNonQueryAsync();
    }

    private static async Task EjecutarAsync(NpgsqlConnection conexion, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private static async Task<long> ContarAsync(NpgsqlConnection conexion)
    {
        await using var consulta = new NpgsqlCommand("""SELECT count(*) FROM "RegistrosAuditoriaPlataforma";""", conexion);
        return (long)(await consulta.ExecuteScalarAsync())!;
    }

    private async Task<NpgsqlConnection> AbrirAsync()
    {
        var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        return conexion;
    }

    private async Task<NpgsqlConnection> AbrirRestringidaComoAsync(Guid usuarioId, Guid tenantId, string rol = "cae_app_runtime")
    {
        var conexion = await AbrirAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenantId, usuarioId: usuarioId);

        // Sin SET ROLE seguiríamos siendo superusuario y las políticas no se evaluarían.
        await using var setRol = conexion.CreateCommand();
        setRol.CommandText = $"SET ROLE {rol};";
        await setRol.ExecuteNonQueryAsync();
        return conexion;
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenantPlataforma };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
