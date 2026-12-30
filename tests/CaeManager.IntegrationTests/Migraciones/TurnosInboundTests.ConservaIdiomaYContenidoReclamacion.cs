using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task ConservaIdiomaYContenidoReclamacion_preserva_el_reintento_activo_al_bajar()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "ConservaIdiomaYContenidoReclamacion");
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."EnviosReclamacion"
                ("Id", "Version", "Huella", "UsuarioId", "IniciadoEnUtc", "Entregados", "EntregadosEnCopia",
                 "TenantId", "ContenidoInicialProtegido")
            VALUES ({id}, gen_random_uuid(), repeat('a',64), gen_random_uuid(), now() - interval '23 hours',
                    ARRAY['ana@example.test']::text[], ARRAY[]::text[], gen_random_uuid(), 'copia-de-prueba')
            """);

        var bajar = () => MigrarAsync(db, "ReservaResumenVencimientos");
        var error = (await bajar.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.MessageText.Should().Contain("ventana de reintento");
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().EndWith("_ConservaIdiomaYContenidoReclamacion");
        (await db.Database.SqlQuery<bool>($"""
            SELECT "ContenidoInicialProtegido" = 'copia-de-prueba'
              AND NOT has_column_privilege('cae_app_soporte','public."EnviosReclamacion"','ContenidoInicialProtegido','SELECT')
              AS "Value" FROM public."EnviosReclamacion" WHERE "Id" = {id}
            """).SingleAsync()).Should().BeTrue();

        await db.Database.ExecuteSqlAsync($"""
            UPDATE public."EnviosReclamacion" SET "IniciadoEnUtc" = now() - interval '25 hours' WHERE "Id" = {id}
            """);
        await bajar();
    }

    [Fact]
    public async Task El_registro_desde_la_version_anterior_retira_la_copia_solo_al_completar_el_envio()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "ConservaIdiomaYContenidoReclamacion");
        var id = Guid.NewGuid();
        // El modelo actual no reproduce el UPDATE de la versión anterior. La copia es opaca para SQL.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."EnviosReclamacion"
                ("Id", "Version", "Huella", "UsuarioId", "IniciadoEnUtc", "Entregados", "EntregadosEnCopia",
                 "TenantId", "ContenidoInicialProtegido")
            VALUES ({id}, gen_random_uuid(), repeat('a',64), gen_random_uuid(), now(), ARRAY[]::text[],
                    ARRAY[]::text[], gen_random_uuid(), 'copia-de-prueba')
            """);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE public."EnviosReclamacion" SET "ConversacionId" = gen_random_uuid() WHERE "Id" = {id}
            """);
        (await db.Database.SqlQuery<bool>($"""
            SELECT "ContenidoInicialProtegido" = 'copia-de-prueba' AS "Value"
            FROM public."EnviosReclamacion" WHERE "Id" = {id}
            """).SingleAsync()).Should().BeTrue();
        var reclamacion = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE public."EnviosReclamacion" SET "ReclamacionDocumentalId" = {reclamacion} WHERE "Id" = {id}
            """);
        (await db.Database.SqlQuery<bool>($"""
            SELECT "ReclamacionDocumentalId" = {reclamacion} AND "ContenidoInicialProtegido" IS NULL AS "Value"
            FROM public."EnviosReclamacion" WHERE "Id" = {id}
            """).SingleAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task ConservaIdiomaYContenidoReclamacion_conserva_el_contrato_anterior_al_revertir()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "ReservaResumenVencimientos");
        var anterior = await CatalogoAsync(db);
        await MigrarAsync(db, "ConservaIdiomaYContenidoReclamacion");
        (await db.Database.SqlQuery<bool>($"""
            SELECT has_column_privilege('cae_app_soporte','public."EnviosReclamacion"','EntregadosEnCopia','SELECT')
              AND NOT has_column_privilege('cae_app_soporte','public."EnviosReclamacion"','ContenidoInicialProtegido','SELECT')
              AND has_column_privilege('cae_app_runtime','public."EnviosReclamacion"','ContenidoInicialProtegido','INSERT')
              AND EXISTS (SELECT FROM information_schema.columns WHERE table_schema='public' AND table_name='ContactosAgenda'
                  AND column_name='Idioma' AND column_default='0' AND is_nullable='NO') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(db, "ReservaResumenVencimientos");
        (await CatalogoAsync(db)).Should().Be(anterior);
        (await db.Database.SqlQuery<bool>($"""
            SELECT has_table_privilege('cae_app_soporte','public."EnviosReclamacion"','SELECT')
              AND to_regprocedure('public.limpia_contenido_reclamacion_registrada()') IS NULL
              AND NOT EXISTS (SELECT FROM pg_attribute WHERE attrelid='public."EnviosReclamacion"'::regclass AND attname='ContenidoInicialProtegido') AS "Value"
            """).SingleAsync()).Should().BeTrue();
    }
}
