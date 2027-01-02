using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class AsignacionesPorOrigenTests
{
    [Fact]
    public async Task Un_contrato_visible_para_otro_origen_no_confirma_asignaciones_ni_exige_reemisiones()
    {
        var centro = Guid.NewGuid();
        var origenA = Guid.NewGuid();
        var origenB = Guid.NewGuid();
        var contratoA = Guid.NewGuid();
        var contratoB = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var beto = Guid.NewGuid();
        var contexto = new LecturaConFilasMezcladas(
        [
            new(ana, contratoA, centro) { TenantTecDelLote = origenA },
            new(beto, contratoB, centro, RequiereReemision: true) { TenantTecDelLote = origenB },
            new(ana, contratoB, centro, RequiereReemision: true) { TenantTecDelLote = origenA },
            new(Guid.NewGuid(), contratoB, centro, RequiereReemision: true)
        ]);
        var reemisiones = new HashSet<(Guid TenantTec, Guid Trabajador, Guid Contrato)>();

        var confirmadas = await ValoradorRequisitoInbound.AsignacionesDelLoteAsync(contexto,
            [(origenA, contratoA, ana), (origenB, contratoB, beto)], null, _ => centro, default, reemisiones);

        confirmadas.Should().BeEquivalentTo(new[] { (origenA, ana, contratoA, centro), (origenB, beto, contratoB, centro) });
        reemisiones.Should().ContainSingle().Which.Should().Be((origenB, beto, contratoB));
    }

    [Fact]
    public async Task El_cupo_no_suma_filas_de_otro_origen_aunque_coincidan_contrato_y_Centro()
    {
        var tce = Guid.NewGuid();
        var origen = Guid.NewGuid();
        var centro = Guid.NewGuid();
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), centro, Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(-1), null, null);
        contrato.VincularTenantContratista(origen);
        var contexto = new LecturaConFilasMezcladas(
        [
            new(Guid.NewGuid(), contrato.Id, centro) { TenantTecDelLote = origen },
            new(Guid.NewGuid(), contrato.Id, centro) { TenantTecDelLote = Guid.NewGuid() },
            new(Guid.NewGuid(), contrato.Id, centro)
        ]);
        contexto.ListaContratos.Add(TenantDeEntidad.Fijar(contrato, tce));
        var consulta = new ObtenerActividadContratosAccesoQueryHandler(contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new TenantActualFijo(tce), new MediatorFalso { Respuesta = true });

        var actividad = await consulta.Handle(new ObtenerActividadContratosAccesoQuery([contrato.Id]), default);

        actividad[contrato.Id].Should().Be(1);
    }

    // El doble habitual filtra antes de devolver las filas y ocultaría la pérdida del segundo control.
    private sealed class LecturaConFilasMezcladas(IReadOnlyList<AsignacionIndividualConfirmada> filas)
        : ContratosAccesoQueryContextFalso, IContratosAccesoQueryContext
    {
        Task<IReadOnlyList<AsignacionIndividualConfirmada>> IContratosAccesoQueryContext.ListarConfirmadasPorLoteAsync(
            IReadOnlyList<FiltroAsignacionesConfirmadas> filtros, CancellationToken cancellationToken,
            bool cotejarIdentidad, bool conEmpresaDeBaja) => Task.FromResult(filas);
    }
}
