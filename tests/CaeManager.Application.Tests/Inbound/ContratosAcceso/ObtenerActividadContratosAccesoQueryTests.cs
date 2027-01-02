using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ObtenerActividadContratosAccesoQueryTests
{
    private readonly Guid _tce = Guid.NewGuid();
    private readonly Guid _tec = Guid.NewGuid();
    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly MediatorFalso _lineaInbound = new() { Respuesta = true };

    private ContratoAcceso Crear(Guid? tec, Guid? tce = null, Guid? clienteEmpresarial = null, Guid? centro = null)
    {
        var contrato = ContratoAcceso.Crear(clienteEmpresarial ?? _clienteEmpresarial, centro ?? _centro,
            Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(-10), null, null);
        if (tec is { } vinculado)
            contrato.VincularTenantContratista(vinculado);
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(contrato, tce ?? _tce));
        return contrato;
    }

    private Task<IReadOnlyDictionary<Guid, int>> Consultar(params Guid[] ids) =>
        new ObtenerActividadContratosAccesoQueryHandler(_contratos,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial], centroIdsVisibles: [_centro]),
            new AutorizacionInboundQuePermite(), new TenantActualFijo(_tce), _lineaInbound)
            .Handle(new ObtenerActividadContratosAccesoQuery(ids), CancellationToken.None);

    [Fact]
    public async Task Lee_una_vez_por_Tenant_TEC_y_cuenta_solo_las_confirmadas_vigentes_del_contrato_y_Centro()
    {
        var otroTec = Guid.NewGuid();
        var primero = Crear(_tec);
        var tercero = Crear(otroTec);
        var segundo = Crear(_tec);
        var sinPedir = Crear(_tec);
        _contratos.SembrarAsignacion(primero, _tec, Guid.NewGuid());
        _contratos.SembrarAsignacion(primero, _tec, Guid.NewGuid());
        _contratos.SembrarAsignacion(primero, _tec, Guid.NewGuid(), centroId: Guid.NewGuid());
        _contratos.SembrarAsignacion(primero, otroTec, Guid.NewGuid());
        _contratos.SembrarAsignacion(segundo, _tec, Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        _contratos.SembrarAsignacion(segundo, _tec, Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.Rechazada);
        _contratos.SembrarAsignacion(segundo, _tec, Guid.NewGuid()).Retirar(Guid.NewGuid(), DateTime.UtcNow);
        _contratos.SembrarAsignacion(tercero, otroTec, Guid.NewGuid());
        _contratos.SembrarAsignacion(sinPedir, _tec, Guid.NewGuid());

        var resultado = await Consultar(primero.Id, segundo.Id, tercero.Id, primero.Id);

        resultado.Should().BeEquivalentTo(new Dictionary<Guid, int> { [primero.Id] = 2, [segundo.Id] = 0, [tercero.Id] = 1 });
        resultado.Keys.Should().Equal(primero.Id, segundo.Id, tercero.Id);
        _contratos.TenantsTecConsultados.Should().BeEquivalentTo(new[] { _tec, otroTec });
    }

    [Fact]
    public async Task Las_de_una_Empresa_dada_de_baja_siguen_ocupando_cupo()
    {
        var contrato = Crear(_tec);
        _contratos.SembrarAsignacion(contrato, _tec, Guid.NewGuid());
        _contratos.ContratosConEmpresaDeBaja.Add(contrato.Id);
        (await _contratos.ListarAsignacionesConfirmadasAsync(_tec, null, null, CancellationToken.None)).Should().BeEmpty("no dan acceso");

        (await Consultar(contrato.Id)).Should().BeEquivalentTo(new Dictionary<Guid, int> { [contrato.Id] = 1 });
    }

    [Fact]
    public async Task Omite_los_contratos_ajenos_o_fuera_de_cartera_antes_de_leer_asignaciones()
    {
        var ajeno = Crear(_tec, tce: Guid.NewGuid());
        var fueraDeCartera = Crear(_tec, clienteEmpresarial: Guid.NewGuid());
        var otroCentro = Crear(_tec, centro: Guid.NewGuid());

        (await Consultar(ajeno.Id, fueraDeCartera.Id, otroCentro.Id, Guid.NewGuid())).Should().BeEmpty();
        _contratos.TenantsTecConsultados.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_linea_Inbound_vigente_no_se_muestra_un_cero()
    {
        _lineaInbound.Respuesta = false;

        (await Consultar(Crear(_tec).Id)).Should().BeEmpty();
        _contratos.TenantsTecConsultados.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_vinculo_contrato_activo_o_participacion_vigente_no_se_afirma_que_haya_cero()
    {
        var sinVinculo = Crear(null);
        var suspendido = Crear(_tec);
        suspendido.Suspender();
        var retirado = Crear(_tec);
        var hoy = DiaDeNegocio.Hoy();
        retirado.AnadirParticipacion(Guid.NewGuid(), hoy);
        retirado.RetirarParticipacion(retirado.EmpresaContratistaId, hoy, Guid.NewGuid(), DateTime.UtcNow);

        (await Consultar(sinVinculo.Id, suspendido.Id, retirado.Id)).Should().BeEmpty();
        _contratos.TenantsTecConsultados.Should().BeEmpty();
    }
}
