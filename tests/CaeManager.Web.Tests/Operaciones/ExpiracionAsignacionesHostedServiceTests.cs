using CaeManager.Application.Operaciones.ApoyoCartera;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Operaciones;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests.Operaciones;

/// <summary>
/// El cierre de asignaciones vencidas se comprueba al empezar cada día de Madrid, que es cuando acaba un apoyo de cartera
/// (<see cref="VigenciaDeApoyo"/>), y como mucho cada hora.
/// </summary>
public class ExpiracionAsignacionesHostedServiceTests
{
    private static DateTimeOffset Utc(int anio, int mes, int dia, int hora, int minuto, int segundo = 0) =>
        new(anio, mes, dia, hora, minuto, segundo, TimeSpan.Zero);

    public static TheoryData<DateTimeOffset> CercaDeMedianoche => new()
    {
        Utc(2026, 7, 14, 21, 10),   // verano: medianoche a las 22:00 UTC
        Utc(2026, 12, 14, 22, 58),  // invierno: a las 23:00 UTC
        Utc(2026, 10, 25, 22, 58),  // el día de 25 horas
        Utc(2026, 3, 29, 21, 58),   // el día de 23 horas
    };

    [Theory]
    [MemberData(nameof(CercaDeMedianoche))]
    public void El_ciclo_siguiente_cae_en_cuanto_acaba_un_apoyo_cuyo_ultimo_dia_es_hoy(DateTimeOffset ahora)
    {
        var finDelApoyo = new DateTimeOffset(VigenciaDeApoyo.HastaElFinalDe(DiaDeNegocio.De(ahora)), TimeSpan.Zero);

        var ciclo = ahora + ExpiracionAsignacionesHostedService.EsperaHastaLaSiguienteComprobacion(ahora);

        ciclo.Should().Be(finDelApoyo + ExpiracionAsignacionesHostedService.MargenTrasMedianoche);
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(22, 0)]   // la propia medianoche de Madrid: la siguiente queda a un día
    public void Lejos_de_medianoche_se_comprueba_cada_hora(int hora, int minuto) =>
        ExpiracionAsignacionesHostedService.EsperaHastaLaSiguienteComprobacion(Utc(2026, 7, 14, hora, minuto))
            .Should().Be(TimeSpan.FromHours(1));

    [Fact]
    public async Task Un_ciclo_que_cruza_la_medianoche_se_repite_sin_esperar()
    {
        var reloj = new RelojManual(Utc(2026, 12, 14, 22, 59, 59));
        var repetido = new TaskCompletionSource();
        var ciclos = 0;
        using var servicio = new ExpiracionAsignacionesHostedService(
            null!, new LiderDePrueba(() =>
            {
                ciclos++;
                if (ciclos == 1) reloj.Ahora = Utc(2026, 12, 14, 23, 0, 2);
                else repetido.TrySetResult();
            }), NullLogger<ExpiracionAsignacionesHostedService>.Instance, reloj);

        await servicio.StartAsync(CancellationToken.None);
        await repetido.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await servicio.StopAsync(CancellationToken.None);

        ciclos.Should().Be(2, "el segundo ciclo ya es del día nuevo y el siguiente espera");
    }

    private sealed class RelojManual(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class LiderDePrueba(Action alEjecutar) : IEleccionLiderService
    {
        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            alEjecutar();
            return Task.FromResult(true);
        }
    }
}
