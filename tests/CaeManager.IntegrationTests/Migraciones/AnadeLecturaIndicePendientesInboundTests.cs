using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

/// <summary>
/// <c>AnadeLecturaIndicePendientesInbound</c> contra PostgreSQL real: su Down retira la función y devuelve el usuario obligatorio,
/// y se niega, sin cambiar nada, si alguna lectura del sistema ya quedó registrada. Migra como el propietario de la base.
/// </summary>
public class AnadeLecturaIndicePendientesInboundTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia();

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Baja_y_vuelve_a_subir_sin_lecturas_del_sistema()
    {
        await using var contexto = Contexto();
        var migrador = contexto.GetService<IMigrator>();
        await InsertarAsync(contexto, "Listado", Guid.NewGuid());
        (await EsquemaAsync(contexto)).Should().Be("función, usuario opcional");

        await migrador.MigrateAsync(Anterior(contexto));
        (await EsquemaAsync(contexto)).Should().Be("sin función, usuario obligatorio");

        await migrador.MigrateAsync();
        (await EsquemaAsync(contexto)).Should().Be("función, usuario opcional");
        (await TrazasAsync(contexto)).Should().Be(1, "las lecturas de personas se conservan");
    }

    [Theory]
    [InlineData("IndicePendientes")]
    [InlineData("EntregasSinDecidir")]
    public async Task Con_una_lectura_del_sistema_registrada_no_baja_y_no_cambia_nada(string tipo)
    {
        await using var contexto = Contexto();
        await InsertarAsync(contexto, tipo, usuario: null);

        var bajar = () => contexto.GetService<IMigrator>().MigrateAsync(Anterior(contexto));

        (await bajar.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should().Contain("hay lecturas del sistema registradas");
        (await EsquemaAsync(contexto)).Should().Be("función, usuario opcional");
        (await TrazasAsync(contexto)).Should().Be(1);
    }

    [Theory]
    [InlineData("Listado", false)]
    [InlineData("IndicePendientes", true)]
    [InlineData("EntregasSinDecidir", true)]
    public async Task Solo_las_lecturas_del_sistema_van_sin_usuario(string tipo, bool conUsuario)
    {
        await using var contexto = Contexto();

        var insertar = () => InsertarAsync(contexto, tipo, conUsuario ? Guid.NewGuid() : null);

        (await insertar.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("CK_AccesosLecturaInbound_UsuarioSegunTipo");
    }

    private static string Anterior(CaeManagerDbContext contexto) =>
        contexto.Database.GetMigrations().TakeWhile(id => !id.EndsWith("_AnadeLecturaIndicePendientesInbound", StringComparison.Ordinal)).Last();

    // Solo importa la fila de la traza: sin las claves foráneas no hace falta sembrar el consentimiento que la ampara.
    private static Task InsertarAsync(CaeManagerDbContext contexto, string tipo, Guid? usuario) =>
        contexto.Database.ExecuteSqlAsync(
            $"""
            SET session_replication_role = 'replica';
            INSERT INTO "AccesosLecturaInbound"
                ("Id", "TenantId", "ConsentimientoId", "ContratoAccesoId", "TenantLectorId", "UsuarioId", "Tipo", "MomentoUtc")
            VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), {usuario}, {tipo}, now());
            RESET session_replication_role;
            """);

    private static Task<string> EsquemaAsync(CaeManagerDbContext contexto) =>
        contexto.Database.SqlQuery<string>(
            $"""
            SELECT CASE WHEN to_regprocedure('public.app_inbound_documentos_para_indice(uuid)') IS NULL THEN 'sin función' ELSE 'función' END
                || CASE WHEN attnotnull THEN ', usuario obligatorio' ELSE ', usuario opcional' END AS "Value"
              FROM pg_attribute WHERE attrelid = 'public."AccesosLecturaInbound"'::regclass AND attname = 'UsuarioId'
            """).SingleAsync();

    private static Task<int> TrazasAsync(CaeManagerDbContext contexto) =>
        contexto.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM "AccesosLecturaInbound" """).SingleAsync();

    // Identidad propietaria, sin contexto RLS: la de las migraciones.
    private CaeManagerDbContext Contexto()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
    }
}
