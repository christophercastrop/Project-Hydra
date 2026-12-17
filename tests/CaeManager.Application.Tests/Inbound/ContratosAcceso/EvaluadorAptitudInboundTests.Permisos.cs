using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public partial class EvaluadorAptitudInboundTests
{
    [Fact]
    public async Task El_permiso_exige_vinculo_propio_y_pierde_la_acreditacion_al_retirar_la_asignacion()
    {
        var trabajador = Guid.NewGuid();
        Dar(trabajador, "Pilar", _formacion, new DateOnly(2026, 6, 1), asignar: false);
        Dar(trabajador, "Pilar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, asignar: false);
        var asignacion = _contratos.SembrarAsignacion(_contrato, _tenantContratista, trabajador);
        var participacion = _contrato.Participaciones.Single();
        var dia = new DateOnly(2026, 11, 17);
        bool Acredita(EvaluacionAptitudCentro resultado) => resultado.AcreditaParaPermiso(
            _centro, trabajador, _contrato.Id, participacion.Id, participacion.EmpresaContratistaId, dia);

        var hoy = await Evaluar(trabajador);
        Acredita(hoy).Should().BeTrue();
        hoy.AcreditaParaPermiso(_centro, trabajador, _contrato.Id, Guid.NewGuid(), participacion.EmpresaContratistaId, dia)
            .Should().BeFalse();
        hoy.AcreditaParaPermiso(_centro, trabajador, _contrato.Id, participacion.Id, Guid.NewGuid(), dia)
            .Should().BeFalse();
        hoy.AcreditaParaPermiso(Guid.NewGuid(), trabajador, _contrato.Id, participacion.Id, participacion.EmpresaContratistaId, dia)
            .Should().BeFalse();
        Acredita(hoy with { Reemisiones = new HashSet<(Guid, Guid, Guid)> { (_tenantContratista, trabajador, _contrato.Id) } })
            .Should().BeFalse();

        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 2, 1), null, null);
        otro.VincularTenantContratista(_tenantContratista);
        var segunda = otro.Participaciones.Single();
        var prestada = hoy with
        {
            ContratosPorId = new Dictionary<Guid, ContratoAcceso> { [otro.Id] = otro },
            Identidades = hoy.Identidades.ToDictionary(p => (trabajador, otro.Id), p => p.Value),
        };
        prestada.AcreditaParaPermiso(_centro, trabajador, otro.Id, segunda.Id, segunda.EmpresaContratistaId, dia)
            .Should().BeFalse();
        asignacion.Retirar(_usuario, Ahora.UtcDateTime);
        Acredita(await Evaluar(trabajador)).Should().BeFalse();
    }

    [Fact]
    public async Task La_tolerancia_de_acceso_no_acredita_por_si_sola_un_permiso_de_trabajo()
    {
        var trabajador = Guid.NewGuid();
        Dar(trabajador, "Pilar", _formacion, new DateOnly(2025, 11, 10));
        Dar(trabajador, "Pilar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);
        var hoy = await Evaluar(trabajador);
        hoy.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.EnTolerancia);
        var participacion = _contrato.Participaciones.Single();
        hoy.AcreditaParaPermiso(_centro, trabajador, _contrato.Id, participacion.Id,
            participacion.EmpresaContratistaId, new DateOnly(2026, 11, 17)).Should().BeFalse();
    }
}
