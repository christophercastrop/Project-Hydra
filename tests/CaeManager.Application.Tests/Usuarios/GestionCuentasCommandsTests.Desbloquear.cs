using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.DesbloquearCuentaUsuario;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Usuarios;

/// <summary>
/// Quién levanta el bloqueo temporal de quién. Que nunca reactive una cuenta desactivada lo prueba
/// <c>DesbloqueoDeCuentaBajoRuntimeTests</c> con Identity y PostgreSQL reales.
/// </summary>
public partial class GestionCuentasCommandsTests
{
    private static Task<Result> DesbloquearAsync(
        GestionCuentasFalsa puerto, ICurrentUserService actor, Guid? cuenta = null,
        IEncargoDeAdministracionActual? encargo = null) =>
        new DesbloquearCuentaUsuarioCommandHandler(puerto, actor, EnSuTenant, encargo)
            .Handle(new DesbloquearCuentaUsuarioCommand(cuenta ?? Cuenta), default);

    [Theory]
    [InlineData("Administrador", "Administrador")]
    [InlineData("Administrador", "DireccionCae")]
    [InlineData("Administrador", "Consulta")]
    [InlineData("DireccionCae", "DireccionCae")]
    [InlineData("DireccionCae", "GestorCae")]
    public async Task Administrador_y_Direccion_CAE_desbloquean_una_cuenta_de_su_organizacion(string rolActor, string rolCuenta)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(rolCuenta) };

        (await DesbloquearAsync(puerto, ActorCon(rolActor))).EsExitoso.Should().BeTrue();

        puerto.Escrituras.Should().Equal($"desbloquear:{Cuenta}");
    }

    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)] // una Sesión Privilegiada no tiene rol de negocio
    public async Task Sin_autoridad_sobre_cuentas_no_se_desbloquea_a_nadie(string? rol)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Consulta") };

        (await DesbloquearAsync(puerto, ActorCon(rol))).Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);

        puerto.Lecturas.Should().BeEmpty("sin autoridad no se revela ni si la cuenta existe");
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Nadie_desbloquea_su_propia_cuenta()
    {
        var puerto = new GestionCuentasFalsa { [Actor] = CuentaPropia("Administrador", id: Actor) };

        (await DesbloquearAsync(puerto, ActorCon("Administrador"), Actor))
            .Error.Should().Be(DesbloquearCuentaUsuarioCommandHandler.PropiaCuenta);

        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Direccion_CAE_no_desbloquea_a_un_Administrador()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador") };

        (await DesbloquearAsync(puerto, ActorCon("DireccionCae")))
            .Error.Should().Be(DesbloquearCuentaUsuarioCommandHandler.SoloUnAdministradorDesbloqueaAdministrador);

        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_cuenta_de_otra_organizacion_o_inexistente_no_se_desbloquea()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") with { EsPropiaDelTenantActual = false } };

        (await DesbloquearAsync(puerto, ActorCon("Administrador"))).Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        (await DesbloquearAsync(puerto, ActorCon("Administrador"), Guid.NewGuid())).Error
            .Should().Be(AutoridadSobreCuentas.CuentaInexistente);

        puerto.Escrituras.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Desde_un_Tenant_ajeno_no_se_desbloquea_una_cuenta_con_rol_de_Propiedad(string rolCuenta)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(rolCuenta) };

        (await DesbloquearAsync(puerto, ActorCon("Administrador", OtroTenant)))
            .Error.Should().Be(CuentasConRolDePropiedad.SoloElTenantPropietario);

        puerto.Escrituras.Should().BeEmpty();

        (await DesbloquearAsync(puerto, ActorCon("Administrador", OtroTenant), encargo: PorAsignacionDeOperacion))
            .EsExitoso.Should().BeTrue("quien opera el Tenant por Asignación de Operación administra sus cuentas");
    }
}
