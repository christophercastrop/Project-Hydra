using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ObtenerPresentesAhoraQueryTests
{
    private Task<ConcurrenciaCentroDto?> Concurrencia(ParActividades[] reglas, AlcanceDatosServiceFalso? cartera = null,
        bool linea = true) => new ObtenerConcurrenciaCentroQueryHandler(Bitacora(), _contratos,
            cartera ?? new AlcanceDatosServiceFalso(), new Puerta(CapacidadInbound.GestionarInbound, CapacidadInbound.LeerInbound),
            new MediatorFalso { Respuesta = linea }, new InvalidadorAlcanceInerte(), _tenant, new UsuarioActual(_portero),
            new RelojLista(), new SinMatriz(_clienteA.Id)).Handle(new(_centroA.Id, reglas), default);

    private sealed class SinMatriz(Guid empresa) : ILectorMatrizConcurrencia
    {
        public Task<bool> TodasActivasAsync(Guid[] actividades, CancellationToken ct) => Task.FromResult(true);
        public Task<Guid?> ClienteEmpresarialAsync(Guid centroId, CancellationToken ct) => Task.FromResult<Guid?>(empresa);
        public Task<MatrizConcurrenciaCentro?> ActualAsync(Guid centroId, CancellationToken ct) =>
            Task.FromResult<MatrizConcurrenciaCentro?>(null);
    }

    [Fact]
    public async Task Solo_enfrenta_actividades_del_contrato_de_las_empresas_presentes_en_el_mismo_Centro()
    {
        var corte = new ActividadCatalogo("corte", "Corte");
        var pintura = new ActividadCatalogo("pintura", "Pintura");
        _contratos.ListaActividades.AddRange([
            ActividadContrato.Anadir(_contratoA.Id, corte, _portero),
            ActividadContrato.Anadir(_contratoAOtra.Id, pintura, _portero),
            ActividadContrato.Anadir(_contratoB.Id, pintura, _portero)]);
        Entrada(_contratoA, _ana, A(7).AddDays(-1));
        Entrada(_contratoA, Guid.NewGuid(), A(9));
        Entrada(_contratoB, Guid.NewGuid(), A(8));
        var entrada = Entrada(_contratoAOtra, _luis, A(10));
        ParActividades[] matriz = [new(corte.Id, pintura.Id), new(pintura.Id, corte.Id)];
        var actual = (await Concurrencia(matriz))!;
        actual.Presencias.Should().HaveCount(2);
        actual.Presencias.Single(p => p.ContratoAccesoId == _contratoA.Id).Presentes.Should().Be(2);
        var posible = actual.PosiblesIncompatibilidades.Should().ContainSingle().Subject;
        posible.DesdeUtc.Should().Be(A(10));
        posible.ZonaPorConfirmar.Should().BeTrue();
        actual.HayMasCoincidencias.Should().BeFalse();
        (await Concurrencia([]))!.PosiblesIncompatibilidades.Should().BeEmpty();
        Salida(entrada, A(12));
        (await Concurrencia(matriz))!.PosiblesIncompatibilidades.Should().BeEmpty();
    }

    [Fact]
    public async Task El_corte_de_las_trece_excluye_las_entradas_y_salidas_futuras_antes_de_agrupar()
    {
        Salida(Entrada(_contratoA, _ana, A(8)), A(14));
        Entrada(_contratoAOtra, _luis, A(15));
        var grupo = (await Concurrencia([]))!.Presencias.Should().ContainSingle().Subject;
        grupo.ContratoAccesoId.Should().Be(_contratoA.Id);
        grupo.Presentes.Should().Be(1);
    }

    [Fact]
    public async Task Una_empresa_sin_contrato_vigente_sigue_presente_y_se_respeta_la_cartera()
    {
        Entrada(_contratoA, _ana, A(8));
        _contratoA.Finalizar(Lunes, Lunes);
        (await Concurrencia([]))!.Presencias.Single().ContratoActivo.Should().BeFalse();
        (await Concurrencia([], linea: false)).Should().BeNull();
        (await Concurrencia([], new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []))).Should().BeNull();
        (await Concurrencia([], new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centroA.Id],
            clienteIdsVisibles: [_clienteB.Id]))).Should().BeNull();
        _contratos.CentrosDeBaja.Add(_centroA.Id);
        (await Concurrencia([])).Should().BeNull();
    }
}
