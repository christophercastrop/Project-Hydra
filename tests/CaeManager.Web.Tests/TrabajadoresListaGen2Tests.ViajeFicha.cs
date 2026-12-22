using Bunit;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>Las marcas de «de la fila a la ficha» (DDL-084) en el listado; el movimiento lo prueba ViajeFichaModuloE2ETests.</summary>
public partial class TrabajadoresListaGen2Tests
{
    [Theory]
    [InlineData(EstadoDocumento.Vencido)]
    [InlineData(EstadoDocumento.Vigente)]
    public void Cada_fila_marca_lo_que_viaja_a_la_ficha_y_su_boton_360_sigue_siendo_un_enlace_real(EstadoDocumento estado)
    {
        var trabajador = Trabajador("Javier", "Salas Moreno", estado: estado);
        var cut = Renderizar(new MediatorFalso { Almacen = { trabajador } });

        var fila = cut.FindAll("[data-viaje=\"fila\"]").Should().ContainSingle().Subject;
        fila.QuerySelectorAll("[data-viaja=\"nombre\"]").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Javier Salas Moreno");
        fila.QuerySelectorAll("[data-viaja=\"estado\"]").Should().ContainSingle("viaja la pastilla, no el motivo");
        var enlace = fila.QuerySelectorAll("a.boton-360-pagina").Should().ContainSingle().Subject;
        enlace.GetAttribute("href").Should().StartWith("/trabajadores/").And.NotContain("?", "el viaje no deja nada en la URL");
        enlace.HasAttribute("target").Should().BeFalse();
    }
}