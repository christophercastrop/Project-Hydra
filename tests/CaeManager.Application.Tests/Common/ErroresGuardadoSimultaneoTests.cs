using System.Globalization;
using CaeManager.Application.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Common;

/// <summary>El aviso llega tal cual a la pantalla, y la importación va solo como ejemplo: no se sabe qué operación se espera.</summary>
public class ErroresGuardadoSimultaneoTests
{
    [Theory]
    [InlineData("es-ES", "Otro cambio de tu organización se está guardando todavía, por ejemplo una importación, y el tuyo no se ha guardado.")]
    [InlineData("ca-ES", "Encara s'està desant un altre canvi de la teva organització, per exemple una importació, i el teu no s'ha desat.")]
    public void El_mensaje_sale_en_el_idioma_de_la_persona(string cultura, string mensaje)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);

            ErroresGuardadoSimultaneo.OtroGuardadoEnCurso.Mensaje.Should().StartWith(mensaje);
            ErroresGuardadoSimultaneo.OtroGuardadoEnCurso.Codigo.Should().Be("Guardado.OtroEnCurso");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }
}
