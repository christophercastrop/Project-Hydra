using CaeManager.Application.Tenants.Commands.CrearClienteDelegante;
using CaeManager.Application.Tenants.Commands.CrearOperadorCaeExterno;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietarioDeOperadorCaeExterno;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Tenants;

public class ContextoAltaTenantTests
{
    private static readonly Guid Origen = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Beneficiario = new("22222222-2222-2222-2222-222222222222");

    public static TheoryData<Guid?, Guid?> ContextosFueraDeOrigen => new()
    {
        { Origen, Beneficiario },
        { Origen, null },
        { null, Beneficiario },
        { null, null },
        { Guid.Empty, Guid.Empty },
    };

    [Theory]
    [MemberData(nameof(ContextosFueraDeOrigen))]
    public async Task Las_cuatro_altas_exigen_el_Tenant_de_origen_antes_de_consultar_el_catalogo_o_escribir(
        Guid? origen, Guid? activo)
    {
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: origen);
        var tenantActual = new TenantActualFijo(activo);
        var permiso = AutorizacionAdminPlataformaFalsa.Global();
        var transaccion = new TransaccionDeComandoFalsa();
        // Ninguna de las dependencias de lectura o escritura debe alcanzarse.
        var altas = new CrearOperadorCaeExternoCommandHandler(
            null!, null!, permiso, usuario, tenantActual, null!, null!, null!, null!, transaccion, null!);
        var delegante = new CrearClienteDeleganteCommandHandler(
            null!, null!, null!, null!, permiso, usuario, tenantActual, null!, null!, transaccion, null!);
        var propietarioDeOperador = new CrearTenantPropietarioDeOperadorCaeExternoCommandHandler(
            null!, null!, null!, null!, permiso, usuario, tenantActual, null!, null!, null!, transaccion, null!, null!);

        var propietario = await altas.Handle(
            new CrearTenantPropietarioCommand("Frío Sur", "Frío Sur SL", "B12345674", "ana@ejemplo.test", "Ana"), default);
        var operador = await altas.Handle(
            new CrearOperadorCaeExternoCommand("Prevención Sur", "ana@ejemplo.test", "Ana"), default);
        var conOperador = await propietarioDeOperador.Handle(
            new CrearTenantPropietarioDeOperadorCaeExternoCommand(Beneficiario, "Frío Sur"), default);
        var delegado = await delegante.Handle(new CrearClienteDeleganteCommand("Frío Sur"), default);

        propietario.Error.Codigo.Should().Be("AltaTenant.FueraDeOrigen");
        operador.Error.Codigo.Should().Be("AltaTenant.FueraDeOrigen");
        conOperador.Error.Codigo.Should().Be("AltaTenant.FueraDeOrigen");
        delegado.Error.Codigo.Should().Be(origen is null ? "ClienteDelegante.SinTenantDeOrigen" : "AltaTenant.FueraDeOrigen");
        transaccion.Ejecutadas.Should().Be(0);
    }
}
