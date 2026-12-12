using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// SQL02 y SQL07: qué rechazo temporal de la base traduce <see cref="RechazoTemporalContratoBehavior{TComando}"/> y a qué error.
/// Qué fallo de PostgreSQL es un rechazo temporal lo prueba <c>RechazoTemporalDeContratoTests</c> (Web.Tests), y el rechazo con
/// la base real, la suite de integración.
/// </summary>
public class RechazoTemporalContratoBehaviorTests
{
    private static readonly Guid Fila = Guid.NewGuid();

    private static EscrituraRechazadaPorElRelojDeLaBaseException Rechazo(RechazoTemporalDeLaBase motivo, Guid fila) =>
        new(motivo, fila, new DbUpdateException("Fallo al guardar"));

    private static Task<Result> Ejecutar<TComando>(TComando comando, Exception fallo) where TComando : ICommand =>
        new RechazoTemporalContratoBehavior<TComando>().Handle(comando, _ => throw fallo, CancellationToken.None);

    public static TheoryData<ICommand, RechazoTemporalDeLaBase, string, string> Traducidos => new()
    {
        { new AnularParticipacionContratoAccesoCommand(Guid.NewGuid(), Fila, Guid.NewGuid()), RechazoTemporalDeLaBase.ParticipacionYaEmpezada,
            "ContratoAcceso.TransicionNoPermitida", RechazoTemporalContratoBehavior<ICommand>.MensajeParticipacionYaEmpezada },
        { new RetirarParticipacionContratoAccesoCommand(Guid.NewGuid(), Fila, new DateOnly(2026, 12, 11), Guid.NewGuid()), RechazoTemporalDeLaBase.ParticipacionYaEmpezada,
            "ContratoAcceso.TransicionNoPermitida", RechazoTemporalContratoBehavior<ICommand>.MensajeParticipacionYaEmpezada },
        { new QuitarActividadContratoCommand(Fila, null, "Fin de los trabajos", Guid.NewGuid()), RechazoTemporalDeLaBase.CierreDeActividadFueraDeHora,
            "ActividadContrato.Invalida", "No se pudo completar la acción. Inténtalo de nuevo." },
    };

    [Theory]
    [MemberData(nameof(Traducidos))]
    public async Task El_rechazo_temporal_de_la_fila_del_comando_es_su_error_de_dominio(
        ICommand comando, RechazoTemporalDeLaBase motivo, string codigo, string mensaje)
    {
        var resultado = await EjecutarDinamico(comando, Rechazo(motivo, Fila));

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        resultado.Error.Mensaje.Should().Be(mensaje);
    }

    public static TheoryData<ICommand, RechazoTemporalDeLaBase> Comandos => new()
    {
        { new AnularParticipacionContratoAccesoCommand(Guid.NewGuid(), Fila, Guid.NewGuid()), RechazoTemporalDeLaBase.ParticipacionYaEmpezada },
        { new RetirarParticipacionContratoAccesoCommand(Guid.NewGuid(), Fila, new DateOnly(2026, 12, 11), Guid.NewGuid()), RechazoTemporalDeLaBase.ParticipacionYaEmpezada },
        { new QuitarActividadContratoCommand(Fila, null, "Fin de los trabajos", Guid.NewGuid()), RechazoTemporalDeLaBase.CierreDeActividadFueraDeHora },
    };

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task El_rechazo_temporal_de_otra_fila_se_propaga(ICommand comando, RechazoTemporalDeLaBase motivo)
    {
        var fallo = Rechazo(motivo, Guid.NewGuid());

        (await FluentActions.Awaiting(() => EjecutarDinamico(comando, fallo))
                .Should().ThrowAsync<EscrituraRechazadaPorElRelojDeLaBaseException>())
            .Which.Should().BeSameAs(fallo);
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task El_otro_rechazo_temporal_sobre_la_misma_fila_se_propaga(ICommand comando, RechazoTemporalDeLaBase motivo)
    {
        var otro = motivo == RechazoTemporalDeLaBase.ParticipacionYaEmpezada
            ? RechazoTemporalDeLaBase.CierreDeActividadFueraDeHora
            : RechazoTemporalDeLaBase.ParticipacionYaEmpezada;

        await FluentActions.Awaiting(() => EjecutarDinamico(comando, Rechazo(otro, Fila)))
            .Should().ThrowAsync<EscrituraRechazadaPorElRelojDeLaBaseException>();
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Un_DbUpdateException_sin_traducir_se_propaga(ICommand comando, RechazoTemporalDeLaBase motivo)
    {
        motivo.Should().BeDefined();
        // Lo que la persistencia no reconoce como rechazo temporal (cualquier otro 23514) llega aquí tal cual y sigue siendo un error.
        var fallo = new DbUpdateException("23514: otra restricción");

        (await FluentActions.Awaiting(() => EjecutarDinamico(comando, fallo)).Should().ThrowAsync<DbUpdateException>())
            .Which.Should().BeSameAs(fallo);
    }

    [Fact]
    public void Se_registra_solo_para_los_tres_comandos_y_dentro_de_la_restauracion_de_cambios()
    {
        var servicios = new ServiceCollection().AddApplication().ToList();
        var restauracion = servicios.FindIndex(d => d.ServiceType == typeof(IPipelineBehavior<,>)
            && d.ImplementationType == typeof(RestauracionCambiosDeComandoBehavior<,>));
        var traductores = servicios
            .Select((d, i) => (d, i))
            .Where(x => x.d.ImplementationType is { IsGenericType: true } tipo
                && tipo.GetGenericTypeDefinition() == typeof(RechazoTemporalContratoBehavior<>))
            .ToList();

        restauracion.Should().BeGreaterThanOrEqualTo(0);
        traductores.Select(x => x.d.ServiceType).Should().BeEquivalentTo(new[]
        {
            typeof(IPipelineBehavior<AnularParticipacionContratoAccesoCommand, Result>),
            typeof(IPipelineBehavior<RetirarParticipacionContratoAccesoCommand, Result>),
            typeof(IPipelineBehavior<QuitarActividadContratoCommand, Result>),
        });
        // MediatR envuelve en el orden de registro: el primero es el más externo. Así el Result fallido del traductor llega a la
        // restauración, que descarta los cambios del intento antes de que otro guardado del circuito pueda persistirlos.
        traductores.Should().OnlyContain(x => x.i > restauracion);
    }

    private static Task<Result> EjecutarDinamico(ICommand comando, Exception fallo) => comando switch
    {
        AnularParticipacionContratoAccesoCommand c => Ejecutar(c, fallo),
        RetirarParticipacionContratoAccesoCommand c => Ejecutar(c, fallo),
        QuitarActividadContratoCommand c => Ejecutar(c, fallo),
        _ => throw new ArgumentOutOfRangeException(nameof(comando)),
    };
}
