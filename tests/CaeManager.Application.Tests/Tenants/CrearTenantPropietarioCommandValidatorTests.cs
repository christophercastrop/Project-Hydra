using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Tenants;

public class CrearTenantPropietarioCommandValidatorTests
{
    private readonly CrearTenantPropietarioCommandValidator _validador = new();
    private readonly CrearTenantPropietarioCommand _alta = new("Frío Sur", "Frío Sur SL", " b-1234567-4 ", "ana@ejemplo.test", "Ana");

    [Theory]
    [InlineData(" b-1234567-4 ")]
    [InlineData(" 12345678-z ")]
    [InlineData(" x-1234567-l ")]
    public void Admite_CIF_DNI_y_NIE_tras_normalizarlos(string cif)
    {
        _validador.Validate(_alta with { Cif = cif }).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345678A")]
    [InlineData("X1234567A")]
    [InlineData("B1234567")]
    [InlineData("B12345675")]
    public void Rechaza_la_identificacion_fiscal_invalida(string cif)
    {
        _validador.Validate(_alta with { Cif = cif }).Errors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be(ErroresCrearTenantPropietario.CifNoValido.Mensaje);
    }

    [Fact]
    public void Exige_organizacion_razon_social_nombre_y_correo_del_primer_Administrador()
    {
        var vacia = new CrearTenantPropietarioCommand(" ", " ", "B12345674", "", " ");
        _validador.Validate(vacia).Errors.Select(e => e.PropertyName).Should().BeEquivalentTo(
            [nameof(_alta.NombreOrganizacion), nameof(_alta.RazonSocial), nameof(_alta.EmailPrimerAdministrador), nameof(_alta.NombrePrimerAdministrador)]);
        _validador.Validate(_alta with { EmailPrimerAdministrador = "sin-arroba" }).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Respeta_los_limites_del_Tenant_de_la_Empresa_y_de_la_cuenta()
    {
        var limite = new CrearTenantPropietarioCommand(new string('a', Tenant.LongitudMaximaNombre),
            new string('b', Empresa.LongitudMaximaRazonSocial), "B12345674", new string('c', 249) + "@a.test", new string('d', 200));
        _validador.Validate(limite).IsValid.Should().BeTrue();
        var larga = limite with
        {
            NombreOrganizacion = limite.NombreOrganizacion + "a",
            RazonSocial = limite.RazonSocial + "b",
            EmailPrimerAdministrador = "c" + limite.EmailPrimerAdministrador,
            NombrePrimerAdministrador = limite.NombrePrimerAdministrador + "d",
        };
        _validador.Validate(larga).Errors.Should().HaveCount(4);
    }
}
