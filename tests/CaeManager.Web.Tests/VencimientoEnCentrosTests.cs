using System.Globalization;
using Bunit;
using CaeManager.Application.Documentos;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>Lo que acompaña a una fecha que adelanta un Centro de Trabajo: en cuáles vence y la fecha propia del documento.</summary>
public class VencimientoEnCentrosTests : BunitContext
{
    private static readonly DateOnly Enero = new(2027, 1, 15);
    private static readonly DateOnly Junio = new(2027, 6, 30);

    private static CentroConPlazo Centro(string nombre, DateOnly fecha) => new(Guid.NewGuid(), nombre, fecha, Guid.NewGuid());

    private string[] Lineas(VencimientoAdelantado? adelanto, bool detallado = false) =>
        [.. Render<VencimientoEnCentros>(p => p.Add(c => c.Adelanto, adelanto).Add(c => c.Detallado, detallado))
            .FindAll(".vencimiento-centros-linea").Select(e => e.TextContent)];

    [Fact]
    public void Si_manda_la_fecha_del_documento_no_pinta_nada() =>
        Render<VencimientoEnCentros>().Markup.Trim().Should().BeEmpty();

    [Theory]
    [InlineData(1, "en Planta Norte")]
    [InlineData(2, "en Planta Norte y 1 Centro más")]
    [InlineData(3, "en Planta Norte y 2 Centros más")]
    public void Nombra_el_primer_Centro_y_cuenta_los_demas(int cuantos, string esperado)
    {
        var centros = new[] { Centro("Planta Norte", Enero), Centro("Planta Oeste", Enero), Centro("Planta Sur", Enero.AddDays(9)) };

        Lineas(new(Junio, centros[..cuantos])).Should().Equal(esperado, "Vencimiento del documento: 30/06/2027");
    }

    [Fact]
    public void Sin_fecha_propia_lo_dice() =>
        Lineas(new(null, [Centro("Planta Norte", Enero)]))
            .Should().Equal("en Planta Norte", "Vencimiento del documento sin confirmar");

    [Fact]
    public void El_detalle_lista_cada_Centro_con_su_fecha_si_no_es_la_misma()
    {
        Lineas(new(Junio, [Centro("Planta Norte", Enero), Centro("Planta Sur", Enero.AddDays(9))]), detallado: true)
            .Should().Equal("en 2 Centros:", "Planta Norte · 15/01/2027", "Planta Sur · 24/01/2027", "Vencimiento del documento: 30/06/2027");
        Lineas(new(Junio, [Centro("Planta Norte", Enero), Centro("Planta Sur", Enero)]), detallado: true)
            .Should().Equal("en 2 Centros:", "Planta Norte", "Planta Sur", "Vencimiento del documento: 30/06/2027");
        Lineas(new(Junio, [Centro("Planta Norte", Enero)]), detallado: true)
            .Should().Equal("en Planta Norte", "Vencimiento del documento: 30/06/2027");
    }

    [Fact]
    public void En_catalan()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");

            Lineas(new(null, [Centro("Planta Norte", Enero), Centro("Planta Oeste", Enero), Centro("Planta Sur", Enero)]))
                .Should().Equal("a Planta Norte i 2 Centres més", "Venciment del document sense confirmar");
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }
}
