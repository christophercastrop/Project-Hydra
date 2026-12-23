using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Common;

public class NombreArchivoDefinitivoTests
{
    [Theory]
    [InlineData("informe.pdf", ".pdf")]
    [InlineData("INFORME.PDF", ".pdf")]
    [InlineData("informe", "")]
    [InlineData("informe.", "")]
    [InlineData("informe.pdf.tmp-1", ".pdf")]
    [InlineData("informe.pdf.tmp-1.TMP-2", ".pdf")]
    [InlineData(".tmp-1", "")]
    public void La_extension_ignora_los_sufijos_temporales_y_va_en_minusculas(string nombre, string extension)
    {
        NombreArchivoDefinitivo.Extension(nombre).Should().Be(extension);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".tmp-1")]
    public void Una_extension_que_pasa_del_maximo_cuenta_como_ninguna(string sufijo)
    {
        var admitida = "." + new string('x', NombreArchivoDefinitivo.LongitudMaximaExtension - 1);

        NombreArchivoDefinitivo.Extension("informe" + admitida + sufijo).Should().Be(admitida);
        NombreArchivoDefinitivo.Extension("informe" + admitida + "x" + sufijo).Should().BeEmpty();
    }
}
