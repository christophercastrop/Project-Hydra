using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using FluentAssertions.Execution;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>La portería aplica el cambio de ámbito de una inclusión en la lectura siguiente, con el mismo carné (CA-16).</summary>
public partial class ComprobarCredencialTests
{
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, ResultadoComprobacionCredencial.Autorizado)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, ResultadoComprobacionCredencial.NoAutorizado)]
    public async Task La_entrada_exige_el_documento_del_ambito_que_pide_hoy_la_inclusion(
        AmbitoDocumentoRequisito nuevo, ResultadoComprobacionCredencial esperado)
    {
        EnRegla();
        var evaluacion = Tipo("Evaluación de riesgos", GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);
        AjusteRequisitoContrato Incluir(AmbitoDocumentoRequisito ambito, DateOnly desde, DateOnly hechoEl)
        {
            var ajuste = AjusteRequisitoContrato.Incluir(
                _contrato.Id, evaluacion, new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true,
                    TiposContratacion.Todos, false, null, ambito),
                "Lo pide la dirección de la obra", _portero, desde, null, hechoEl);
            _plantillasConsulta.Ajustes.Add(ajuste);
            return ajuste;
        }

        var general = Incluir(AmbitoDocumentoRequisito.GeneralTec, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
        var evidencia = Dar(evaluacion, new DateOnly(2026, 11, 2));
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.ValidadaEnUtc))!
            .SetValue(evidencia, new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc));
        var token = Token();
        (await ComprobarOk(token)).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado, "control: pedía uno general");

        general.Retirar(Ayer);
        Incluir(nuevo, Hoy, Ayer);

        using var todas = new AssertionScope();
        (await ComprobarOk(token)).Resultado.Should().Be(esperado);
        (await Entrar(token)).EsExitoso.Should().Be(esperado == ResultadoComprobacionCredencial.Autorizado);
    }
}
