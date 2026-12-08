using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ObtenerDatosDeFilasContratoAccesoQueryTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly Empresa _clienteEmpresarial = Empresa.CrearComoContraparte("Logística Delta Sur S.A.", "B10380228");
    private readonly Empresa _empresaContratista = Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380236");
    private readonly Centro _centro;

    public ObtenerDatosDeFilasContratoAccesoQueryTests()
    {
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(_clienteEmpresarial, _tenant));
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(_empresaContratista, _tenant));
        _centro = TenantDeEntidad.Fijar(new Centro(_clienteEmpresarial.Id, _empresaContratista.Id, "Planta Zaragoza Norte"), _tenant);
        _centros.ListaCentros.Add(_centro);
    }

    [Fact]
    public async Task La_peticion_Inbound_solo_proyecta_los_contratos_pedidos_del_Tenant_y_dentro_de_la_cartera()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        var fueraDeCartera = CrearContrato(_tenant, Guid.NewGuid());
        var deOtroTenant = CrearContrato(Guid.NewGuid(), _clienteEmpresarial.Id);
        CrearContrato(_tenant, _clienteEmpresarial.Id);

        var datos = await LeerAsync(new CarteraInbound(_clienteEmpresarial.Id, [_centro.Id]),
            visible.Id, fueraDeCartera.Id, deOtroTenant.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, _centro.Nombre, _clienteEmpresarial.RazonSocial));
    }

    [Fact]
    public async Task Un_Centro_fuera_del_ambito_efectivo_no_aporta_sus_datos_a_la_fila()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);

        var datos = await LeerAsync(new CarteraInbound(_clienteEmpresarial.Id, []), visible.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, null, null));
    }

    private ContratoAcceso CrearContrato(Guid tenantId, Guid clienteEmpresarialId)
    {
        var contrato = ContratoAcceso.Crear(
            clienteEmpresarialId, _centro.Id, _empresaContratista.Id, new DateOnly(2026, 3, 1), null, null);
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(contrato, tenantId));
        return contrato;
    }

    private Task<IReadOnlyList<DatosFilaContratoAccesoDto>> LeerAsync(IAlcanceDatosService cartera, params Guid[] contratoIds)
    {
        var peticion = new ObtenerDatosDeFilasContratoAccesoQuery(contratoIds);
        var handler = new ObtenerDatosDeFilasContratoAccesoQueryHandler(
            _contratos, _centros, _empresas, cartera, new AutorizacionInboundQuePermite(), new TenantActualFijo(_tenant));
        return new AmbitoInboundBehavior<ObtenerDatosDeFilasContratoAccesoQuery, IReadOnlyList<DatosFilaContratoAccesoDto>>()
            .Handle(peticion, ct => handler.Handle(peticion, ct), CancellationToken.None);
    }

    // Con papel Inbound, el ámbito de cartera solo está disponible durante la petición Inbound.
    private sealed class CarteraInbound(Guid clienteEmpresarialId, IReadOnlyList<Guid> centroIds)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false), IAlcanceDatosService
    {
        public new Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(AmbitoPeticionInbound.Activo ? [clienteEmpresarialId] : []);

        public new Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(AmbitoPeticionInbound.Activo ? centroIds : []);
    }
}
