using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Common;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

public class SubirDocumentoRequerimientoTecCommandValidatorTests
{
    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void La_fecha_de_emision_no_puede_ser_futura(int dias, bool valida)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var comando = new SubirDocumentoRequerimientoTecCommand(Guid.NewGuid(), Guid.NewGuid(), SujetoRequerimientoTec.Trabajador,
            Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(dias), null, "clave.pdf", null);

        var resultado = new SubirDocumentoRequerimientoTecCommandValidator().Validate(comando);

        resultado.Errors.Select(e => e.ErrorMessage).Should()
            .Equal(valida ? [] : new[] { "La fecha de emisión no puede ser futura." });
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Formación en altura", true)]
    [InlineData(" ", false)]
    public void El_tipo_equivalente_va_con_nombre_o_no_va(string? nombre, bool valida) =>
        new SubirDocumentoRequerimientoTecCommandValidator().Validate(new SubirDocumentoRequerimientoTecCommand(Guid.NewGuid(), Guid.NewGuid(),
            SujetoRequerimientoTec.Trabajador, Guid.NewGuid(), DiaDeNegocio.Hoy(), null, "clave.pdf", null)
        { TipoEquivalenteNombre = nombre }).IsValid.Should().Be(valida);
}
