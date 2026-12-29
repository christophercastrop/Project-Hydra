using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    private const string Destinatario = "AnadeDestinatarioDocumentoInbound";

    [Fact]
    public async Task G4_04_La_version_anterior_deshace_renueva_y_retira_sin_enviar_columnas_nuevas()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Participacion);
        await MigrarAsync(db, Destinatario);
        await using var a = Contexto(_a, runtime: true);
        await using var b = Contexto(_b, runtime: true);
        await ExigirRuntimeAsync(a);
        await ExigirRuntimeAsync(b);
        (await b.Database.SqlQuery<Guid>($"""
            SELECT "ContratoAccesoId" AS "Value" FROM public.app_inbound_tec_participacion_asignable({_a.Contrato.Id})
            """).ToListAsync()).Should().Equal(_a.Contrato.Id);

        var requisito = await RequisitoAnteriorAsync(a, _a);
        var alta = await a.Database.SqlQuery<DateTime>($"""
            SELECT "CreadoEnUtc" AS "Value" FROM public."RequisitosPlantilla"
             WHERE "Id"={requisito} AND "AnadidoEnUtc"="CreadoEnUtc" AND "HistorialEdiciones"='[]'::jsonb
            """).SingleAsync();
        (await a.Database.SqlQuery<bool>($"""
            SELECT attmissingval IS NULL AS "Value" FROM pg_attribute
             WHERE attrelid='public."RequisitosPlantilla"'::regclass
               AND attname IN ('CreadoEnUtc','AnadidoEnUtc')
            """).ToListAsync()).Should().HaveCount(2).And.OnlyContain(sinValor => sinValor);

        var version = Guid.NewGuid();
        var anterior = await DocumentoAnteriorAsync(b, _b, version);
        var nuevo = await DocumentoAnteriorAsync(b, _b, Guid.NewGuid());
        // ConcurrenciaOptimistaInterceptor marca la propiedad sombra incluso cuando sigue a NULL.
        (await b.Database.ExecuteSqlAsync($"""
            UPDATE public."Documentos" SET "SustituidoPorDocumentoId"={nuevo},"SustituidoEnUtc"=now(),
                   "MotivoSustitucion"=1,"ComprobarCondicionesInbound"=NULL,"Version"={Guid.NewGuid()}
             WHERE "Id"={anterior} AND "Version"={version}
            """)).Should().Be(1);
        (await b.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM public."Documentos"
             WHERE "DestinatarioTenantTceId" IS NULL AND "DestinatarioCentroTceId" IS NULL
            """).SingleAsync()).Should().Be(2);
        (await a.Database.SqlQuery<Guid>($"""
            SELECT "DocumentoId" AS "Value" FROM public.app_inbound_documentos_autorizados_v2({_a.Contrato.Id})
            """).ToListAsync()).Should().Equal(nuevo);
        (await b.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM public.app_inbound_tec_documentos_para_otro()
            """).SingleAsync()).Should().Be(0);

        await DeshacerAnteriorAsync(a, nuevo);
        await RetirarAnteriorAsync(a, requisito);
        (await a.Database.SqlQuery<bool>($"""
            SELECT NOT "Activo" AND "CreadoEnUtc"={alta} AND "AnadidoEnUtc"={alta}
                   AND "Equivalencias"=ARRAY['Curso PRL'] AS "Value"
              FROM public."RequisitosPlantilla" WHERE "Id"={requisito}
            """).SingleAsync()).Should().BeTrue();
    }

    private async Task DeshacerAnteriorAsync(CaeManagerDbContext app, Guid documento)
    {
        var id = Guid.NewGuid();
        (await app.Database.ExecuteSqlAsync($"""
            INSERT INTO public."VeredictosInbound"
                ("Id","CausaRechazo","ContratoAccesoId","CriterioOficial","DescartadoEnUtc","DeshechoEnUtc",
                 "DocumentoOrigenId","EfectivoDesdeUtc","Estado","EvidenciaId","FechaEmisionVista","FechaVencimientoVista",
                 "HuellaOriginalSha256","MaterializadoEnUtc","MotivoRechazo","RegistradoEnUtc","RegistradoPorUsuarioId",
                 "TenantId","TenantOrigenId","Tipo","TipoDocumentoId","Via")
            VALUES ({id},NULL,{_a.Contrato.Id},NULL,NULL,NULL,{documento},now()+interval '10 seconds','EnVentana',
                    NULL,{DiaDeNegocio.Hoy()},NULL,NULL,NULL,NULL,now(),{_a.Usuario},{_a.Id},{_b.Id},'Validado',{_a.Tipo},'Manual')
            """)).Should().Be(1);
        await using var tx = await app.Database.BeginTransactionAsync();
        (await app.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."VeredictosInbound" WHERE "Id"={id} FOR UPDATE
            """).ToListAsync()).Should().Equal(id);
        (await app.Database.ExecuteSqlAsync($"""
            UPDATE public."VeredictosInbound" SET "Estado"='Deshecho',"DeshechoEnUtc"=now() WHERE "Id"={id}
            """)).Should().Be(1);
        await tx.CommitAsync();
        (await app.Database.SqlQuery<bool>($"""
            SELECT "Estado"='Deshecho' AND "SelloAutorSha256" IS NULL AND "OriginalFaltaDesdeUtc" IS NULL AS "Value"
              FROM public."VeredictosInbound" WHERE "Id"={id}
            """).SingleAsync()).Should().BeTrue();
    }

    private static async Task RetirarAnteriorAsync(CaeManagerDbContext app, Guid requisito)
    {
        var plantilla = await app.PlantillasRequisitos.SingleAsync();
        await using var tx = await app.Database.BeginTransactionAsync();
        (await app.Database.ExecuteSqlAsync($"""
            UPDATE public."PlantillasRequisitos" SET "Version"={Guid.NewGuid()}
             WHERE "Id"={plantilla.Id} AND "Version"={plantilla.Version}
            """)).Should().Be(1);
        (await app.Database.ExecuteSqlAsync($"""
            UPDATE public."RequisitosPlantilla" SET "Activo"=false WHERE "Id"={requisito}
            """)).Should().Be(1);
        await tx.CommitAsync();
    }
}
