using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Excepcion_de_acceso_exige_la_misma_asignacion_y_conserva_decision_y_retirada()
    {
        var inicio = DiaDeNegocio.InicioEnUtc(_hoy.AddDays(2)).AddHours(9);
        var fin = inicio.AddHours(3);
        await using var tec = Contexto(_contratista.Id);
        var alta = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a =>
            a.ContratoAccesoId == _vigente.Id && a.TrabajadorId == _ana);
        var confirmada = new AsignacionParaExcepcion(alta.Id, _lector.Id, _vigente.CentroId, _vigente.Id, _contratista.Id, _ana);
        SolicitudExcepcionAcceso Nueva(Guid asignacion, Guid actor) =>
            new(_vigente, confirmada with { Id = asignacion }, _vigente.Participaciones.Single().Id, inicio, fin,
                "Revisión de turno", actor, DateTime.UtcNow);

        async Task Rechazar(SolicitudExcepcionAcceso solicitud, string restriccion)
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            db.Add(solicitud);
            var error = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be(restriccion);
        }

        await Rechazar(Nueva(Guid.NewGuid(), _usuarioLector), "CK_ExcepcionAcceso_Asignacion");
        await Rechazar(Nueva(alta.Id, _usuarioOtroLector), "CK_ExcepcionAcceso_Autor");
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var solicitud = Nueva(alta.Id, _usuarioLector);
        tce.Add(solicitud);
        await tce.SaveChangesAsync();
        await using var ajeno = Contexto(_contratista.Id, _usuarioContratista);
        (await ajeno.Set<SolicitudExcepcionAcceso>().AnyAsync()).Should().BeFalse();
        (await tce.Database.SqlQueryRaw<bool>("""
            SELECT row_security_active('public."SolicitudesExcepcionAcceso"'::regclass)
                AND NOT has_function_privilege(current_user, 'public.app_exigir_asignacion_excepcion_acceso()', 'EXECUTE')
                AND NOT has_table_privilege(current_user, 'public."SolicitudesExcepcionAcceso"', 'UPDATE,DELETE,TRUNCATE')
                AND NOT has_column_privilege(current_user, 'public."SolicitudesExcepcionAcceso"', 'Motivo', 'UPDATE') AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await using var otra = Contexto(_lector.Id, _usuarioLector);
        var anterior = await otra.Set<SolicitudExcepcionAcceso>().SingleAsync();
        solicitud.Decidir(_vigente, confirmada, true, "Revisión realizada", _usuarioLector, DateTime.UtcNow);
        await tce.SaveChangesAsync();
        anterior.Decidir(_vigente, confirmada, false, "Otra revisión", _usuarioLector, DateTime.UtcNow);
        await FluentActions.Awaiting(() => otra.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        var sobrescribir = await FluentActions.Awaiting(() => tce.Set<SolicitudExcepcionAcceso>()
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Autorizada, false))).Should().ThrowAsync<PostgresException>();
        sobrescribir.Which.ConstraintName.Should().Be("CK_ExcepcionAcceso_Decision");

        var pendiente = new SolicitudExcepcionAcceso(_vigente, confirmada, solicitud.ParticipacionId, fin, fin.AddHours(1),
            "Otra franja", _usuarioLector, DateTime.UtcNow);
        tce.Add(pendiente);
        await tce.SaveChangesAsync();
        alta.Retirar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        var nueva = AsignacionTrabajadorContratoAcceso.Asignar(_lector.Id, _vigente.Id, _vigente.CentroId,
            _ana, _usuarioContratista, DateTime.UtcNow);
        tec.Add(nueva);
        await tec.SaveChangesAsync();
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
        pendiente.Decidir(_vigente, confirmada, true, "Vínculo obsoleto", _usuarioLector, DateTime.UtcNow);
        var cambio = await FluentActions.Awaiting(() => tce.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        cambio.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("CK_ExcepcionAcceso_Asignacion");
        tce.ChangeTracker.Clear();
        var original = await tce.Set<SolicitudExcepcionAcceso>().SingleAsync(s => s.Id == solicitud.Id);
        original.Estado(_vigente, confirmada with { Id = nueva.Id }, inicio).Should().Be(EstadoSolicitudExcepcion.VinculoModificado);
        original.Retirar("Cambio de Asignación", _usuarioLector, DateTime.UtcNow);
        await tce.SaveChangesAsync();
        tce.ChangeTracker.Clear();
        var retirada = await tce.Set<SolicitudExcepcionAcceso>().SingleAsync(s => s.Id == solicitud.Id);
        retirada.Autorizada.Should().BeTrue();
        retirada.MotivoRetirada.Should().Be("Cambio de Asignación");

        await using var migrador = Contexto(_lector.Id);
        var migracion = new global::CaeManager.Migrations.PostgreSQL.Migrations.SolicitudesExcepcionAcceso();
        var comandos = migrador.GetService<IMigrationsSqlGenerator>().Generate(migracion.DownOperations);
        await using var tx = await migrador.Database.BeginTransactionAsync();
        await using var reversion = migrador.Database.GetDbConnection().CreateCommand();
        reversion.CommandText = string.Join(Environment.NewLine, comandos.Select(c => c.CommandText));
        reversion.Transaction = tx.GetDbTransaction();
        var fallo = await FluentActions.Awaiting(() => reversion.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        fallo.Which.ConstraintName.Should().Be("CK_ExcepcionAcceso_ReversionConHistorial");
        await tx.RollbackAsync();
    }
}
