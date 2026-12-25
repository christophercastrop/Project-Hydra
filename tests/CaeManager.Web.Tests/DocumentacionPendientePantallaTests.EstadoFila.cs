using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Reclamacion.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El detalle desplegado dice cada estado con el rótulo corto de <see cref="EstadoFila"/> y, debajo, lo que el rótulo no
/// dice (la fecha). De un tipo que revela salud no se dice más que antes (art. 9 RGPD).
/// </summary>
public sealed partial class DocumentacionPendientePantallaTests
{
    private async Task<IRenderedComponent<DocumentacionPendiente>> Desplegada()
    {
        var cut = Cargada();
        await cut.Find("tbody[data-empresa] button").ClickAsync(new MouseEventArgs());
        return cut;
    }

    private static void DebeDecir(
        IRenderedComponent<DocumentacionPendiente> cut, TonoBadge tono, string texto, string? motivo)
    {
        var estado = cut.FindComponents<EstadoFila>().Should().ContainSingle().Subject;
        estado.Instance.Tono.Should().Be(tono);
        estado.Instance.Correcto.Should().BeFalse();
        estado.Instance.Texto.Should().Be(texto);
        estado.Instance.Motivo.Should().Be(motivo);
        var motivos = cut.FindAll("tr[data-detalle] li .estado-fila-motivo").Select(m => m.TextContent.Trim());
        motivos.Should().Equal(motivo is null ? [] : new[] { motivo });
    }

    [Theory]
    [InlineData(CausaNoAptitudInbound.Vencido, true, "Vencido", "31/10/2026")]
    [InlineData(CausaNoAptitudInbound.Vencido, false, "Vencido", null)]
    [InlineData(CausaNoAptitudInbound.Rechazado, false, "Rechazado", "Hasta validar una nueva aportación")]
    [InlineData(CausaNoAptitudInbound.PendienteDeSubir, false, "Sin nueva documentación validada", null)]
    [InlineData(CausaNoAptitudInbound.SinDocumentoValidado, false, "Sin documento validado", null)]
    [InlineData(CausaNoAptitudInbound.SinFechaDeVencimiento, false, "Sin fecha de vencimiento", null)]
    public async Task Cada_pendiente_dice_su_rotulo_corto_en_peligro_y_debajo_lo_que_el_rotulo_no_dice(
        CausaNoAptitudInbound causa, bool conFecha, string texto, string? motivo)
    {
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
            [Pendiente("Póliza de responsabilidad civil", PolizaId, causa: causa, vencimiento: conFecha ? new DateOnly(2026, 10, 31) : null)]));

        var cut = await Desplegada();

        DebeDecir(cut, TonoBadge.Peligro, texto, motivo);
    }

    [Fact]
    public async Task Un_pendiente_en_tolerancia_va_en_su_tono_propio_con_su_vencimiento_debajo()
    {
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
            [Pendiente("Póliza de responsabilidad civil", PolizaId, enTolerancia: true, causa: null, vencimiento: new DateOnly(2026, 11, 20))]));

        var cut = await Desplegada();

        DebeDecir(cut, TonoBadge.Tolerancia, "En tolerancia", "Vencido el 20/11/2026");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_pendiente_de_un_tipo_que_revela_salud_no_dice_ni_causa_ni_fecha(bool enTolerancia)
    {
        // Llega sin causa ni vencimiento (art. 9 RGPD), venga o no marcado en tolerancia.
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
        [
            Pendiente("Certificado de aptitud médica", AptitudId, SujetoDelRequisitoInbound.Trabajador, "Luis Ferrer", LuisId,
                enTolerancia: enTolerancia, causa: null, vencimiento: null),
        ]));

        var cut = await Desplegada();

        DebeDecir(cut, TonoBadge.Peligro, "Sin acreditar", null);
    }

    [Theory]
    [InlineData(30, "Vence en 30 días", "30/12/2026")]
    [InlineData(1, "Vence mañana", "01/12/2026")]
    [InlineData(0, "Vence hoy", null)]
    [InlineData(null, "Vence en los próximos 30 días", null)]
    public async Task Cada_proximo_a_vencer_dice_cuando_en_neutro_y_debajo_la_fecha(int? dias, string texto, string? motivo)
    {
        // Sin fecha llega el de un tipo que revela salud: ni rótulo con días ni fecha debajo.
        using var reloj = RelojDePrueba.FijarEn(Ahora);
        Preparar(Empresa(MoncayoId, "Montajes Moncayo S.L.",
            avisos: [Aviso("Póliza de responsabilidad civil", PolizaId, dias is { } d ? Hoy.AddDays(d) : null)]));

        var cut = await Desplegada();

        DebeDecir(cut, TonoBadge.Neutro, texto, motivo);
    }
}
