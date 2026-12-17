using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Domain.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    private async Task<DocumentoPendienteInboundDto?> EnColaAsync(RevalidacionRequisitoInbound solicitud)
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var cola = new ObtenerColaValidacionInboundQueryHandler(db, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(db),
            db, db, db, db, db, new AutorizacionInboundQuePermite(), db);
        return (await cola.Handle(new(), default)).SingleOrDefault(d =>
            d.ContratoAccesoId == solicitud.ContratoAccesoId && d.DocumentoOrigenId == solicitud.DocumentoOrigenId);
    }

    [Fact]
    public async Task RevalidacionB23_la_cola_muestra_el_nivel_del_contrato_y_recupera_el_original_al_deshacer()
    {
        var s = await AbrirRevalidacionAsync();
        var fila = await EnColaAsync(s);
        fila.Should().NotBeNull();
        fila!.GrupoElegible.Should().BeNull();
        fila.NuevaVersionEnRevision.Should().BeFalse();
        var nivel = fila.Revalidaciones.Should().ContainSingle().Which;
        nivel.RevalidacionId.Should().Be(s.Id);
        nivel.RevisionId.Should().Be(s.RevisionId);
        nivel.VersionEvidencia.Should().Be(s.VersionEvidencia);
        nivel.Vigencias.Should().ContainSingle().Which.Meses.Should().Be(10);

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var solicitud = await db.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var decision = solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await db.SaveChangesAsync();
        (await EnColaAsync(s)).Should().BeNull();
        decision.Deshacer(_usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        (await EnColaAsync(s))!.Revalidaciones.Should().ContainSingle().Which.RevalidacionId.Should().Be(s.Id);
    }

    [Fact]
    public async Task RevalidacionB23_un_original_con_dos_capas_solo_aparece_una_vez_y_cada_ventana_es_independiente()
    {
        var s = await AbrirRevalidacionAsync();
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == s.TipoDocumentoId);
        var plantilla = PlantillaRequisitos.ParaExigenciasDe(_contrato.ClienteEmpresarialId);
        var atributos = new AtributosRequisito(
            OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var requisito = plantilla.AnadirRequisito(tipo, null, atributos);
        db.PlantillasRequisitos.Add(plantilla);
        await db.SaveChangesAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            plantilla.EditarRequisitoTambienParaExistentes(requisito.Id, tipo, null, atributos with { VigenciaMeses = 6 });
            await db.SaveChangesAsync();
            var evidencia = await db.EvidenciasInbound.SingleAsync(e => e.Id == s.EvidenciaId);
            var participacion = await db.Set<ParticipacionContratoAcceso>().SingleAsync(p => p.Id == s.ParticipacionId);
            db.Add(RevalidacionRequisitoInbound.Solicitar(requisito.Id, plantilla.Version,
                participacion, evidencia, tipo, _usuarioLector, DateTime.UtcNow));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var fila = await EnColaAsync(s);
        fila!.Revalidaciones.Select(n => n.RequisitoId).Should().BeEquivalentTo([s.RequisitoId, requisito.Id]);
        var primera = await db.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync(x => x.Id == s.Id);
        primera.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await db.SaveChangesAsync();
        (await EnColaAsync(s))!.Revalidaciones.Should().ContainSingle().Which.RequisitoId.Should().Be(requisito.Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RevalidacionB23_decision_manual_recomprueba_el_nivel_deshace_y_confirma_sin_reescribir_la_evidencia(
        bool sustituir, bool ajustar)
    {
        var s = await AbrirRevalidacionAsync();
        var nivel = (await EnColaAsync(s))!.Revalidaciones.Single();
        var validar = new DecidirRevalidacionInboundCommand(s.ContratoAccesoId, s.DocumentoOrigenId, nivel, AccionRevalidacionInbound.Validar);

        async Task<IReadOnlyList<DecisionRevalidacionPendienteDto>> Recuperar(Guid centroId)
        {
            await using var db = Contexto(_lector.Id, _relevoLector);
            var consulta = new ObtenerDecisionesRevalidacionQueryHandler(new AutorizacionInboundQuePermite(), db, Alcance(),
                Relevo(), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_relevoLector)), db, db, db,
                new LectorDocumentosInboundEnBase(db), TimeProvider.System, new InvalidadorAlcanceInerte());
            return await consulta.Handle(new(centroId), default);
        }

        async Task<Result<Guid>> Ejecutar(DecidirRevalidacionInboundCommand orden, ActorAuditoria? actor = null, bool relevo = false)
        {
            var id = relevo ? _relevoLector : _usuarioLector;
            await using var db = Contexto(_lector.Id, id);
            var servicio = new DecidirRevalidacionInboundCommandHandler(new AutorizacionInboundQuePermite(), db, Alcance(),
                relevo ? Relevo() : Usuario(), new ActorAuditoriaFijoFalso(actor ?? ActorAuditoria.Normal(id)),
                new RevalidacionInboundRepository(db), db, db, db, new LectorDocumentosInboundEnBase(db),
                new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(
                    new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(Almacen(_lector.Id))),
                SerializarFechas(db), db, db, TimeProvider.System);
            return await servicio.Handle(orden, default);
        }

        (await Ejecutar(validar, ActorAuditoria.SinResolver)).Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        (await Ejecutar(validar with { NivelVisto = nivel with { ToleranciaDias = 90 } })).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        var primera = await Ejecutar(validar);
        primera.EsExitoso.Should().BeTrue();
        var confirmar = validar with { Accion = AccionRevalidacionInbound.Confirmar, DecisionId = primera.Valor };
        (await Ejecutar(confirmar)).Error.Should().Be(VeredictoInboundErrores.EnPlazo);
        (await Ejecutar(confirmar with { Accion = AccionRevalidacionInbound.Deshacer }, relevo: true))
            .Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        (await Ejecutar(confirmar with { Accion = AccionRevalidacionInbound.Deshacer })).EsExitoso.Should().BeTrue();
        var segunda = await Ejecutar(validar with
        {
            Accion = AccionRevalidacionInbound.Rechazar,
            Rechazo = new(CausaRechazoEvidenciaInbound.Incompleto, "Falta anexo")
        });
        segunda.EsExitoso.Should().BeTrue();
        (await Ejecutar(confirmar)).EsFallido.Should().BeTrue();
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        var descartar = confirmar with { Accion = AccionRevalidacionInbound.DescartarObsoleta, DecisionId = segunda.Valor };
        (await Ejecutar(descartar)).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        (await Recuperar(Guid.NewGuid())).Should().BeEmpty();
        if (ajustar)
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            await using var tx = await db.Database.BeginTransactionAsync();
            (await new ContratoAccesoRepository(db).ObtenerBloqueandoCierreAsync(s.ContratoAccesoId)).Should().NotBeNull();
            var requisito = await db.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == s.RequisitoId);
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == s.TipoDocumentoId);
            db.Add(AjusteRequisitoContrato.Modificar(s.ContratoAccesoId, requisito, tipo,
                new(ModoVigenciaRequisito.Fija, 7, null, null), "Cambio del contrato", _usuarioLector, _hoy, null, _hoy));
            await db.SaveChangesAsync();
            var concurrente = Ejecutar(confirmar with { DecisionId = segunda.Valor }, relevo: true);
            bool espero;
            try
            {
                espero = await EsperaAlBloqueanteAsync(Pid(db), concurrente);
            }
            finally
            {
                await tx.CommitAsync();
            }
            (await concurrente).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
            espero.Should().BeTrue();
        }
        var pendiente = (await Recuperar(_contrato.CentroId)).Should().ContainSingle().Which;
        pendiente.DecisionId.Should().Be(segunda.Valor);
        pendiente.PuedeDeshacer.Should().BeFalse();
        pendiente.PuedeConfirmar.Should().Be(!ajustar);
        pendiente.NivelCambiado.Should().Be(ajustar);
        var retomar = confirmar with { DecisionId = pendiente.DecisionId, NivelVisto = pendiente.Nivel };
        if (ajustar)
        {
            (await Ejecutar(retomar, relevo: true)).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
            (await Ejecutar(retomar with { Accion = AccionRevalidacionInbound.DescartarObsoleta }, relevo: true))
                .EsExitoso.Should().BeTrue();
            (await EnColaAsync(s))!.Revalidaciones.Single().Vigencias.Single().Meses.Should().Be(7);
            return;
        }
        if (sustituir)
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            var plantilla = await db.PlantillasRequisitos.Include(p => p.Requisitos)
                .SingleAsync(p => p.Requisitos.Any(r => r.Id == s.RequisitoId));
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == s.TipoDocumentoId);
            plantilla.EditarRequisitoTambienParaExistentes(s.RequisitoId, tipo, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 8, null, false, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            await db.SaveChangesAsync();
            (await Ejecutar(confirmar with { DecisionId = segunda.Valor })).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
            var retirada = (await Recuperar(_contrato.CentroId)).Should().ContainSingle().Which;
            retirada.Tipo.Should().BeNull();
            retirada.Nivel.Should().BeNull();
            (await Ejecutar(descartar with { NivelVisto = null, RevalidacionObsoletaId = retirada.RevalidacionId },
                relevo: true)).EsExitoso.Should().BeTrue();
            (await db.Set<DecisionRevalidacionInbound>().SingleAsync(d => d.Id == segunda.Valor)).Estado
                .Should().Be(EstadoVeredictoInbound.Descartado);
            return;
        }
        (await Ejecutar(retomar, relevo: true)).EsExitoso.Should().BeTrue();
        (await Recuperar(_contrato.CentroId)).Should().BeEmpty();
        (await CoberturaDeAsync(s)).Should().Be(RestriccionCobertura.Rechazada);
        (await EnColaAsync(s)).Should().BeNull();
        await using var control = Contexto(_lector.Id, _usuarioLector);
        var original = await control.EvidenciasInbound.SingleAsync(e => e.Id == s.EvidenciaId);
        original.Version.Should().Be(s.VersionEvidencia);
        original.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
    }

    private async Task<RevalidacionRequisitoInbound> AbrirRevalidacionAsync()
    {
        // El permiso de escritura solo se ensaya en la base aislada hasta conectar la revisión efectiva y D-12.
        await using var propietaria = new NpgsqlConnection(_cadena);
        await propietaria.OpenAsync();
        await using var permisos = new NpgsqlCommand("""
            SELECT count(*) FROM pg_catalog.pg_class c
            WHERE c.oid IN ('public."RevalidacionesRequisitoInbound"'::regclass, 'public."DecisionesRevalidacionInbound"'::regclass)
              AND c.relrowsecurity AND c.relforcerowsecurity
              AND has_table_privilege('cae_app_runtime', c.oid, 'SELECT')
              AND NOT has_any_column_privilege('cae_app_runtime', c.oid, 'INSERT,UPDATE')
              AND NOT has_any_column_privilege('cae_app_soporte', c.oid, 'SELECT,INSERT,UPDATE')
              AND NOT has_table_privilege('cae_app_runtime', c.oid, 'DELETE,TRUNCATE')
            """, propietaria);
        (await permisos.ExecuteScalarAsync()).Should().Be(2L);
        await using var habilitar = new NpgsqlCommand("""
            GRANT INSERT ON TABLE public."RevalidacionesRequisitoInbound" TO cae_app_runtime;
            GRANT INSERT, UPDATE ("Estado", "CerradaPorUsuarioId", "CerradaEnUtc")
                ON TABLE public."DecisionesRevalidacionInbound" TO cae_app_runtime;
            """, propietaria);
        await habilitar.ExecuteNonQueryAsync();
        var evidenciaId = await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        var atributos = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var requisito = plantilla.AnadirRequisito(tipo, null, atributos);
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        plantilla.EditarRequisitoParaAltasPosteriores(requisito.Id, tipo, null, atributos with { VigenciaMeses = 11 });
        await contexto.SaveChangesAsync();
        await using var tx = await contexto.Database.BeginTransactionAsync();
        plantilla.EditarRequisitoTambienParaExistentes(requisito.Id, tipo, null, atributos with { VigenciaMeses = 10 });
        await contexto.SaveChangesAsync();
        requisito.VersionTambienExistentes.Should().Be(plantilla.Version);
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == evidenciaId);
        var participacion = await contexto.Set<ParticipacionContratoAcceso>().SingleAsync(p => p.ContratoAccesoId == _contrato.Id);
        var solicitud = RevalidacionRequisitoInbound.Solicitar(requisito.Id, plantilla.Version,
            participacion, evidencia, tipo, _usuarioLector, DateTime.UtcNow);
        contexto.Add(solicitud);
        await contexto.SaveChangesAsync();
        await tx.CommitAsync();
        plantilla.EditarRequisitoParaAltasPosteriores(requisito.Id, tipo, null, atributos with { VigenciaMeses = 9 });
        await contexto.SaveChangesAsync();
        return solicitud;
    }

    private RevalidacionRequisitoInbound.Lectura LecturaRevalidacion(RevalidacionRequisitoInbound s) =>
        new(s.Id, s.RevisionId, s.VersionEvidencia, new(s.ContratoAccesoId, s.TenantOrigenId, s.DocumentoOrigenId,
            s.HuellaSha256, s.TipoDocumentoId, s.FechaEmision, s.FechaVencimiento), _usuarioLector, false, new string('b', 64));

    private async Task<RestriccionCobertura> CoberturaDeAsync(RevalidacionRequisitoInbound solicitud)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var requisito = await contexto.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == solicitud.RequisitoId);
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == solicitud.EvidenciaId);
        requisito.VersionTambienExistentes.Should().Be(solicitud.RevisionId);
        requisito.HistorialEdiciones.Revisiones.Select(r => r.TambienExistentes).Should().Equal(false, true, false);
        requisito.HistorialEdiciones.Revisiones[1].RevisionAplicadaId.Should().Be(solicitud.RevisionId);
        requisito.HistorialEdiciones.ParaContrato(requisito, _contrato.OrdenAltaRequisitos).VigenciaMeses.Should().Be(10);
        requisito.VigenciaMeses.Should().Be(9);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var meses = await tec.Database.SqlQuery<int>($"""
            SELECT "VigenciaMeses" AS "Value" FROM public.app_inbound_tec_requerimientos()
            WHERE "ContratoAccesoId" = {_contrato.Id} AND "RequisitoId" = {requisito.Id}
            """).SingleAsync();
        meses.Should().Be(10);
        var coberturas = await CoberturasRevalidacionInbound.LeerAsync(contexto, [requisito], [_contrato.Id], CancellationToken.None);
        var cobertura = coberturas!.Restriccion(requisito.Id, evidencia, solicitud.ParticipacionId);
        var veredictos = await new LectorVeredictosTecEnBase(tec).VeredictosAsync();
        var nivel = veredictos.Single(v => v.DocumentoOrigenId == solicitud.DocumentoOrigenId
            && v.ContratoAccesoId == solicitud.ContratoAccesoId).Revisiones.Should().ContainSingle().Which;
        nivel.RequisitoId.Should().Be(requisito.Id);
        nivel.Conservada.Should().BeFalse();
        nivel.Estado.Should().Be(cobertura switch
        {
            RestriccionCobertura.Pendiente => EstadoRevisionNivelTec.Pendiente,
            RestriccionCobertura.Rechazada => EstadoRevisionNivelTec.Incompleta,
            RestriccionCobertura.Ninguna => EstadoRevisionNivelTec.Validada,
            _ => throw new InvalidOperationException("Se esperaba una revisión vigente.")
        });
        await using var ajeno = Contexto(_otro.Id, _usuarioOtro);
        (await new LectorVeredictosTecEnBase(ajeno).VeredictosAsync())
            .Should().NotContain(v => v.DocumentoOrigenId == solicitud.DocumentoOrigenId);
        return cobertura;
    }

    [Fact]
    public async Task RevalidacionB23_un_cambio_general_posterior_invalida_la_lectura_y_protege_el_historial()
    {
        var s = await AbrirRevalidacionAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var solicitud = await contexto.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var plantilla = await contexto.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.Requisitos.Any(r => r.Id == s.RequisitoId));
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        var vigente = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 9, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        plantilla.EditarRequisitoTambienParaExistentes(s.RequisitoId, tipo, null, vigente).Should().BeTrue();
        await contexto.SaveChangesAsync();
        var requisito = plantilla.Requisitos.Single();
        requisito.VersionTambienExistentes.Should().NotBe(s.RevisionId);
        (await EnColaAsync(s)).Should().BeNull();
        requisito.HistorialEdiciones.ParaContrato(requisito, _contrato.OrdenAltaRequisitos).VigenciaMeses.Should().Be(9);
        plantilla.EditarRequisitoTambienParaExistentes(s.RequisitoId, tipo, null, vigente).Should().BeFalse();
        solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        var obsoleta = await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        obsoleta.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        obsoleta.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("TR_Revalidacion_Revision");

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var tx = await conexion.BeginTransactionAsync();
        var sql = new EdicionGeneralRequisitoInbound().DownOperations.OfType<SqlOperation>().First().Sql;
        await using var revertir = new NpgsqlCommand(sql, conexion, tx);
        var error = await FluentActions.Awaiting(() => revertir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task RevalidacionB23_solo_una_decision_concurrente_y_se_conserva_el_intento_deshecho()
    {
        var s = await AbrirRevalidacionAsync();
        await using var primero = Contexto(_lector.Id, _usuarioLector);
        await using var segundo = Contexto(_lector.Id, _usuarioLector);
        var a = await primero.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var b = await segundo.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var lectura = LecturaRevalidacion(s);
        var decision = a.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        b.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Incompleto, "Falta anexo");
        await using var tx = await primero.Database.BeginTransactionAsync();
        await primero.SaveChangesAsync();
        var pendiente = segundo.SaveChangesAsync();
        bool espero;
        try
        {
            espero = await EsperaAlBloqueanteAsync(Pid(primero), pendiente);
        }
        finally
        {
            await tx.CommitAsync();
        }
        var error = await FluentActions.Awaiting(() => pendiente).Should().ThrowAsync<DbUpdateException>();
        error.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("IX_DecisionRevalidacion_Unica");
        espero.Should().BeTrue();
        decision.Deshacer(_usuarioLector, DateTime.UtcNow);
        await primero.SaveChangesAsync();
        a.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Incompleto, "Falta anexo");
        await primero.SaveChangesAsync();

        await using var control = Contexto(_lector.Id, _usuarioLector);
        var historial = (await control.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync()).Decisiones;
        historial.Should().HaveCount(2);
        historial.Single(d => d.Id == decision.Id).Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
        historial.Single(d => d.Id != decision.Id).CausaRechazo.Should().Be(CausaRechazoEvidenciaInbound.Incompleto);
        (await CoberturaDeAsync(s)).Should().Be(RestriccionCobertura.Pendiente);
        (await control.EvidenciasInbound.SingleAsync()).Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        await using var ajeno = Contexto(_contratista.Id, _usuarioContratista);
        (await ajeno.Set<RevalidacionRequisitoInbound>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.Set<DecisionRevalidacionInbound>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task RevalidacionB23_un_nuevo_intento_espera_el_cierre_y_recibe_la_ventana_completa()
    {
        var s = await AbrirRevalidacionAsync();
        await using var primero = Contexto(_lector.Id, _usuarioLector);
        await using var segundo = Contexto(_lector.Id, _usuarioLector);
        var a = await primero.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var b = await segundo.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var lectura = LecturaRevalidacion(s);
        var decision = a.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await primero.SaveChangesAsync();
        var antiguo = b.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Ilegible, "Texto borroso");
        await using var tx = await primero.Database.BeginTransactionAsync();
        decision.Deshacer(_usuarioLector, DateTime.UtcNow);
        await primero.SaveChangesAsync();
        var pendiente = segundo.SaveChangesAsync();
        DateTime antesDeConfirmar;
        try
        {
            (await EsperaAlBloqueanteAsync(Pid(primero), pendiente)).Should().BeTrue();
            antesDeConfirmar = DateTime.UtcNow;
        }
        finally
        {
            await tx.CommitAsync();
        }
        await pendiente;
        antiguo.RegistradoEnUtc.Should().BeOnOrAfter(antesDeConfirmar.AddMicroseconds(-1));
        antiguo.RegistradoEnUtc.Should().BeOnOrAfter(decision.CerradaEnUtc!.Value);
        antiguo.EfectivoDesdeUtc.Should().Be(antiguo.RegistradoEnUtc + VeredictoInbound.VentanaDeshacer);
    }

    [Fact]
    public async Task RevalidacionB23_protege_el_original_la_ventana_y_la_reversion()
    {
        var s = await AbrirRevalidacionAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var solicitud = await contexto.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var decision = solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await contexto.SaveChangesAsync();
        var precoz = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE public."DecisionesRevalidacionInbound"
               SET "Estado" = 'Materializado', "CerradaPorUsuarioId" = {_usuarioLector}, "CerradaEnUtc" = "EfectivoDesdeUtc" + interval '1 second'
             WHERE "Id" = {decision.Id}
            """)).Should().ThrowAsync<PostgresException>();
        precoz.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        var cambio = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE public."RevalidacionesRequisitoInbound" SET "HuellaSha256" = repeat('0',64) WHERE "Id" = {s.Id}"""))
            .Should().ThrowAsync<PostgresException>();
        cambio.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        var espera = decision.EfectivoDesdeUtc - DateTime.UtcNow;
        if (espera > TimeSpan.Zero)
            await Task.Delay(espera + TimeSpan.FromMilliseconds(50));
        solicitud.Materializar(decision.Id, LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
        contexto.ChangeTracker.Clear();
        var firme = await contexto.Set<DecisionRevalidacionInbound>().SingleAsync();
        firme.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        firme.CerradaPorUsuarioId.Should().Be(_usuarioLector);
        (await CoberturaDeAsync(s)).Should().Be(RestriccionCobertura.Ninguna);
        var reabrir = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE public."DecisionesRevalidacionInbound"
               SET "Estado" = 'Descartado', "CerradaEnUtc" = clock_timestamp()
             WHERE "Id" = {decision.Id}
            """)).Should().ThrowAsync<PostgresException>();
        reabrir.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var tx = await conexion.BeginTransactionAsync();
        await tx.SaveAsync("antes_de_revertir_nivel");
        var sqlNivel = new HuellaNivelRevalidacionInbound().DownOperations.OfType<SqlOperation>().First().Sql;
        await using var revertirNivel = new NpgsqlCommand(sqlNivel, conexion, tx);
        var falloNivel = await FluentActions.Awaiting(() => revertirNivel.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        falloNivel.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync("antes_de_revertir_nivel");
        await tx.SaveAsync("antes_de_revertir_tec");
        var sqlTec = new VeredictosTecPorNivel().DownOperations.OfType<SqlOperation>().First().Sql;
        await using var revertirTec = new NpgsqlCommand(sqlTec, conexion, tx);
        var falloTec = await FluentActions.Awaiting(() => revertirTec.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        falloTec.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync("antes_de_revertir_tec");
        var sql = new RevalidacionPorRequisitoInbound().DownOperations.OfType<SqlOperation>().Single().Sql;
        await using var revertir = new NpgsqlCommand(sql, conexion, tx);
        var error = await FluentActions.Awaiting(() => revertir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync();
    }
}
