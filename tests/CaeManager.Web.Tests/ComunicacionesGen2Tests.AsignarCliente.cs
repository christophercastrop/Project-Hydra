using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerMacros;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.Comunicaciones.Components;
using CaeManager.Web.Features.Comunicaciones.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>«Asignar» el Cliente empresarial viaja con la versión de la conversación que se veía al pulsar, no con la de ahora.</summary>
public partial class ComunicacionesGen2Tests
{
    /// <summary>
    /// Un hilo sin Cliente empresarial cuya versión guardada avanza al llamar a <c>Cambiar</c> sin que la pantalla se entere, y que
    /// responde a «Asignar» como el Command real: conflicto si la versión que llega no es la guardada.
    /// </summary>
    private (Escenario Escenario, Func<Guid> Guardada, Action Cambiar) HiloSinClienteEmpresarial()
    {
        var escenario = new Escenario();
        var conversacion = Conversacion("Sin identificar");
        escenario.Conversaciones.Add(conversacion);
        var detalle = DetalleDe(conversacion);
        escenario.Interceptar = p => p switch
        {
            ObtenerConversacionPorIdQuery => Task.FromResult<object?>(detalle),
            AsignarClienteConversacionCommand c => Task.FromResult<object?>(
                c.VersionVista == detalle.Version ? Result.Exito() : Result.Fallo(ConcurrenciaOptimista.Conflicto("esta conversación"))),
            _ => null
        };
        return (escenario, () => detalle.Version, () => detalle = detalle with { Version = Guid.NewGuid() });
    }

    private static AngleSharp.Dom.IElement SelectorDeClienteEmpresarial(IRenderedComponent<Bandeja> cut) =>
        cut.FindAll(".bandeja-centro-acciones select").Single(s => s.TextContent.Contains("Asignar Cliente empresarial…"));

    private static Task ElegirClienteEmpresarialAsync(IRenderedComponent<Bandeja> cut) =>
        SelectorDeClienteEmpresarial(cut).ChangeAsync(new ChangeEventArgs { Value = ClienteEbroId.ToString() });

    private static Task PulsarAsignarAsync(IRenderedComponent<Bandeja> cut) =>
        Boton(cut, ".bandeja-centro-acciones button", "Asignar").ClickAsync(new());

    private static List<Guid> VersionesEnviadas(MediadorControlado mediador) =>
        [.. mediador.Enviados.OfType<AsignarClienteConversacionCommand>().Select(c => c.VersionVista)];

    private static Guid VersionPintada(IRenderedComponent<Bandeja> cut) =>
        cut.FindComponent<CabeceraConversacion>().Instance.Detalle.Version;

    [Fact]
    public async Task Asignar_con_la_pantalla_atrasada_envia_la_version_mostrada_y_tras_el_conflicto_recarga_sin_perder_la_eleccion()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        var mostrada = guardada();
        cambiar();

        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().Equal(mostrada);
        HayToast(this, "Otra persona modificó esta conversación").Should().BeTrue();
        HayToast(this, "Conversación asignada al Cliente.").Should().BeFalse();
        cut.WaitForAssertion(() => VersionPintada(cut).Should().Be(guardada(), "el conflicto recarga el hilo abierto"));
        ValorElegido(cut).Should().Be(ClienteEbroId.ToString(), "recargar no pierde el Cliente empresarial elegido");

        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().Equal(mostrada, guardada());
        HayToast(this, "Conversación asignada al Cliente.").Should().BeTrue();
    }

    [Fact]
    public async Task Asignar_tras_una_recarga_del_detalle_envia_la_version_recargada()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        cambiar();
        await RecibirMensajeAsync(cut, Guid.NewGuid());

        await PulsarAsignarAsync(cut);

        VersionesEnviadas(mediador).Should().Equal(guardada());
    }

    /// <summary>La página ya leyó el detalle nuevo, pero espera otra consulta y no lo ha pintado: decide lo que se ve.</summary>
    [Fact]
    public async Task Asignar_con_una_recarga_leida_y_sin_pintar_envia_la_version_pintada()
    {
        var (escenario, guardada, cambiar) = HiloSinClienteEmpresarial();
        var (cut, mediador) = Renderizar(escenario);
        await SeleccionarFila(cut, "Sin identificar");
        await ElegirClienteEmpresarialAsync(cut);
        var mostrada = guardada();
        cambiar();
        var retenida = Retenida();
        var anterior = escenario.Interceptar;
        escenario.Interceptar = p => p is ObtenerMacrosQuery ? retenida.Task : anterior(p);
        var recarga = RecibirMensajeAsync(cut, Guid.NewGuid());
        cut.WaitForState(() => ((ConversacionDetalleDto)typeof(Bandeja)
            .GetField("_detalle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance)!).Version == guardada());
        VersionPintada(cut).Should().Be(mostrada, "la prueba necesita el hueco entre leer y pintar");

        var asignacion = PulsarAsignarAsync(cut);

        cut.WaitForAssertion(() => VersionesEnviadas(mediador).Should().Equal(mostrada));
        escenario.Interceptar = anterior;
        await cut.InvokeAsync(() => retenida.SetResult(new List<MacroListaDto>()));
        await recarga;
        await asignacion;
    }

    private static string? ValorElegido(IRenderedComponent<Bandeja> cut) =>
        (string?)typeof(Bandeja).GetField("_clienteTriageSeleccionado", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cut.Instance);
}