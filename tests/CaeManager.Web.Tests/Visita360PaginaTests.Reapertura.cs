using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Visitas.Commands.QuitarMarcaDocumentacionGestionada;
using CaeManager.Application.Visitas.Commands.ReabrirExpedienteVisita;
using CaeManager.Application.Visitas.Queries.ObtenerDetalleVisita;
using CaeManager.Domain.Common;
using CaeManager.Domain.Visitas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Visitas.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public partial class Visita360PaginaTests
{
    private const string AccionReabrir = "Reabrir expediente";

    private static DetalleVisitaDto Sellada() => Detalle(porCorreo: false, tramo: TramoAntelacion.Urgente) with
    {
        FechaInicio = Hoy.AddDays(2),
        FechaFin = Hoy.AddDays(2),
        FechaHoraExpedienteCompletoUtc = DateTime.UtcNow,
        PuedeReabrirExpediente = true
    };

    private static async Task AbrirReaperturaAsync(IRenderedComponent<VisitaDetalle> cut, string accion = AccionReabrir)
    {
        await cut.Find("[data-pieza=cabecera-identidad] .menu-acciones-disparador").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").Single(i => i.TextContent.Trim() == accion).ClickAsync(new MouseEventArgs());
    }

    private static IElement ConfirmarReapertura(IRenderedComponent<VisitaDetalle> cut, string accion = AccionReabrir) =>
        cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == accion);

    private static Task EscribirMotivoAsync(IRenderedComponent<VisitaDetalle> cut, string motivo) =>
        cut.Find("[role=dialog] textarea").InputAsync(new ChangeEventArgs { Value = motivo });

    [Fact]
    public async Task Reapertura_no_se_ofrece_solo_por_ver_el_sello_y_tener_escritura()
    {
        var (cut, _) = Montar(Sellada() with { PuedeReabrirExpediente = false });

        await cut.Find("[data-pieza=cabecera-identidad] .menu-acciones-disparador").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=menuitem]").Should().NotBeEmpty();
        Botones(cut).Should().NotContain(AccionReabrir);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reapertura_exige_motivo_envia_la_version_vista_y_relee_el_sello(bool resellar)
    {
        var detalle = Sellada();
        var (cut, mediador) = Montar(detalle);
        mediador.Resellar = resellar;
        await AbrirReaperturaAsync(cut);
        ConfirmarReapertura(cut).HasAttribute("disabled").Should().BeTrue();
        await EscribirMotivoAsync(cut, "  ");
        ConfirmarReapertura(cut).HasAttribute("disabled").Should().BeTrue();
        await EscribirMotivoAsync(cut, new string('x', Visita.LongitudMaximaMotivo + 1));
        ConfirmarReapertura(cut).HasAttribute("disabled").Should().BeTrue();
        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Should().BeEmpty();

        await EscribirMotivoAsync(cut, "Revisión del certificado");
        await ConfirmarReapertura(cut).ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Should().ContainSingle().Which
            .Should().Be(new ReabrirExpedienteVisitaCommand(detalle.Id, detalle.Version, "Revisión del certificado"));
        mediador.Enviadas.OfType<ObtenerDetalleVisitaQuery>().Should().HaveCount(2);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        await cut.Find("[data-pieza=cabecera-identidad] .menu-acciones-disparador").ClickAsync(new MouseEventArgs());
        Botones(cut).Contains(AccionReabrir).Should().Be(resellar);
    }

    [Theory]
    [InlineData("Marcar como notificada", false)]
    [InlineData("Marcar documentación gestionada", false)]
    [InlineData("Quitar la marca de gestionada", true)]
    public async Task Reapertura_espera_a_la_recarga_de_la_marca_antes_de_admitir_el_motivo(string accion, bool gestionada)
    {
        var detalle = Sellada() with { DocumentacionGestionadaEnUtc = gestionada ? DateTime.UtcNow : null };
        var (cut, mediador) = Montar(detalle);
        var marca = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.MarcaPendiente = marca;
        await cut.Find("[data-pieza=cabecera-identidad] .menu-acciones-disparador").ClickAsync(new MouseEventArgs());
        Botones(cut).Should().Contain(AccionReabrir);
        var guardado = cut.FindAll("[role=menuitem]").Single(i => i.TextContent.Trim() == accion).ClickAsync(new MouseEventArgs());
        var nueva = Guid.NewGuid();
        try
        {
            cut.WaitForAssertion(() =>
            {
                Botones(cut).Should().Contain(accion);
                Botones(cut).Should().NotContain(AccionReabrir);
            });
        }
        finally
        {
            mediador.Detalles[detalle.Id] = detalle with { Version = nueva };
            marca.SetResult(Result.Exito());
            await guardado;
        }

        await AbrirReaperturaAsync(cut);
        await EscribirMotivoAsync(cut, "Revisión tras actualizar la marca");
        await ConfirmarReapertura(cut).ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Should().ContainSingle().Which.VersionEsperada.Should().Be(nueva);
    }

    [Fact]
    public async Task Reapertura_deshacer_desde_el_aviso_no_borra_el_motivo_que_se_esta_escribiendo()
    {
        var (cut, mediador) = Montar(Sellada());
        await cut.Find("[data-pieza=cabecera-identidad] .menu-acciones-disparador").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").Single(i => i.TextContent.Trim() == "Marcar documentación gestionada").ClickAsync(new MouseEventArgs());
        var avisos = Services.GetRequiredService<ToastService>();
        var deshacer = avisos.Mensajes.Single(m => m.OnAccion is not null);
        await AbrirReaperturaAsync(cut);
        await EscribirMotivoAsync(cut, "Certificado nuevo");

        await cut.InvokeAsync(() => avisos.EjecutarAccionAsync(deshacer.Id));

        mediador.Enviadas.OfType<QuitarMarcaDocumentacionGestionadaCommand>().Should().BeEmpty();
        avisos.Mensajes.Should().Contain(m => m.Tono == TonoToast.Error && m.Mensaje.Contains("La marca sigue puesta"));
        await ConfirmarReapertura(cut).ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Should().ContainSingle().Which.Motivo.Should().Be("Certificado nuevo");
    }

    [Theory]
    [InlineData(true, "No s'ha pogut tornar a avaluar")]
    [InlineData(false, "La visita ha canviat")]
    public async Task Reapertura_explica_el_fallo_en_catalan(bool fallaReevaluacion, string aviso)
    {
        using var idioma = new CulturaTemporal("ca-ES");
        var detalle = Sellada();
        var (cut, mediador) = Montar(detalle);
        mediador.FallarReevaluacion = fallaReevaluacion;
        if (!fallaReevaluacion)
            mediador.Detalles[detalle.Id] = detalle with { Version = Guid.NewGuid() };

        const string accion = "Reobrir l'expedient";
        await AbrirReaperturaAsync(cut, accion);
        await EscribirMotivoAsync(cut, "Certificat corregit");
        await ConfirmarReapertura(cut, accion).ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ToastService>().Mensajes.Should().Contain(m => m.Tono == TonoToast.Error && m.Mensaje.Contains(aviso));
    }

    [Fact]
    public async Task Reapertura_con_conflicto_recarga_sin_reenviar_el_motivo()
    {
        var detalle = Sellada();
        var (cut, mediador) = Montar(detalle);
        await AbrirReaperturaAsync(cut);
        await EscribirMotivoAsync(cut, "Primer motivo");
        var nueva = Guid.NewGuid();
        mediador.Detalles[detalle.Id] = detalle with { Version = nueva };
        await ConfirmarReapertura(cut).ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Should().ContainSingle().Which.VersionEsperada.Should().Be(detalle.Version);
        await AbrirReaperturaAsync(cut);
        ConfirmarReapertura(cut).HasAttribute("disabled").Should().BeTrue();
        await EscribirMotivoAsync(cut, "Tras revisar los cambios");
        await ConfirmarReapertura(cut).ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Last().VersionEsperada.Should().Be(nueva);
    }

    [Fact]
    public async Task Reapertura_al_cambiar_de_Visita_no_arrastra_el_motivo_a_otro_expediente()
    {
        var (cut, mediador) = Montar(Sellada());
        await AbrirReaperturaAsync(cut);
        await EscribirMotivoAsync(cut, "Motivo de la primera visita");
        var otra = Sellada() with { Id = Guid.NewGuid(), CentroNombre = "Planta Norte" };
        mediador.Detalles[otra.Id] = otra;

        cut.Render(p => p.Add(x => x.VisitaId, otra.Id));

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        await AbrirReaperturaAsync(cut);
        ConfirmarReapertura(cut).HasAttribute("disabled").Should().BeTrue();
        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Reapertura_sin_reevaluacion_conserva_el_motivo_para_reintentar()
    {
        var (cut, mediador) = Montar(Sellada());
        mediador.FallarReevaluacion = true;
        await AbrirReaperturaAsync(cut);
        await EscribirMotivoAsync(cut, "Certificado corregido");
        await ConfirmarReapertura(cut).ClickAsync(new MouseEventArgs());

        mediador.FallarReevaluacion = false;
        await ConfirmarReapertura(cut).ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<ReabrirExpedienteVisitaCommand>().Select(c => c.Motivo)
            .Should().Equal("Certificado corregido", "Certificado corregido");
    }
}
