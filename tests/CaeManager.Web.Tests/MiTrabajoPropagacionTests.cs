using Bunit;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Bandeja.Queries.ObtenerMiTrabajoAgregado;
using CaeManager.Web.Features.Bandeja;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public partial class MiTrabajoGen2Tests
{
    [Fact]
    public async Task PropagacionesConservaDestinosDelMismoDocumentoSinEnviarNiCompletar()
    {
        var documento = Guid.NewGuid();
        var pendientes = new[] { "Norte", "Sur" }.Select(centro =>
            Item(centro, TipoItemBandeja.PlataformaPendiente, "RNT", "Empresa destinataria", documentoId: documento,
                proveedor: "Nalanda") with
            {
                CentroNombre = centro,
                AcreditacionId = Guid.NewGuid(),
                EsPropagacionPendiente = true
            }).ToArray();
        var datos = new MiTrabajoAgregadoDto([Tenant(TenantRefri, "Refrielectric", false, pendientes)]);
        var cut = await RenderizarAsync(() => datos);

        cut.Find(".propagaciones h2").TextContent.Should().Contain("Propagaciones pendientes · 2");
        foreach (var pendiente in pendientes)
        {
            var fila = cut.FindAll(".propagaciones-fila").Single(e => e.TextContent.Contains(pendiente.CentroNombre!));
            fila.TextContent.Should().Contain("Refrielectric").And.Contain("Nalanda");
            // Dos puertas cross-Tenant por fila, la misma que revalida el endpoint: el título (enlace al documento) y «Gestionar».
            var formularios = fila.QuerySelectorAll("form").ToList();
            formularios.Should().HaveCount(2);
            var titulo = formularios[0];
            titulo.QuerySelector("button.enlace-documento")!.TextContent.Should().Contain("RNT");
            titulo.QuerySelector("input[name=returnUrl]")!.GetAttribute("value").Should().StartWith($"/documentos?documentoId={documento}");
            var gestionar = formularios[1];
            gestionar.QuerySelector("button")!.TextContent.Trim().Should().Be("Gestionar");
            foreach (var formulario in formularios)
            {
                formulario.GetAttribute("action").Should().Be("/cuenta/cliente-activo");
                formulario.QuerySelector("input[name=tenantId]")!.GetAttribute("value").Should().Be(TenantRefri.ToString());
                formulario.QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value").Should().Be("token-de-prueba");
            }
            // «Gestionar» lleva a la pestaña Plataforma del Tenant propietario, sobre la fila de esa acreditación, donde está «Marcar subido»:
            // no hay «Hecho» ni «Deshacer» en Mi trabajo ni contrato nuevo entre Tenants (decisión del piloto).
            gestionar.QuerySelector("input[name=returnUrl]")!.GetAttribute("value").Should()
                .StartWith($"/documentos?pestana=plataforma&acreditacionId={pendiente.AcreditacionId}");
        }
        cut.Find(".propagaciones").OuterHtml.Should().NotContain("mailto:");
        cut.Render();
        cut.FindAll(".propagaciones-fila").Should().HaveCount(2, "renderizar no completa ni envía una propagación");
    }

    private static ItemBandejaDto[] Pendientes(int cantidad, Guid documento) => Enumerable.Range(1, cantidad).Select(i =>
        Item($"p{i}", TipoItemBandeja.PlataformaPendiente, $"RNT {i}", "Empresa destinataria", documentoId: documento, proveedor: "Nalanda") with
        {
            CentroNombre = $"Centro {i}",
            AcreditacionId = Guid.NewGuid(),
            EsPropagacionPendiente = true
        }).ToArray();

    /// <summary>Maqueta: el panel enseña 3 filas. El resto sigue a un clic en el mismo panel: ninguna fila se pierde y el total no se recorta.</summary>
    [Fact]
    public async Task PropagacionesMuestraTresFilasYElRestoQuedaTrasVerTodasSinPerderNinguna()
    {
        var datos = new MiTrabajoAgregadoDto([Tenant(TenantRefri, "Refrielectric", false, Pendientes(5, Guid.NewGuid()))]);
        var todas = new MiTrabajoVista(datos).Propagaciones(new()).Select(f => f.Item.CentroNombre!).ToList();
        todas.Should().HaveCount(5);
        var cut = await RenderizarAsync(() => datos);

        cut.Find(".propagaciones h2").TextContent.Should().Contain("Propagaciones pendientes · 5", "el total cuenta todas las filas");
        string[] Centros() => cut.FindAll(".propagaciones-fila").Select(f => todas.Single(c => f.TextContent.Contains(c))).ToArray();
        cut.FindAll(".propagaciones-fila").Should().HaveCount(3);
        Centros().Should().Equal(todas.Take(3), "las tres primeras, en el orden de la cola");
        var verTodas = cut.Find(".propagaciones-ver-todas");
        verTodas.TextContent.Trim().Should().Be("Ver todas (5)");
        verTodas.GetAttribute("aria-expanded").Should().Be("false");

        await verTodas.ClickAsync();

        cut.FindAll(".propagaciones-fila").Should().HaveCount(5);
        Centros().Should().Equal(todas, "no se pierde ninguna fila");
        cut.FindAll(".propagaciones-fila button:not(.enlace-documento)").Should().OnlyContain(b => b.TextContent.Trim() == "Gestionar");
        cut.Find(".propagaciones-ver-todas").TextContent.Trim().Should().Be("Ver menos");
        cut.Find(".propagaciones-ver-todas").GetAttribute("aria-expanded").Should().Be("true");

        await cut.Find(".propagaciones-ver-todas").ClickAsync();

        cut.FindAll(".propagaciones-fila").Should().HaveCount(3);
        cut.Find(".propagaciones-ver-todas").TextContent.Trim().Should().Be("Ver todas (5)");
    }

    [Fact]
    public async Task PropagacionesConTresFilasOMenosNoDibujaVerTodas()
    {
        var datos = new MiTrabajoAgregadoDto([Tenant(TenantRefri, "Refrielectric", false, Pendientes(3, Guid.NewGuid()))]);
        var cut = await RenderizarAsync(() => datos);

        cut.FindAll(".propagaciones-fila").Should().HaveCount(3);
        cut.FindAll(".propagaciones-ver-todas").Should().BeEmpty();
    }

    [Fact]
    public async Task PropagacionesExcluyeOrigenYEstadosQueNoSonPendientes()
    {
        var pendiente = Item("p", TipoItemBandeja.PlataformaPendiente, "RNT", documentoId: Guid.NewGuid())
            with
        { EsPropagacionPendiente = true };
        var datos = new MiTrabajoAgregadoDto([
            Tenant(TenantOrigen, "Origen", true, [pendiente]),
            Tenant(TenantRefri, "Refrielectric", false,
                [pendiente with { Tipo = TipoItemBandeja.PlataformaRechazada, EsPropagacionPendiente = false }],
                seguimiento: [pendiente with { Tipo = TipoItemBandeja.EnPlataformaSeguimiento, EsPropagacionPendiente = false }])
        ]);
        new MiTrabajoVista(datos).Propagaciones(new()).Should().BeEmpty();
        var cut = await RenderizarAsync(() => datos);
        cut.Find(".propagaciones-vacio").TextContent.Should().Be("Todo actualizado en los Centros y plataformas.");
    }

    [Fact]
    public void PropagacionesVaciaConConsultaFallidaNoAfirmaQueTodoEsteActualizado()
    {
        var datos = new MiTrabajoAgregadoDto([], [new TenantNoConsultadoDto(TenantRefri, "Refrielectric", false)]);
        var cut = RenderizarPlegado(() => datos);
        cut.Find(".propagaciones-vacio").TextContent.Should().Contain("La consulta está incompleta.");
    }

    [Fact]
    public async Task PropagacionesFiltradasNoAfirmaQueTodoEsteActualizado()
    {
        var cut = await RenderizarAsync(url: "/mi-trabajo?q=inexistente");
        cut.Find(".propagaciones-vacio").TextContent.Should().Be("No hay propagaciones con estos filtros.");
    }

    [Fact]
    public void PropagacionesSinCarteraNoAfirmaQueTodoEsteActualizado()
    {
        var cut = RenderizarPlegado(() => new MiTrabajoAgregadoDto([]));
        cut.Find(".propagaciones-vacio").TextContent.Should().NotContain("Todo actualizado");
    }
}
