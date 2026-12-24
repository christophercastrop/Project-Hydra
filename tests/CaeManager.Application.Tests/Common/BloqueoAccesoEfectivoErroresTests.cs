using System.Globalization;
using CaeManager.Application.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Common;

/// <summary>Los dos avisos llegan tal cual a la pantalla: salen en el idioma de la persona y con el mismo código en los dos.</summary>
public class BloqueoAccesoEfectivoErroresTests
{
    [Theory]
    [InlineData("es-ES", "Alguien está cambiando ahora mismo los permisos que te dan acceso", "Tu equipo acaba de cambiar")]
    [InlineData("ca-ES", "Algú està canviant ara mateix els permisos que et donen accés", "El teu equip acaba de canviar")]
    public void El_mensaje_sale_en_el_idioma_de_la_persona(string cultura, string espera, string equipo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);

            BloqueoAccesoEfectivoErrores.EsperaAgotada.Mensaje.Should().StartWith(espera);
            BloqueoAccesoEfectivoErrores.EsperaAgotada.Codigo.Should().Be("Acceso.CambioEnCurso");
            BloqueoAccesoEfectivoErrores.CambioDeEquipo.Mensaje.Should().StartWith(equipo);
            BloqueoAccesoEfectivoErrores.CambioDeEquipo.Codigo.Should().Be("Acceso.CambioDeEquipo");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }
}
