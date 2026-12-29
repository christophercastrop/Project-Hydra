using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vuelta04_El_mismo_Trabajador_sigue_bloqueado_al_cerrar_la_escritura(bool desdeDevuelta)
    {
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

        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        Guid? devuelta = desdeDevuelta ? await InsertarDevueltaAsync() : null;
        var noApto = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, corrige: devuelta);
        var ultima = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: true, corrige: noApto);
        var abierto = await EstadoAsync();
        abierto.Should().Be(EstadoAptitudInbound.NoApto);

        // Sin Down ni reescritura. Una corrección válida solo falla por el cierre de 04.
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-cerrar.sql");
        (await ErrorAlInsertarAsync(ultima)).Should().Be((PostgresErrorCodes.CheckViolation, freno));
        (await EstadoAsync()).Should().Be(abierto);
        (await EnCorreccionAsync()).Should().Equal(noApto);

        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-abrir.sql");
        await ConclusionAsync(ConclusionAptitud.Apto, rechazada: false, corrige: ultima, meses: 1);
        await GuionesVueltaInbound.EjecutarAsync(_cadena, "04-cerrar.sql");
        (await EstadoAsync()).Should().Be(EstadoAptitudInbound.Apto, "la última corrección ya está aceptada");

        // Todavía no hay comando de devolución. Enviar el alta completa con el rol de ejecución.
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
