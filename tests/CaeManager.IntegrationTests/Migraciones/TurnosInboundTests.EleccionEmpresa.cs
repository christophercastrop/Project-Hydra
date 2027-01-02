using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task El_disparador_impide_completar_sustituir_o_borrar_la_eleccion_incluso_al_revocar()
    {
        await using var db = Contexto();
        await PrepararAsync(db, "PreparaCertificadoPosteriorInbound");
        await MigrarAsync(db, "EligeEmpresaYAdmiteEspecificosInbound");
        await using var app = Contexto(_a, runtime: true);
        var anterior = await app.ConsentimientosLecturaDocumental.SingleAsync();
        var primera = await app.Empresas.Where(e => e.EsPropia).Select(e => e.Id).SingleAsync();
        var segunda = new Empresa("Segunda Empresa propia", "B10380236");
        app.Empresas.Add(segunda);
        await app.SaveChangesAsync();

        await RechazarCambioAsync(anterior.Id, primera);
        anterior.Revocar(_a.Usuario, DateTime.UtcNow);
        await app.SaveChangesAsync();

        var nuevo = ConsentimientoLecturaDocumental.Otorgar(_a.Usuario, "v1", DateTime.UtcNow, segunda.Id);
        app.ConsentimientosLecturaDocumental.Add(nuevo);
        await app.SaveChangesAsync();
        await RechazarCambioAsync(nuevo.Id, primera);
        await RechazarCambioAsync(nuevo.Id, null);
        nuevo.Revocar(_a.Usuario, DateTime.UtcNow);
        await app.SaveChangesAsync();

        // La segunda Empresa solo está referenciada desde un consentimiento histórico.
        var borrado = await FluentActions.Awaiting(() => db.Database.ExecuteSqlAsync($"""
            DELETE FROM public."Empresas" WHERE "TenantId" = {_a.Id} AND "Id" = {segunda.Id}
            """)).Should().ThrowAsync<PostgresException>();
        borrado.Which.SqlState.Should().Be(PostgresErrorCodes.RestrictViolation);
        borrado.Which.ConstraintName.Should().Be("FK_Consentimientos_EmpresaPropia");
        // El disparador ya rechaza otra Empresa ajena al insertar. Comprobar la clave compuesta por separado.
        var columnas = await db.Database.SqlQuery<string>($"""
            SELECT a.attname::text || '->' || b.attname::text AS "Value"
              FROM pg_catalog.pg_constraint c
              CROSS JOIN LATERAL unnest(c.conkey, c.confkey) AS par(origen, destino)
              JOIN pg_catalog.pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = par.origen
              JOIN pg_catalog.pg_attribute b ON b.attrelid = c.confrelid AND b.attnum = par.destino
             WHERE c.conrelid = 'public."ConsentimientosLecturaDocumental"'::regclass
               AND c.confrelid = 'public."Empresas"'::regclass AND c.confdeltype = 'r'
               AND c.conname = 'FK_Consentimientos_EmpresaPropia'
            """).ToListAsync();
        columnas.Should().BeEquivalentTo(new[] { "TenantId->TenantId", "EmpresaId->Id" });
        var historial = await app.ConsentimientosLecturaDocumental.AsNoTracking().ToDictionaryAsync(c => c.Id);
        historial[anterior.Id].EmpresaPropiaElegidaId.Should().BeNull();
        historial[nuevo.Id].EmpresaPropiaElegidaId.Should().Be(segunda.Id);

        async Task RechazarCambioAsync(Guid id, Guid? empresa)
        {
            // El rol de migración llega al disparador. El rol de ejecución carece de UPDATE sobre EmpresaId.
            var error = await FluentActions.Awaiting(() => db.Database.ExecuteSqlAsync($"""
                UPDATE public."ConsentimientosLecturaDocumental"
                   SET "EmpresaId" = {empresa}::uuid, "RevocadoEnUtc" = now(), "RevocadoPorUsuarioId" = {_a.Usuario}
                 WHERE "Id" = {id}
                """)).Should().ThrowAsync<PostgresException>();
            error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.Which.MessageText.Should().Be("Para cambiar de Empresa propia hay que revocar y volver a consentir.");
        }
    }

    [Fact]
    public async Task El_alta_del_consentimiento_rechaza_una_Empresa_propia_eliminada_del_mismo_Tenant()
    {
        await using var db = Contexto();
        await PrepararAsync(db, "EligeEmpresaYAdmiteEspecificosInbound");
        await using var app = Contexto(_a, runtime: true);
        var eliminada = new Empresa("Empresa propia anterior", "B10380236");
        app.Empresas.Add(eliminada);
        await app.SaveChangesAsync();
        eliminada.MarcarComoEliminado(_a.Usuario);
        (await app.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_a.Usuario, DateTime.UtcNow);
        await app.SaveChangesAsync();

        var error = await FluentActions.Awaiting(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."ConsentimientosLecturaDocumental"
                ("Id", "TenantId", "OtorgadoPorUsuarioId", "OtorgadoEnUtc", "VersionTexto", "EmpresaId")
            VALUES ({Guid.NewGuid()}, {_a.Id}, {_a.Usuario}, now(), 'v1', {eliminada.Id})
            """)).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.Which.MessageText.Should().Be("La Empresa propia elegida no está disponible.");
    }
}
