using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    // Los lectores de 8B necesitan el esquema completo. Primero comprobamos la vuelta
    // con las columnas comunes y después repetimos el cierre para esos lectores.
    private async Task CambiarCierreDeEscrituraAsync(bool abrir)
    {
        await using var contexto = ContextoDeMigracion();
        var historial = (await contexto.Database.GetAppliedMigrationsAsync()).ToArray();
        historial.Should().Equal(contexto.Database.GetMigrations());
        if (!abrir)
        {
            await using var lector = Contexto(_lector.Id, _usuarioLector);
            var evidencias = lector.EvidenciasInbound.Where(e => e.ContratoAccesoId == _contrato.Id)
                .OrderBy(e => e.Id)
                .Select(e => new { e.Id, e.Estado, e.ConclusionAptitud, e.CorrigeEvidenciaId });
            var antes = await evidencias.ToListAsync();
            var pendientes = await EnCorreccionAsync();

            await RevocarSinEleccionAsync();
            await MigrarEscrituraAsync(abrir: false);
            (await evidencias.ToListAsync()).Should().Equal(antes);
            (await EnCorreccionAsync()).Should().BeEquivalentTo(pendientes);
            (await ErrorAlInsertarAsync(null)).Should().Be((PostgresErrorCodes.CheckViolation, "TR_EvidenciasInbound_04"));

            await MigrarEscrituraAsync(abrir: true);
            await contexto.GetService<IMigrator>().MigrateAsync();
            await OtorgarDeNuevoAsync();
            (await contexto.Database.GetAppliedMigrationsAsync()).Should().Equal(historial);
            (await evidencias.ToListAsync()).Should().Equal(antes);
            (await EnCorreccionAsync()).Should().BeEquivalentTo(pendientes);
        }

        var apertura = new CaeManager.Migrations.PostgreSQL.Migrations.AbreEscrituraCertificadosInbound();
        var operaciones = abrir ? apertura.UpOperations : apertura.DownOperations;
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        foreach (var comando in contexto.GetService<IMigrationsSqlGenerator>().Generate(operaciones))
        {
            comando.TransactionSuppressed.Should().BeFalse();
            await using var orden = contexto.Database.GetDbConnection().CreateCommand();
            orden.Transaction = transaccion.GetDbTransaction();
            orden.CommandText = comando.CommandText;
            await orden.ExecuteNonQueryAsync();
        }
        await transaccion.CommitAsync();
        (await contexto.Database.GetAppliedMigrationsAsync()).Should().Equal(historial);
        var cerrado = await contexto.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT FROM pg_catalog.pg_trigger
                WHERE tgrelid = 'public."EvidenciasInbound"'::regclass
                  AND tgname = 'TR_EvidenciasInbound_04' AND tgenabled IN ('O','A')) AS "Value"
            """).SingleAsync();
        cerrado.Should().Be(!abrir);
    }

    private async Task MigrarEscrituraAsync(bool abrir)
    {
        await using var contexto = ContextoDeMigracion();
        var migraciones = contexto.Database.GetMigrations().ToList();
        var posicion = migraciones.IndexOf("20261229030000_AbreEscrituraCertificadosInbound");
        posicion.Should().BePositive();
        var destino = migraciones[abrir ? posicion : posicion - 1];
        await contexto.GetService<IMigrator>().MigrateAsync(destino);
        (await contexto.Database.GetAppliedMigrationsAsync()).Last().Should().Be(destino);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vuelta04_El_mismo_Trabajador_sigue_bloqueado_al_cerrar_la_escritura(bool desdeDevuelta)
    {
        await CambiarCierreDeEscrituraAsync(abrir: false);
        await ExigirElCertificadoAsync();
        var anterior = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, meses: 3);
        (await EstadoAsync()).Should().Be(EstadoAptitudInbound.Apto);
        const string freno = "TR_EvidenciasInbound_04";
        var denegada = (await FluentActions.Awaiting(() => InsertarDevueltaAsync()).Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>().Subject;
        (denegada.SqlState, denegada.ConstraintName).Should().Be((PostgresErrorCodes.CheckViolation, freno));
        (await ErrorAlInsertarAsync(null)).Should().Be((PostgresErrorCodes.CheckViolation, freno));
        (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Estado\"='Rechazada' WHERE \"Id\"='{anterior}'"))
            .Should().Be((PostgresErrorCodes.CheckViolation, freno));

        await CambiarCierreDeEscrituraAsync(abrir: true);
        Guid? devuelta = desdeDevuelta ? await InsertarDevueltaAsync() : null;
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, corrige: devuelta);
        var ultima = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: true, corrige: noApto);
        var abierto = await EstadoAsync();
        abierto.Should().Be(EstadoAptitudInbound.NoApto);

        // El Down conserva los datos. Una corrección válida solo falla por el cierre de 04.
        await CambiarCierreDeEscrituraAsync(abrir: false);
        (await ErrorAlInsertarAsync(ultima)).Should().Be((PostgresErrorCodes.CheckViolation, freno));
        (await EstadoAsync()).Should().Be(abierto);
        (await EnCorreccionAsync()).Should().Equal(noApto);

        await CambiarCierreDeEscrituraAsync(abrir: true);
        var aceptada = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, corrige: ultima, meses: 1);
        await CambiarCierreDeEscrituraAsync(abrir: false);
        (await EstadoAsync()).Should().Be(EstadoAptitudInbound.Apto, "la última corrección ya está aceptada");

        await using var destino = Contexto(_lector.Id);
        var ajuste = ConfiguracionInboundTenant.PorOmision();
        ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
        destino.ConfiguracionesInboundTenant.Add(ajuste);
        await destino.SaveChangesAsync();
        var previa = await destino.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == aceptada);
        await using var origen = Contexto(_contratista.Id, _usuarioContratista);
        var ana = await origen.Trabajadores.SingleAsync(t => t.Id == _ana);
        ana.CorregirDocumentoIdentidad("X1234567L");
        await origen.SaveChangesAsync();
        await using var lector = Contexto(_lector.Id, _usuarioLector);
        var actual = await lector.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == aceptada);
        actual.Version.Should().NotBe(previa.Version);
        (actual.CorrigeEvidenciaId, actual.Estado, actual.ConclusionAptitud)
            .Should().Be((previa.CorrigeEvidenciaId, previa.Estado, previa.ConclusionAptitud));
        var pendientes = ((IEvidenciasInboundQueryContext)lector).PendientesDeIdentidad!;
        (await pendientes.AnyAsync(id => id == aceptada)).Should().BeTrue();
        (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Version\"='{previa.Version}' WHERE \"Id\"='{aceptada}'"))
            .Should().Be((PostgresErrorCodes.CheckViolation, freno));
        (await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"Estado\"='Rechazada' WHERE \"Id\"='{aceptada}'"))
            .Should().Be((PostgresErrorCodes.CheckViolation, freno));

        // Probar directamente la protección de la base con el rol de ejecución.
        async Task<Guid> InsertarDevueltaAsync()
        {
            await using var contexto = Contexto(_lector.Id, _usuarioLector);
            var fila = Conclusion(ConclusionAptitud.Apto);
            fila.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Ilegible", _usuarioLector, fila.ValidadaEnUtc);
            var alta = contexto.EvidenciasInbound.Add(fila);
            alta.Property(e => e.ConclusionAptitud).CurrentValue = null;
            alta.Property(e => e.ArchivoUrl).CurrentValue = null;
            alta.Property(e => e.HuellaSha256).CurrentValue = null;
            await contexto.SaveChangesAsync();
            return fila.Id;
        }

        async Task<EstadoAptitudInbound> EstadoAsync()
        {
            await using var gestion = Contexto(_lector.Id, _usuarioLector);
            var resultado = await new EvaluadorAptitudInbound(gestion, gestion, gestion, gestion, Alcance())
                .EvaluarAsync(_contrato.CentroId, _ana, default);
            return resultado.Trabajadores.Single(t => t.Dto.TrabajadorId == _ana).Dto.Estado;
        }
    }
}
