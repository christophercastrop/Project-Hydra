using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>El plazo y los intentos del registro. Lo que se guarda de verdad se prueba con el contexto real en Web.Tests.</summary>
public class RegistroEnvioAceptadoTests
{
    private static readonly DateTime AceptadoEnUtc = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly List<IntentoDeRegistro> _intentos = [];
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly Conversacion _conversacion = new("Hilo", Guid.NewGuid());

    [Fact]
    public async Task Con_una_base_que_no_responde_termina_al_agotar_el_plazo_y_no_empieza_otro_intento()
    {
        var laBase = new BaseFalsa(ct => Task.Delay(Timeout.Infinite, ct));

        var resultado = await RegistrarAsync(laBase, TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(20));

        resultado.Should().Be(ResultadoRegistro.Incierto, "el guardado empezó y no se sabe cómo terminó");
        laBase.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Tras_tres_choques_un_cuarto_intento_guarda_solo_el_mensaje_con_el_mismo_identificador_y_la_misma_fecha()
    {
        var laBase = new BaseFalsa(_ => throw new DbUpdateConcurrencyException("Otra persona la guardó."));

        (await RegistrarAsync(laBase)).Should().Be(ResultadoRegistro.NoConsta, "la base rechazó los cuatro y el mensaje no está");

        laBase.Guardados.Should().Be(4);
        _conversaciones.ConVersionExigida.Should().HaveCount(3);
        _conversaciones.SoloConLoAnadido.Should().ContainSingle();
        _conversaciones.Bloqueadas.Should().Equal([_conversacion.Id], "solo el que no compara la bloquea");
        _transaccion.Ejecutadas.Should().Be(1, "y lo hace en una transacción");
        _intentos.Select(i => i.SoloElMensaje).Should().Equal(false, false, false, true);
        _intentos.Select(i => i.MensajeId).Distinct().Should().ContainSingle().Which.Should().NotBe(Guid.Empty);
        _intentos.Should().OnlyContain(i => i.AceptadoEnUtc == AceptadoEnUtc);
    }

    [Fact]
    public async Task Si_el_ultimo_fallo_no_es_un_choque_no_se_deja_de_comparar_la_version()
    {
        var laBase = new BaseFalsa(_ => throw new DbUpdateException("La base no responde."));

        (await RegistrarAsync(laBase)).Should().Be(ResultadoRegistro.Incierto);

        laBase.Guardados.Should().Be(RegistroEnvioAceptado.MaximoIntentos);
        _conversaciones.SoloConLoAnadido.Should().BeEmpty();
        _conversaciones.Bloqueadas.Should().BeEmpty();
    }

    private Task<ResultadoRegistro> RegistrarAsync(BaseFalsa laBase, TimeSpan? tope = null)
    {
        _conversaciones.Agregar(_conversacion);
        return new RegistroEnvioAceptado(
                _conversaciones, new ComunicacionesQueryContextFalso(), laBase, new RecargaFalsa(_conversaciones, _conversacion.Id),
                new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), NullLogger.Instance)
            .RegistrarAsync(
                _conversacion, new EnvioAceptado("Graph", AceptadoEnUtc, ActorAuditoria.SinResolver, _conversacion.TenantId, CanalConversacion.Correo, null),
                (destino, intento) =>
                {
                    _intentos.Add(intento);
                    destino.AgregarMensaje(
                        DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@ejemplo.es", "Hola", intento.AceptadoEnUtc,
                        mensajeId: intento.MensajeId);
                    return Task.CompletedTask;
                },
                _transaccion, tope);
    }

    private sealed class BaseFalsa(Func<CancellationToken, Task> alGuardar) : IUnitOfWork
    {
        public int Guardados { get; private set; }

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Guardados++;
            await alGuardar(cancellationToken);
            return 1;
        }
    }

    /// <summary>Como el contexto real, tras soltar lo pendiente la conversación se vuelve a leer sin el mensaje que no se guardó.</summary>
    private sealed class RecargaFalsa(ConversacionRepositorioFalso conversaciones, Guid id) : IDescarteCambiosPendientes
    {
        public void DescartarCambiosPendientes()
        {
            var guardada = new Conversacion("Hilo", Guid.NewGuid());
            typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(guardada, id);
            conversaciones.Conversaciones.Clear();
            conversaciones.Conversaciones.Add(guardada);
        }
    }
}
