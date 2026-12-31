using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ComprobarCredencialTests
{
    [Fact]
    public async Task Al_limpiar_en_el_reingreso_solo_se_indexan_subidas_estrictamente_posteriores_al_corte()
    {
        var corte = Ahora.UtcDateTime.AddHours(-1);
        var alta = DateOnly.FromDateTime(corte);
        _contrato.AnadirParticipacion(Guid.NewGuid(), alta.AddDays(-6));
        _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, alta.AddDays(-1), _portero, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_contrato.EmpresaContratistaId, alta, TratamientoRequisitosReingreso.Limpiar, _portero, corte);
        var enCorte = new SubidaParaIndiceInbound(Guid.NewGuid(), _trabajador, _formacion.Nombre, corte);
        var posterior = new SubidaParaIndiceInbound(Guid.NewGuid(), _trabajador, _formacion.Nombre, corte.AddSeconds(1));
        var conciliador = new ConciliadorIndiceInbound(_contratos, new EvidenciasFalsas(_evidencias), _plantillasConsulta, _tipos);

        var filas = await conciliador.ConciliarAsync(_contrato.Id, [enCorte, posterior], [], Ahora.UtcDateTime, default);

        filas.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(posterior.DocumentoId);
    }

    [Fact]
    public async Task El_indice_excluye_datos_de_salud_aunque_el_tipo_no_se_limite_a_la_conclusion_de_aptitud()
    {
        var informe = Tipo("Informe de salud", GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        informe.SoloConclusionAptitud.Should().BeFalse();
        var salud = new SubidaParaIndiceInbound(Guid.NewGuid(), _trabajador, informe.Nombre, Ahora.UtcDateTime);
        var ordinaria = new SubidaParaIndiceInbound(Guid.NewGuid(), _trabajador, _formacion.Nombre, Ahora.UtcDateTime);
        var conciliador = new ConciliadorIndiceInbound(_contratos, new EvidenciasFalsas(_evidencias), _plantillasConsulta, _tipos);

        var filas = await conciliador.ConciliarAsync(_contrato.Id, [salud, ordinaria], [], Ahora.UtcDateTime, default);

        filas.Should().ContainSingle().Which.DocumentoOrigenId.Should().Be(ordinaria.DocumentoId);
    }
}
