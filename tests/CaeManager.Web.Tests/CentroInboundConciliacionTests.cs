using Bunit;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.CentroInbound.Pages;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests;

public partial class CentroInboundPantallasTests
{
    [Fact]
    public async Task Conciliacion_del_Centro_distingue_dos_dias_y_un_fallo_sin_descargar()
    {
        Preparar(contratos: Contrato());
        var dia = new DateOnly(2026, 12, 24);
        var entrada = new DateTime(2026, 12, 23, 23, 10, 0, DateTimeKind.Utc);
        var llamadas = new List<Guid>();
        _mediador.Conciliar = id =>
        {
            llamadas.Add(id);
            return Task.FromResult<ConciliacionAccesoDto?>(llamadas.Count switch
            {
                1 => new(dia, [new("Ya salió", Guid.NewGuid(), entrada)], 1,
                    [new("Sigue dentro", Guid.NewGuid(), entrada, VeredictoRegistroAcceso.Autorizado,
                        EstadoVinculoEntrada.ContratoSuspendido, true, false)]),
                2 => new(dia.AddDays(1), [], 0, []),
                3 => null,
                _ => throw new InvalidOperationException("detalle privado"),
            });
        };
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        const string accion = "[data-accion=conciliar-accesos]";
        string Anuncio() => cut.Find("[data-pieza=conciliacion] [role=status][aria-atomic=true]").TextContent.Trim();
        Anuncio().Should().BeEmpty();
        string Resultado() => cut.Find("[data-pieza=conciliacion]").TextContent;
        await cut.Find(accion).ClickAsync(new());
        Anuncio().Should().Contain("24/12/2026").And.Contain("Entradas sin autorización del día: 1. Estancias con incidencias: 1.")
            .And.NotContain("Ya salió").And.NotContain("Sigue dentro");
        Resultado().Should().Contain("Ya salió").And.Contain("24/12/2026 00:10").And.Contain("Sigue dentro").And.Contain("Contrato suspendido");
        await cut.Find(accion).ClickAsync(new());
        Anuncio().Should().Contain("25/12/2026").And.Contain(cut.Find("[data-pieza=sin-discrepancias]").TextContent);
        Resultado().Should().Contain("25/12/2026").And.NotContain("Sigue dentro");
        cut.FindAll("[data-pieza=sin-discrepancias]").Should().ContainSingle();
        llamadas.Should().Equal(CentroId, CentroId);
        for (var i = 0; i < 2; i++)
        {
            await cut.Find(accion).ClickAsync(new());
            cut.FindAll("[data-pieza=conciliacion] [role=alert]").Should().ContainSingle();
            cut.FindAll("[data-pieza=sin-discrepancias]").Should().BeEmpty();
            Anuncio().Should().BeEmpty();
            Resultado().Should().NotContain("detalle privado");
        }
        _mediador.PeticionesEvacuacion.Should().BeEmpty();
    }

    [Fact]
    public async Task Conciliacion_tardia_no_aparece_en_otro_Centro()
    {
        Preparar(contratos: Contrato());
        var otro = Guid.NewGuid();
        _mediador.OtroCentro = otro;
        var espera = new TaskCompletionSource<ConciliacionAccesoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var iniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Conciliar = _ =>
        {
            iniciada.SetResult();
            return espera.Task;
        };
        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));
        var consulta = cut.Find("[data-accion=conciliar-accesos]").ClickAsync(new());
        await iniciada.Task.WaitAsync(Plazo);
        cut.Render(p => p.Add(c => c.CentroId, otro));
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Almacén Sur"), Plazo);
        espera.SetResult(new(new(2026, 12, 24), [new("Centro anterior", Guid.NewGuid(), DateTime.UnixEpoch)], 0, []));
        await consulta;
        cut.Markup.Should().NotContain("Centro anterior");
    }
}
