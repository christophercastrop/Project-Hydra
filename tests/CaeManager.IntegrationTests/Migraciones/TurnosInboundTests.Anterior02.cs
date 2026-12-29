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
    [Theory]
    [InlineData("IndicePendientes")]
    [InlineData("EntregasSinDecidir")]
    public async Task Vuelta03_El_guion_falla_sin_borrar_la_traza_de_sistema(string tipo)
    {
        await using var db = Contexto();
        await PrepararAsync(db, Lectura);
        await MigrarAsync(db, Correccion);
        Task ComprobarAsync() => GuionesVueltaInbound.EjecutarAsync(_cadena, "03-antes-de-volver.sql");
        await ComprobarAsync();
        var id = Guid.NewGuid();
        (await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."AccesosLecturaInbound"
                ("Id","TenantId","ConsentimientoId","ContratoAccesoId","TenantLectorId","UsuarioId","Tipo","MomentoUtc")
            SELECT {id},"TenantId","ConsentimientoId","ContratoAccesoId","TenantLectorId",NULL,{tipo},now()
              FROM public."AccesosLecturaInbound" WHERE "Id"={_b.Traza}
            """)).Should().Be(1);

        (await FluentActions.Awaiting(ComprobarAsync).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be("P0301");
        (await db.Database.SqlQuery<string>($"""
            SELECT "Tipo" AS "Value" FROM public."AccesosLecturaInbound" WHERE "Id"={id}
            """).SingleAsync()).Should().Be(tipo);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().EndWith("_" + Correccion);
    }

    [Fact]
    public async Task G4_02_El_Down_del_indice_se_niega_antes_de_perder_una_traza_de_sistema()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Lectura);
        const string indice = "AnadeLecturaIndicePendientesInbound";
        await MigrarAsync(db, indice);
        var id = Guid.NewGuid();
        // Simular el futuro productor como propietario. La aplicación sigue sin EXECUTE ni INSERT.
        (await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."AccesosLecturaInbound"
                ("Id","TenantId","ConsentimientoId","ContratoAccesoId","TenantLectorId","UsuarioId","Tipo","MomentoUtc")
            SELECT {id},"TenantId","ConsentimientoId","ContratoAccesoId","TenantLectorId",NULL,'IndicePendientes',now()
              FROM public."AccesosLecturaInbound" WHERE "Id"={_b.Traza}
            """)).Should().Be(1);
        var bajar = () => MigrarAsync(db, Lectura);
        (await bajar.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should().Contain("lecturas del sistema");
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().EndWith("_" + indice);
        await using var b = Contexto(_b, runtime: true);
        (await b.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."AccesosLecturaInbound" WHERE "UsuarioId" IS NULL
            """).SingleAsync()).Should().Be(id);
    }

    [Fact]
    public async Task G4_02_La_version_anterior_reserva_consume_y_revalida_con_el_esquema_nuevo()
    {
        await using var db = Contexto();
        await PrepararAsync(db, Lectura);
        await MigrarAsync(db, Correccion);
        await using var a = Contexto(_a, runtime: true);
        await using var b = Contexto(_b, runtime: true);
        await ExigirRuntimeAsync(a);
        await ExigirRuntimeAsync(b);

        // La aplicación nunca inserta trazas directamente. La reserva se confirma antes de consumirla.
        var reserva = (await a.Database.SqlQuery<Guid?>($"""
            SELECT public.app_inbound_reservar_lectura('Asignaciones', {_a.Contrato.Id}, NULL) AS "Value"
            """).ToListAsync()).Single() ?? throw new InvalidOperationException("No se reservó la lectura.");
        (await a.Database.SqlQuery<Guid>($"""
            SELECT "TrabajadorId" AS "Value" FROM public.app_inbound_tce_asignaciones_del_contrato_v2(
                {_a.Contrato.Id}, {reserva})
            """).ToListAsync()).Should().Equal(_b.Trabajador);
        (await b.Database.SqlQuery<Guid>($"""
            SELECT "UsuarioId" AS "Value" FROM public."AccesosLecturaInbound"
             WHERE "Id" = {reserva} AND "Tipo" = 'Asignaciones' AND "ConsumidaEnUtc" IS NOT NULL
            """).SingleAsync()).Should().Be(_a.Usuario);

        // El disparador de aceptación exige una procedencia realmente visible por ese contrato.
        await RequisitoAnteriorAsync(a, _a);
        var original = await DocumentoAnteriorAsync(b, _b, Guid.NewGuid());
        var autorizacion = (await a.Database.SqlQuery<Guid>($"""
            SELECT "AutorizacionId" AS "Value" FROM public.app_inbound_autorizacion_del_contrato({_a.Contrato.Id})
            """).ToListAsync()).Single();
        var id = Guid.NewGuid();
        var version = Guid.NewGuid();
        var rechazo = Guid.NewGuid();
        // La base genera EvidenciaAnteriorId y TuvoAceptacion. En el alta ordinaria EF
        // deja EsRevalidacionPorCorte a su valor por defecto.
        (await a.Database.ExecuteSqlAsync($"""
            INSERT INTO public."EvidenciasInbound"
                ("Id","ArchivoUrl","AutorizacionId","CausaRechazo","ConclusionAptitud","ContratoAccesoId",
                 "CreadoEnUtc","DocumentoOrigenId","EliminadoEnUtc","EliminadoPorUsuarioId","EstaEliminado",
                 "Estado","FechaEmision","FechaVencimiento","HuellaSha256","MotivoRechazo","RechazadaEnUtc",
                 "RechazadaPorUsuarioId","SoloConclusionAptitud","SubidoEnUtc","SujetoDocumentoIdentidad",
                 "SujetoNombre","TenantId","TenantOrigenId","TipoDocumentoId","TrabajadorOrigenId",
                 "ValidadaEnUtc","ValidadaPorUsuarioId","Version")
            VALUES ({id},'prueba/copia.pdf',{autorizacion},NULL,NULL,{_a.Contrato.Id},now(),{original},
                    NULL,NULL,false,'Aceptada',{DiaDeNegocio.Hoy()},NULL,repeat('a',64),NULL,NULL,NULL,false,now(),
                    '12345678Z','Ana Pérez',{_a.Id},{_b.Id},{_a.Tipo},{_b.Trabajador},now(),{_a.Usuario},{version})
            """)).Should().Be(1);
        (await a.Database.ExecuteSqlAsync($"""
            UPDATE public."EvidenciasInbound" SET "Estado"='Rechazada',"CausaRechazo"='Ilegible',
                   "MotivoRechazo"='Página borrosa',"RechazadaPorUsuarioId"={_a.Usuario},
                   "RechazadaEnUtc"=now(),"Version"={rechazo}
             WHERE "Id"={id} AND "Version"={version}
            """)).Should().Be(1);
        // Valida de nuevo la misma persona. EF conserva su identificador sin reenviarlo.
        (await a.Database.ExecuteSqlAsync($"""
            UPDATE public."EvidenciasInbound" SET "Estado"='Aceptada',
                   "ValidadaEnUtc"=now(),"Version"={Guid.NewGuid()}
             WHERE "Id"={id} AND "Version"={rechazo}
            """)).Should().Be(1);
        (await a.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."EvidenciasInbound"
             WHERE "Estado"='Aceptada' AND "CorrigeEvidenciaId" IS NULL AND NOT "EsRevalidacionPorCorte"
            """).SingleAsync()).Should().Be(id);
        (await b.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM public."EvidenciasInbound"
            """).SingleAsync()).Should().Be(0);
        await b.Database.ExecuteSqlAsync($"SELECT * FROM public.app_inbound_tec_veredictos_v2()");
        await b.Database.ExecuteSqlAsync($"SELECT * FROM public.app_inbound_tec_veredictos_v3()");
    }

    private static async Task ExigirRuntimeAsync(CaeManagerDbContext app)
    {
        await VerificacionIdentidadDeRuntime.ExigirIdentidadSometidaARlsAsync(app);
        (await app.Database.SqlQuery<string>($"SELECT current_user::text AS \"Value\"").SingleAsync())
            .Should().Be("cae_app_runtime");
    }

    // Columnas que enviaba EF en las dos versiones anteriores a G4-02 y G4-04.
    private static async Task<Guid> RequisitoAnteriorAsync(CaeManagerDbContext app, Lado lado)
    {
        var plantilla = PlantillaRequisitos.ParaCentro(lado.Contrato.CentroId);
        app.PlantillasRequisitos.Add(plantilla);
        await app.SaveChangesAsync();
        var id = Guid.NewGuid();
        (await app.Database.ExecuteSqlAsync($"""
            INSERT INTO public."RequisitosPlantilla"
                ("Id","Activo","AmbitoDocumento","BaseNormativa","BloqueaAcceso","BloqueaPago","Criterio",
                 "Entidad","MesesAtrasLiquidacionSombra","ModoVigencia","NivelOrigen","Origen",
                 "PerfilLiquidacionSombra","PlantillaId","ReferenciaNormativa","RequisitoBaseId","SePideA",
                 "TenantId","TipoDocumentoId","TiposContratacion","ToleranciaDias","VersionSoloAltasPosteriores",
                 "VersionTambienExistentes","VigenciaMeses","Equivalencias")
            VALUES ({id},true,'GeneralTec',NULL,true,false,NULL,'Trabajador',NULL,'Fija','N3','PropioTenant',
                    NULL,{plantilla.Id},NULL,NULL,'Todos',{lado.Id},{lado.Tipo},15,NULL,NULL,NULL,6,ARRAY['Curso PRL'])
            """)).Should().Be(1);
        return id;
    }

    private static async Task<Guid> DocumentoAnteriorAsync(CaeManagerDbContext app, Lado lado, Guid version)
    {
        var id = Guid.NewGuid();
        (await app.Database.ExecuteSqlAsync($"""
            INSERT INTO public."Documentos"
                ("Id","AnonimizadoEnUtc","ArchivoUrl","ClienteId","Comentarios","ComprobarCondicionesInbound",
                 "CreadoEnUtc","EliminadoEnUtc","EliminadoPorUsuarioId","EmpresaId","EsRenuncia","EstaEliminado",
                 "EstadoVigencia","FechaEmision","FechaVencimiento","Horas","MotivoSustitucion","Nivel",
                 "ProyectoId","SubidoPorActorRealUsuarioId","SubidoPorUsuarioId","SustituidoEnUtc",
                 "SustituidoPorDocumentoId","TenantId","TipoDocumentoId","TrabajadorId","VehiculoId","Version")
            VALUES ({id},NULL,{$"prueba/{id:N}.pdf"},NULL,NULL,NULL,now(),NULL,NULL,NULL,false,false,1,
                    {DiaDeNegocio.Hoy()},NULL,NULL,NULL,NULL,NULL,NULL,{lado.Usuario},NULL,NULL,{lado.Id},{lado.Tipo},
                    {lado.Trabajador},NULL,{version})
            """)).Should().Be(1);
        return id;
    }
}
