using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ObtenerPresentesAhoraQueryTests
{
    private sealed class SinEvidencias : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(Array.Empty<EvidenciaInbound>().AsQueryable());
    }

    private async Task<ConciliacionAccesoDto?> Conciliar(AlcanceDatosServiceFalso? cartera = null, bool linea = true)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojLista());
        var handler = new ObtenerConciliacionAccesoQueryHandler(Bitacora(), _contratos, new SinEvidencias(),
            new PlantillasRequisitosQueryContextFalso(new PlantillaRequisitosRepositorioFalso()), new TiposDocumentoQueryContextFalso(),
            cartera ?? new AlcanceDatosServiceFalso(), new Puerta(CapacidadInbound.GestionarInbound, CapacidadInbound.LeerInbound),
            new MediatorFalso { Respuesta = linea }, new InvalidadorAlcanceInerte(), _tenant, new UsuarioActual(_portero));
        return await handler.Handle(new(_centroA.Id), default);
    }

    [Fact]
    public async Task Conciliacion_distingue_el_cierre_posterior_de_la_autorizacion_de_entrada_y_no_registra_salidas()
    {
        Entrada(_contratoA, _ana, A(8).AddDays(-1));
        Entrada(_contratoB, _ana, A(9));
        Salida(Entrada(_contratoAOtra, _luis, A(8)), A(10));
        _contratoA.Finalizar(Lunes, Lunes);
        var resumen = (await Conciliar())!;
        resumen.EntradasNoAutorizadasDelDia.Should().BeEmpty();
        resumen.Presentes.Should().Be(1);
        var fila = resumen.Incidencias.Should().ContainSingle().Subject;
        fila.AlEntrar.Should().Be(VeredictoRegistroAcceso.Autorizado);
        fila.VinculoActual.Should().Be(EstadoVinculoEntrada.ContratoFinalizado);
        fila.AptitudAcreditadaEnContrato.Should().BeFalse();
        _registros.Should().HaveCount(4);
    }

    [Fact]
    public async Task Conciliacion_cuenta_las_entradas_no_autorizadas_del_dia_aunque_ya_hayan_salido()
    {
        var inicio = DiaDeNegocio.InicioEnUtc(Lunes);
        foreach (var instante in new[] { inicio.AddMinutes(-1), inicio })
        {
            var entrada = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
                new(_centroA.Id, _contratoA.Id, _montajes.Id), new(Guid.NewGuid(), _tenantTec, _ana, "Ana"),
                VeredictoRegistroAcceso.NoAutorizado, instante, instante, _portero, null, Guid.NewGuid());
            _registros.Add(entrada);
            Salida(entrada, instante.AddSeconds(15));
        }
        var resumen = (await Conciliar())!;
        resumen.EntradasNoAutorizadasDelDia.Should().Equal(new EntradaNoAutorizadaDto("Ana", _montajes.Id, inicio));
        resumen.Presentes.Should().Be(0);
        resumen.Incidencias.Should().BeEmpty();
    }

    [Fact]
    public async Task Conciliacion_respeta_el_Centro_la_cartera_del_Cliente_empresarial_y_la_linea()
    {
        Entrada(_contratoA, _ana, A(8));
        (await Conciliar(linea: false)).Should().BeNull();
        (await Conciliar(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []))).Should().BeNull();
        var fuera = await Conciliar(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centroA.Id],
            clienteIdsVisibles: [_clienteB.Id]));
        fuera!.Presentes.Should().Be(0);
        _contratos.CentrosDeBaja.Add(_centroA.Id);
        (await Conciliar()).Should().BeNull();
    }
}
