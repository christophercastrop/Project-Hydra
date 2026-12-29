using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task G4_04_Conserva_decisiones_y_requisitos_y_solo_fecha_el_alta_univoca_del_Tenant_propietario()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Participacion);
        var anterior = await CatalogoAsync(db);
        var uno = await RequisitoYVeredictoAsync(_a, _b, altas: 1);
        var dos = await RequisitoYVeredictoAsync(_b, _a, altas: 2);
        // Un apunte de otra organización para ese identificador no invalida el del Tenant propietario.
        await using (var otro = Contexto(_b))
        {
            otro.RegistrosAuditoria.Add(Alta(uno, _b));
            await otro.SaveChangesAsync();
        }

        await MigrarAsync(db, "AnadeDestinatarioDocumentoInbound");
        await AislamientoAsync();
        await FilasAsync(_a, uno);
        await FilasAsync(_b, dos);
        (await db.Database.SqlQuery<bool>($"""
            SELECT "CreadoEnUtc" IS NOT NULL AND "AnadidoEnUtc" = (
                SELECT "FechaUtc" FROM public."RegistrosAuditoria"
                 WHERE "TenantId" = {_a.Id} AND "EntidadId" = {uno} AND "EntidadTipo" = 'RequisitoPlantilla' AND "Accion" = 'Creado'
            ) AS "Value" FROM public."RequisitosPlantilla" WHERE "Id" = {uno}
            """).SingleAsync()).Should().BeTrue();
        (await db.Database.SqlQuery<bool>($"""
            SELECT "CreadoEnUtc" IS NOT NULL AND "AnadidoEnUtc" IS NULL AS "Value"
              FROM public."RequisitosPlantilla" WHERE "Id" = {dos}
            """).SingleAsync()).Should().BeTrue();
        (await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM public."VeredictosInbound"
             WHERE "SelloAutorSha256" IS NULL AND "OriginalFaltaDesdeUtc" IS NULL
            """).SingleAsync()).Should().Be(2);

        (await db.Database.SqlQuery<bool>($"""
            SELECT has_column_privilege('cae_app_runtime','public."VeredictosInbound"','OriginalFaltaDesdeUtc','UPDATE')
               AND NOT has_column_privilege('cae_app_runtime','public."VeredictosInbound"','SelloAutorSha256','UPDATE')
               AND to_regprocedure('public.app_inbound_tec_estado_centros()') IS NOT NULL
               AND to_regprocedure('public.app_documento_conserva_destinatario()') IS NOT NULL
               AND EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='public."Documentos"'::regclass
                            AND conname='CK_Documentos_TodosGenerales' AND convalidated) AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await ComprobarSoporteAsync(db);

        await VolverAsync(db, Participacion, anterior);
        await FilasAsync(_a, uno);
        await FilasAsync(_b, dos);
    }

    private static RegistroAuditoria Alta(Guid id, Lado lado) =>
        new("RequisitoPlantilla", id, "Creado", null, null, lado.Usuario, TipoActorAuditoria.Persona);

    private async Task<Guid> RequisitoYVeredictoAsync(Lado local, Lado otro, int altas)
    {
        await using var db = Contexto(local);
        var plantilla = PlantillaRequisitos.ParaCentro(local.Contrato.CentroId);
        db.PlantillasRequisitos.Add(plantilla);
        await db.SaveChangesAsync();
        var id = Guid.NewGuid();
        // La versión actual de EF enviaría columnas que aún no existen en el despliegue anterior.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."RequisitosPlantilla"
                ("Id","TenantId","PlantillaId","TipoDocumentoId","Origen","NivelOrigen","Entidad","ModoVigencia",
                 "VigenciaMeses","BloqueaAcceso","BloqueaPago","SePideA","TiposContratacion","Equivalencias","AmbitoDocumento","Activo")
            VALUES ({id},{local.Id},{plantilla.Id},{local.Tipo},'PropioTenant','N3','Trabajador','Fija',
                    6,true,false,'Todos',15,ARRAY[]::text[],'GeneralTec',true)
            """);
        for (var i = 0; i < altas; i++)
            db.RegistrosAuditoria.Add(Alta(id, local));
        await db.SaveChangesAsync();

        await using var app = Contexto(local, runtime: true);
        await app.Database.ExecuteSqlAsync($"""
            INSERT INTO public."VeredictosInbound"
                ("Id","TenantId","ContratoAccesoId","TenantOrigenId","DocumentoOrigenId","TipoDocumentoId",
                 "Tipo","Via","FechaEmisionVista","RegistradoPorUsuarioId","RegistradoEnUtc","EfectivoDesdeUtc","Estado")
            VALUES (gen_random_uuid(),{local.Id},{local.Contrato.Id},{otro.Id},gen_random_uuid(),{local.Tipo},
                    'Validado','Manual',{DiaDeNegocio.Hoy()},{local.Usuario},now(),now()+interval '10 seconds','EnVentana')
            """);
        return id;
    }

    private async Task FilasAsync(Lado local, Guid requisito)
    {
        await using var app = Contexto(local, runtime: true);
        (await app.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."RequisitosPlantilla" WHERE "VigenciaMeses" = 6 AND "Activo"
            """).ToListAsync()).Should().Equal(requisito);
        (await app.Database.SqlQuery<Guid>($"""
            SELECT "RegistradoPorUsuarioId" AS "Value" FROM public."VeredictosInbound" WHERE "Estado" = 'EnVentana'
            """).ToListAsync()).Should().Equal(local.Usuario);
    }

    private static async Task ComprobarSoporteAsync(CaeManagerDbContext db)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"SET LOCAL ROLE cae_app_soporte");
        await db.Database.ExecuteSqlAsync($"""SELECT "OriginalFaltaDesdeUtc" FROM public."VeredictosInbound" LIMIT 0 """);
        var leer = () => db.Database.ExecuteSqlAsync($"""SELECT "SelloAutorSha256" FROM public."VeredictosInbound" LIMIT 0 """);
        (await leer.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        await tx.RollbackAsync();
    }
}
