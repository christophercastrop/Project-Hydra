using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class VersionVistaComandosContratoTests
{
    [Theory]
    [InlineData(typeof(ActualizarContratoAccesoCommand))]
    [InlineData(typeof(RenovarContratoAccesoCommand))]
    public void El_constructor_exige_la_version_vista(Type tipo)
    {
        var version = tipo.GetConstructors().Single().GetParameters().Single(p => p.Name == "Version");
        version.IsOptional.Should().BeFalse();
    }

    [Fact]
    public void Actualizar_rechaza_la_version_vacia_en_la_validacion()
    {
        var validador = new ActualizarContratoAccesoCommandValidator();
        var comando = new ActualizarContratoAccesoCommand(Guid.NewGuid(), null, "Nota", Guid.Empty);

        validador.Validate(comando).Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(comando.Version));
        validador.Validate(comando with { Version = Guid.NewGuid() }).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Renovar_rechaza_la_version_vacia_en_la_validacion()
    {
        var validador = new RenovarContratoAccesoCommandValidator();
        var comando = new RenovarContratoAccesoCommand(Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(40), Guid.Empty);

        validador.Validate(comando).Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(comando.Version));
        validador.Validate(comando with { Version = Guid.NewGuid() }).IsValid.Should().BeTrue();
    }
}
