using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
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
        plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == evidenciaId);
        var participacion = await contexto.Set<ParticipacionContratoAcceso>().SingleAsync(p => p.ContratoAccesoId == _contrato.Id);
        var solicitud = RevalidacionRequisitoInbound.Solicitar(plantilla.Requisitos.Single().Id, Guid.NewGuid(),
            participacion, evidencia, tipo, _usuarioLector, DateTime.UtcNow);
        contexto.Add(solicitud);
        await contexto.SaveChangesAsync();
        return solicitud;
    }

    private RevalidacionRequisitoInbound.Lectura LecturaRevalidacion(RevalidacionRequisitoInbound s) =>
        new(s.Id, s.RevisionId, s.VersionEvidencia, new(s.ContratoAccesoId, s.TenantOrigenId, s.DocumentoOrigenId,
            s.HuellaSha256, s.TipoDocumentoId, s.FechaEmision, s.FechaVencimiento), _usuarioLector, false);

    private async Task<RestriccionCobertura> CoberturaDeAsync(RevalidacionRequisitoInbound solicitud, Guid revision)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var requisito = await contexto.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == solicitud.RequisitoId);
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == solicitud.EvidenciaId);
        // Simular solo la edición en memoria. Las solicitudes y los veredictos se leen con el rol de ejecución.
        var aplicada = RevisionRequisito.AntesDeEditar(requisito, 1, true) with { RevisionAplicadaId = revision };
        var posterior = RevisionRequisito.AntesDeEditar(requisito, 2, false);
        contexto.Entry(requisito).Property(r => r.HistorialEdiciones).CurrentValue = new([aplicada, posterior]);
        var coberturas = await CoberturasRevalidacionInbound.LeerAsync(contexto, [requisito], [_contrato.Id], CancellationToken.None);
        return coberturas!.Restriccion(requisito.Id, evidencia, solicitud.ParticipacionId);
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
        (await CoberturaDeAsync(s, s.RevisionId)).Should().Be(RestriccionCobertura.Pendiente);
        (await CoberturaDeAsync(s, Guid.NewGuid())).Should().Be(RestriccionCobertura.Ninguna);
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
        (await CoberturaDeAsync(s, s.RevisionId)).Should().Be(RestriccionCobertura.Ninguna);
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
        var sql = new RevalidacionPorRequisitoInbound().DownOperations.OfType<SqlOperation>().Single().Sql;
        await using var revertir = new NpgsqlCommand(sql, conexion, tx);
        var error = await FluentActions.Awaiting(() => revertir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync();
    }
}
