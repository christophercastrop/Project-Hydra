using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ContratosDeAccesoDeEmpresaInboundTests
{
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _empresa = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly CentrosQueryContextFalso _centros = new();

    private ContratoAcceso Contrato(string centro, Guid? contratista = null, Guid? cliente = null)
    {
        var lugar = new Centro(cliente ?? _cliente, Guid.NewGuid(), centro);
        _centros.ListaCentros.Add(lugar);
        var contrato = ContratoAcceso.Crear(cliente ?? _cliente, lugar.Id, contratista ?? _empresa, _hoy.AddDays(-10), null, null);
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    private Task<ContratosDeAccesoDeEmpresas> LeerAsync(AlcanceDatosServiceFalso alcance, bool leeInbound = true) =>
        new ContratosDeAccesoDeEmpresaInbound(_contratos, _centros, alcance, new Permiso(leeInbound)).ListarSinTerminarAsync([_empresa]);

    [Fact]
    public async Task Describe_los_contratos_por_Centro_y_distingue_el_que_solo_la_tiene_como_subcontratada()
    {
        Contrato("Nave sur");
        var subcontrata = Contrato("Nave norte", contratista: Guid.NewGuid());
        subcontrata.AnadirParticipacion(_empresa, _hoy.AddDays(-5), participacionPadreId: subcontrata.Participaciones.Single().Id);
        Contrato("De otra Empresa", contratista: Guid.NewGuid());

        var efecto = await LeerAsync(new AlcanceDatosServiceFalso());

        efecto.Visibles.Select(c => (c.Centro, c.SoloComoSubcontratada)).Should().Equal(("Nave norte", true), ("Nave sur", false));
        efecto.HayOcultos.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_Empresa_intermedia_corta_el_acceso_de_las_que_subcontrata_con_Tenant_TEC(bool conTenantTec)
    {
        var contrato = Contrato("Nave norte", contratista: Guid.NewGuid());
        contrato.VincularTenantContratista(Guid.NewGuid());
        var padre = contrato.Participaciones.Single().Id;
        foreach (var empresa in new[] { _empresa, Guid.NewGuid(), Guid.NewGuid() })
        {
            contrato.AnadirParticipacion(empresa, _hoy.AddDays(-5), participacionPadreId: padre);
            padre = contrato.Participaciones.Single(p => p.EmpresaContratistaId == empresa).Id;
        }
        if (conTenantTec)
            typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
                .SetValue(contrato.Participaciones.Single(p => p.Id == padre), Guid.NewGuid());

        (await LeerAsync(new AlcanceDatosServiceFalso())).Visibles.Should().ContainSingle()
            .Which.SoloComoSubcontratada.Should().Be(!conTenantTec);
    }

    [Fact]
    public async Task Quien_no_lee_Inbound_solo_sabe_que_los_hay()
    {
        Contrato("Nave sur");

        (await LeerAsync(new AlcanceDatosServiceFalso(), leeInbound: false))
            .Should().BeEquivalentTo(new ContratosDeAccesoDeEmpresas([], HayOcultos: true));

        _contratos.ListaContratos.Clear();
        (await LeerAsync(new AlcanceDatosServiceFalso(), leeInbound: false)).HayOcultos.Should().BeFalse();
    }

    [Fact]
    public async Task Se_ven_los_del_Cliente_empresarial_en_cartera_y_con_el_Centro_visible()
    {
        var visible = Contrato("Nave norte");
        Contrato("Centro no visible");
        var otroCliente = Contrato("De otro Cliente empresarial", cliente: Guid.NewGuid());

        var efecto = await LeerAsync(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [visible.CentroId, otroCliente.CentroId]));

        efecto.Visibles.Should().ContainSingle().Which.Id.Should().Be(visible.Id);
        efecto.HayOcultos.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Los_de_un_Centro_dado_de_baja_no_se_cuentan(bool leeInbound)
    {
        _contratos.CentrosDeBaja.Add(Contrato("Nave cerrada").CentroId);

        (await LeerAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []), leeInbound))
            .Should().BeEquivalentTo(new ContratosDeAccesoDeEmpresas([], HayOcultos: false));
    }

    private sealed class Permiso(bool leeInbound) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken = default) =>
            Task.FromResult(leeInbound && capacidad == CapacidadInbound.LeerInbound);
    }
}
