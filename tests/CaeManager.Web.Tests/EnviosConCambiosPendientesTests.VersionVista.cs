using CaeManager.Application.Comunicaciones.Commands.ResolverRespuestaSugerida;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

public partial class EnviosConCambiosPendientesTests
{
    /// <summary>
    /// «Enviar» confirma antes la sugerencia de Vega que quedara sin revisar y manda la versión leída antes de confirmarla: si
    /// confirmar la renovara, el envío chocaría siempre consigo mismo.
    /// </summary>
    [Fact]
    public async Task Confirmar_la_sugerencia_antes_de_enviar_no_cambia_la_version_de_la_conversacion()
    {
        await using var circuito = await AbrirAsync(Correo);
        var entranteId = await circuito.Mensajes.Where(m => m.ConversacionId == _hiloId && m.MensajeExternoId == "msg-1")
            .Select(m => m.Id).SingleAsync();
        var deVega = RespuestaSugerida.DeVega(_hiloId, entranteId, Texto, Guid.NewGuid(), DateTime.UtcNow);
        deVega.Insertar().EsExitoso.Should().BeTrue();
        await using (var siembra = CrearContexto(_tenant))
        {
            siembra.Add(deVega);
            await siembra.SaveChangesAsync();
        }

        var antes = await VersionAsync();

        var resultado = await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
            new ResolverRespuestaSugeridaCommand(deVega.Id, AccionRespuestaSugerida.Confirmar), circuito, Cartera,
            ademas: s => s.AddSingleton<IRespuestaSugeridaRepository>(new RespuestaSugeridaRepository(circuito)));

        resultado.EsExitoso.Should().BeTrue();
        (await VersionAsync()).Should().Be(antes);
    }
}
