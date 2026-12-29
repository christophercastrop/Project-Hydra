using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Inbound;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task G4_04_El_Down_resguarda_ambos_Tenants_propietarios_y_el_Up_recupera_incluso_nulos_y_terminales()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Participacion);
        var anterior = await CatalogoAsync(db);
        var uno = await RequisitoYVeredictoAsync(_a, _b, altas: 1);
        var dos = await RequisitoYVeredictoAsync(_b, _a, altas: 2);
        await MigrarAsync(db, Destinatario);
        var nuevo = await CatalogoAsync(db);
        // Fechas distintas del reloj de migración y de la auditoría. La segunda alta queda desconocida.
        (await db.Database.ExecuteSqlAsync($"""
            UPDATE public."RequisitosPlantilla" SET "CreadoEnUtc"=timestamptz '2026-02-02 03:04:05.123456+00',
                "AnadidoEnUtc"=CASE WHEN "Id"={uno} THEN timestamptz '2026-01-01 01:02:03.654321+00' END
             WHERE "Id" IN ({uno},{dos})
            """)).Should().Be(2);

        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await using var a = Contexto(_a, runtime: true);
        await using var b = Contexto(_b, runtime: true);
        var sellado = Guid.NewGuid();
        (await a.Database.ExecuteSqlAsync($"""
            INSERT INTO public."VeredictosInbound"
              ("Id","TenantId","ContratoAccesoId","TenantOrigenId","DocumentoOrigenId","TipoDocumentoId",
               "Tipo","Via","FechaEmisionVista","RegistradoPorUsuarioId","RegistradoEnUtc","EfectivoDesdeUtc","Estado",
               "SelloAutorSha256")
            VALUES ({sellado},{_a.Id},{_a.Contrato.Id},{_b.Id},gen_random_uuid(),{_a.Tipo},'Validado','Manual',
                    {DiaDeNegocio.Hoy()},{_a.Usuario},{reloj.AhoraUtc},{reloj.AhoraUtc.AddSeconds(10)},'EnVentana',repeat('a',64))
            """)).Should().Be(1);
        // La transición antigua deja intacto el sello. Una decisión terminal también debe recuperarse.
        (await a.Database.ExecuteSqlAsync($"""
            UPDATE public."VeredictosInbound" SET "Estado"='Deshecho',"DeshechoEnUtc"={reloj.AhoraUtc}
             WHERE "Id"={sellado}
            """)).Should().Be(1);
        await reloj.AvanzarAsync(TimeSpan.FromSeconds(11));
        (await b.Database.ExecuteSqlAsync($"""
            UPDATE public."VeredictosInbound" SET "OriginalFaltaDesdeUtc"={reloj.AhoraUtc}
             WHERE "Estado"='EnVentana'
            """)).Should().Be(1);

        var fechas = await FechasAsync(db);
        var decisiones = await DecisionesAsync(db);
        fechas.Should().HaveCount(2);
        decisiones.Should().HaveCount(2);
        var conRelojFijo = await CatalogoAsync(db);
        (await FluentActions.Awaiting(() => GuionesVueltaInbound.EjecutarAsync(_cadena, "08-antes-de-volver.sql"))
            .Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("P0801", "hay un veredicto en ventana");
        (await FechasAsync(db)).Should().Equal(fechas);
        (await DecisionesAsync(db)).Should().Equal(decisiones);
        (await CatalogoAsync(db)).Should().Be(conRelojFijo);
        await VolverAsync(db, Participacion, anterior);
        (await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_array("TenantId","Id","CreadoEnUtc","AnadidoEnUtc")::text AS "Value"
              FROM resguardo_inbound_08.copia ORDER BY "Id"
            """).ToListAsync()).Should().Equal(fechas);
        (await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_array("TenantId","Id","SelloAutorSha256","OriginalFaltaDesdeUtc")::text AS "Value"
              FROM resguardo_inbound_07.copia ORDER BY "Id"
            """).ToListAsync()).Should().Equal(decisiones);
        await ProteccionAsync(db);
        var leerSello = () => a.Database.ExecuteSqlAsync($"SELECT * FROM resguardo_inbound_07.copia");
        var leerFechas = () => b.Database.ExecuteSqlAsync($"SELECT * FROM resguardo_inbound_08.copia");
        (await leerSello.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await leerFechas.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        await MigrarAsync(db, Destinatario);
        (await FechasAsync(db)).Should().Equal(fechas);
        (await DecisionesAsync(db)).Should().Equal(decisiones);
        (await CatalogoAsync(db)).Should().Be(nuevo);
        await ComprobarSoporteAsync(db);
        (await a.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."VeredictosInbound" WHERE "Estado"='Deshecho'
              AND "SelloAutorSha256"=repeat('a',64)
            """).SingleAsync()).Should().Be(sellado);
        (await b.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."RequisitosPlantilla" WHERE "AnadidoEnUtc" IS NULL
            """).SingleAsync()).Should().Be(dos);
    }

    private static Task<List<string>> FechasAsync(CaeManagerDbContext db) =>
        db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_array("TenantId","Id","CreadoEnUtc","AnadidoEnUtc")::text AS "Value"
              FROM public."RequisitosPlantilla" ORDER BY "Id"
            """).ToListAsync();

    private static Task<List<string>> DecisionesAsync(CaeManagerDbContext db) =>
        db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_array("TenantId","Id","SelloAutorSha256","OriginalFaltaDesdeUtc")::text AS "Value"
              FROM public."VeredictosInbound"
             WHERE "SelloAutorSha256" IS NOT NULL OR "OriginalFaltaDesdeUtc" IS NOT NULL ORDER BY "Id"
            """).ToListAsync();

    private static async Task ProteccionAsync(CaeManagerDbContext db)
    {
        (await db.Database.SqlQuery<bool>($"""
            WITH pares(copia,origen) AS (VALUES
                ('resguardo_inbound_07.copia'::regclass,'public."VeredictosInbound"'::regclass),
                ('resguardo_inbound_08.copia'::regclass,'public."RequisitosPlantilla"'::regclass))
            SELECT c.relrowsecurity AND c.relforcerowsecurity AND c.relowner=o.relowner
               AND (SELECT count(*) FROM pg_policy WHERE polrelid=c.oid)=1
               AND p.polcmd='*' AND p.polroles=q.polroles AND p.polpermissive=q.polpermissive
               AND pg_get_expr(p.polqual,c.oid)=pg_get_expr(q.polqual,o.oid)
               AND pg_get_expr(p.polwithcheck,c.oid)=pg_get_expr(q.polwithcheck,o.oid)
               AND NOT EXISTS (
                 SELECT FROM unnest(ARRAY['cae_app_runtime','cae_app_soporte','cae_app_aprovisionamiento']) r(nombre)
                  WHERE has_schema_privilege(nombre,c.relnamespace,'USAGE,CREATE')
                     OR has_table_privilege(nombre,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                     OR has_any_column_privilege(nombre,c.oid,'SELECT,INSERT,UPDATE,REFERENCES'))
               AS "Value"
              FROM pares JOIN pg_class c ON c.oid=copia JOIN pg_class o ON o.oid=origen
              JOIN pg_policy p ON p.polrelid=c.oid AND p.polname='aislamiento_tenant'
              JOIN pg_policy q ON q.polrelid=o.oid AND q.polname=p.polname
            """).ToListAsync()).Should().HaveCount(2).And.OnlyContain(protegida => protegida);
    }
}
