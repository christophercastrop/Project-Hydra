using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

public class RegistroEventosConversacionSinDatosPersonalesTests
{
    private const string CorreoPersonal = "persona@ejemplo.test";

    [Fact]
    public async Task Un_fallo_al_registrar_Documento_actualizado_conserva_solo_el_diagnostico_y_la_conversacion()
    {
        var conversacionId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<RegistrarEventoDocumentoActualizadoHandler>();
        var handler = new RegistrarEventoDocumentoActualizadoHandler(
            new EventoConversacionRepositorioFalso(), new UnidadDeTrabajoQueFalla(), registro);

        await handler.Handle(new(conversacionId, Guid.NewGuid()), CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"No se pudo registrar el evento de Documento actualizado en la conversación {conversacionId}.")
            .And.Contain($"ConversacionId={conversacionId}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Un_fallo_al_registrar_Visita_creada_conserva_solo_el_diagnostico_y_la_conversacion()
    {
        var conversacion = new Conversacion("Solicitud de visita");
        var conversacionId = conversacion.Id;
        var conversaciones = new ConversacionRepositorioFalso();
        conversaciones.Conversaciones.Add(conversacion);
        var registro = new RegistroQueCapturaTodo<RegistrarEventoVisitaCreadaHandler>();
        var descarte = new DescarteCambiosPendientesFalso();
        var handler = new RegistrarEventoVisitaCreadaHandler(
            conversaciones, new EventoConversacionRepositorioFalso(), new UnidadDeTrabajoQueFalla(), registro, descarte);

        await handler.Handle(new(conversacionId, Guid.NewGuid(), conversacion.Version), CancellationToken.None);

        descarte.VecesDescartado.Should().Be(1, "el evento que no se guardó no puede quedar pendiente en el contexto");
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"No se pudo registrar el evento de Visita creada en la conversación {conversacionId}.")
            .And.Contain($"ConversacionId={conversacionId}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_fallo_al_registrar_Reclamacion_enviada_conserva_solo_el_diagnostico_y_la_conversacion(bool circuitoCerrado)
    {
        var conversacionId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<RegistrarEventoReclamacionEnviadaHandler>();
        var handler = new RegistrarEventoReclamacionEnviadaHandler(
            new EventoConversacionRepositorioFalso(), new UnidadDeTrabajoQueFalla(), registro, new DescarteCambiosPendientesFalso { Liberado = circuitoCerrado });

        await handler.Handle(new(conversacionId, Guid.NewGuid()), CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"No se pudo registrar el evento de reclamación enviada en la conversación {conversacionId}.")
            .And.Contain($"ConversacionId={conversacionId}").And.Contain("Diagnostico=InvalidOperationException");
    }

    private sealed class UnidadDeTrabajoQueFalla : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<int>(new InvalidOperationException(CorreoPersonal));
    }
}
