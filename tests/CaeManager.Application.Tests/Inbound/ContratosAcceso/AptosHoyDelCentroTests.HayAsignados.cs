using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>Por qué «Aptos hoy» sale vacío: nadie con asignación confirmada y vigente, o nadie con un documento validado.</summary>
public partial class AptosHoyDelCentroTests
{
    private async Task<bool?> HayAsignados(AlcanceDatosServiceFalso? alcance = null, IAutorizacionInbound? autorizacion = null, Guid? centro = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        return await new ObtenerHayAsignadosEnCentroQueryHandler(
                _contratos, alcance ?? new AlcanceDatosServiceFalso(), autorizacion ?? new AutorizacionSolo(CapacidadInbound.ValidarInbound))
            .Handle(new ObtenerHayAsignadosEnCentroQuery(centro ?? _centro), CancellationToken.None);
    }

    [Fact]
    public async Task Con_un_asignado_sin_documentos_validados_la_lista_esta_vacia_y_lo_distingue()
    {
        (await HayAsignados()).Should().BeFalse("todavía no hay ninguna asignación");

        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());

        (await Consultar()).Should().BeEmpty("sin documento validado no sale en Aptos hoy");
        (await HayAsignados()).Should().BeTrue();
    }

    [Fact]
    public async Task Sin_un_contrato_que_cuente_hoy_no_se_responde()
    {
        // Mutante: responder «no hay» con el contrato suspendido; sus asignaciones siguen confirmadas y la causa es otra.
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());
        _contrato.Suspender();

        (await HayAsignados()).Should().BeNull();
    }

    [Theory]
    [InlineData("suspendido")]
    [InlineData("finalizado")]
    [InlineData("cancelado")]
    [InlineData("no_empezado")]
    public async Task Con_el_unico_contrato_fuera_de_vigor_no_se_responde_aunque_tenga_asignados(string estado)
    {
        _contratos.ListaContratos.Clear();
        _contratos.SembrarAsignacion(ContratoQueNoCuenta(estado), _tenantContratista, Guid.NewGuid());

        (await HayAsignados()).Should().BeNull();
    }

    [Fact]
    public async Task Con_dos_participaciones_vigentes_del_mismo_Tenant_no_se_responde_salvo_que_haya_alguien_en_otro_contrato()
    {
        // Mutantes: contar sus asignaciones, que la aptitud no evalúa, o decir que no hay nadie asignado.
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());
        var segunda = _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        (await HayAsignados()).Should().BeTrue("control: sin vínculo, la segunda no hace ambigua a la primera");
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(segunda, _tenantContratista);

        (await HayAsignados()).Should().BeNull();

        var otro = ContratoDesde(new DateOnly(2026, 1, 1));
        (await HayAsignados()).Should().BeNull("el otro contrato no tiene a nadie, y del ambiguo no se sabe");
        _contratos.SembrarAsignacion(otro, _tenantContratista, Guid.NewGuid());
        (await HayAsignados()).Should().BeTrue();
    }

    [Fact]
    public async Task El_asignado_de_una_Empresa_contratista_ya_retirada_no_cuenta()
    {
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());
        _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
        (await HayAsignados()).Should().BeTrue();
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, new DateOnly(2026, 11, 16), Guid.NewGuid(), Ahora.UtcDateTime);

        (await HayAsignados()).Should().BeNull("la que queda no está vinculada, así que el contrato no cuenta en «Aptos hoy»");
    }

    [Fact]
    public async Task Con_un_contrato_visible_sin_asignados_no_se_cuenta_al_de_otro_contrato_fuera_de_la_cartera()
    {
        // Mutante: mirar todos los contratos del Centro en vez de los que el Gestor CAE ve.
        var ajeno = NuevoContratoDeOtroCliente();
        _contratos.ListaContratos.Add(ajeno);
        _contratos.SembrarAsignacion(ajeno, _tenantContratista, Guid.NewGuid());

        (await HayAsignados()).Should().BeTrue("control: quien ve los dos contratos sí lo cuenta");
        (await HayAsignados(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro]))).Should().BeFalse();
    }

    [Fact]
    public async Task Quien_no_valida_o_no_ve_el_Centro_no_recibe_respuesta()
    {
        // Mutante: contestar con LeerInbound, o con «no hay» a quien no ve el Centro.
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());

        (await HayAsignados(autorizacion: new AutorizacionSolo(CapacidadInbound.LeerInbound))).Should().BeNull();
        (await HayAsignados(new AlcanceDatosServiceFalso(ladoDeGestion: false))).Should().BeNull();
        (await HayAsignados(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()]))).Should().BeNull();
    }

    [Fact]
    public async Task El_asignado_de_un_contrato_fuera_de_la_cartera_no_se_revela()
    {
        // Mutante: no aplicar la Asignación de Cartera. Con el Centro visible y el contrato no, ni se cuenta ni se insinúa.
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());

        (await HayAsignados(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro]))).Should().BeNull();
    }
}
