using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.PendientesValidacion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class SimulacionPlazosValidacionInboundTests
{
    private static readonly DateTime Corte = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
    private static DocumentoPendienteInboundDto Fila(int horas) => new(Guid.NewGuid(), Guid.NewGuid(), "Seguro", Guid.NewGuid(),
        null, null, null, null, null, "Norte", new DateOnly(2026, 12, 1), null, EstadoVigenciaDocumento.SinConfirmar,
        false, false, Corte.AddHours(-horas));

    private static SimulacionPlazosValidacionInbound Regla(DocumentoPendienteInboundDto fila) =>
        new(InicioPlazoValidacionInbound.SubidaOriginal, TimeSpan.FromHours(6), TimeSpan.FromHours(1),
            [new(fila.ContratoAccesoId, fila.DocumentoOrigenId, fila.SubidoUtc)]);

    [Fact]
    public async Task Urgencia_por_par_y_version_antes_del_limite_ordinario_sin_extenderla_a_otro_contrato()
    {
        var urgente = Fila(1) with { SubidoPorQuienValida = true };
        var otro = urgente with { ContratoAccesoId = Guid.NewGuid() };
        var reemplazo = urgente with { SubidoUtc = Corte };
        var vencida = Fila(7);
        var plan = await PlanificadorValidacionInbound.PrepararAsync(Regla(urgente), Corte, null, [], default);
        var orden = plan.Ordenar([otro, reemplazo, vencida, urgente]);
        orden.Select(f => f.PreviaPlazo!.Urgente).Should().Equal(true, false, false, false);
        orden.Select(f => f.PreviaPlazo!.PlazoAgotado).Should().Equal(true, true, false, false);
        orden[0].PreviaPlazo!.LimiteUtc.Should().Be(Corte);
        orden[0].PreviaPlazo!.RequiereOtroGestorCae.Should().BeTrue();
        orden[1].DocumentoOrigenId.Should().Be(vencida.DocumentoOrigenId);
        urgente.PreviaPlazo.Should().BeNull();
    }

    [Fact]
    public async Task La_indexacion_no_se_infiere_de_la_subida_y_exige_coincidencia_exacta()
    {
        var fila = Fila(24);
        var regla = Regla(fila) with { Desde = InicioPlazoValidacionInbound.Indexacion };
        var indice = new Indice();
        var entrada = PendienteValidacionInbound.Indexar(new(fila.ContratoAccesoId, fila.DocumentoOrigenId),
            null, fila.TipoDocumentoId, Corte.AddMinutes(-10), fila.SubidoUtc);
        indice.Filas.Add(entrada);
        async Task<PreviaPlazoValidacionInbound> Medir(DocumentoPendienteInboundDto f) =>
            (await PlanificadorValidacionInbound.PrepararAsync(regla, Corte, indice, [fila.ContratoAccesoId], default))
                .Ordenar([f]).Single().PreviaPlazo!;
        (await Medir(fila)).LimiteUtc.Should().Be(Corte.AddMinutes(50));
        (await Medir(fila with { TrabajadorId = Guid.NewGuid() })).PlazoAgotado.Should().BeNull();
        (await Medir(fila with { TipoDocumentoId = Guid.NewGuid() })).InicioUtc.Should().BeNull();
        (await Medir(fila with { SubidoUtc = Corte.AddHours(-23) })).LimiteUtc.Should().BeNull();
        indice.Filas.Add(entrada);
        (await Medir(fila)).PlazoAgotado.Should().BeNull();
        entrada.Retirar(Corte);
        (await Medir(fila)).InicioUtc.Should().BeNull();
    }

    [Fact]
    public async Task Plazos_invalidos_y_fechas_no_medibles_no_crean_incumplimientos()
    {
        var fila = Fila(1);
        var regla = Regla(fila);
        foreach (var invalida in new[] { regla with { Urgente = TimeSpan.Zero }, regla with { Urgente = regla.Ordinario },
            regla with { Desde = default } })
            Assert.Throws<ArgumentException>(() => invalida.Comprobar());
        var plan = await PlanificadorValidacionInbound.PrepararAsync(regla with { Ordinario = TimeSpan.MaxValue }, Corte, null, [], default);
        plan.Ordenar([Fila(-1), Fila(12), Fila(1) with { SubidoUtc = default }])
            .Should().OnlyContain(f => f.PreviaPlazo!.PlazoAgotado == null);
    }

    private sealed class Indice : IPendientesValidacionInboundQueryContext
    {
        public List<PendienteValidacionInbound> Filas { get; } = [];
        public IQueryable<PendienteValidacionInbound> PendientesValidacionInbound =>
            new TestAsyncQueryable<PendienteValidacionInbound>(Filas.AsQueryable());
    }
}
