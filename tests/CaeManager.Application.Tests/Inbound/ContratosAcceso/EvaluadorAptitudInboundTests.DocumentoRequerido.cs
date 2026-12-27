using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>Una inclusión que pasa a pedir un documento específico no la acredita lo aceptado cuando pedía uno general (CA-16).</summary>
public partial class EvaluadorAptitudInboundTests
{
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, EstadoAptitudInbound.Apto)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, EstadoAptitudInbound.NoApto)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, EstadoAptitudInbound.NoApto)]
    public async Task Al_cambiar_el_ambito_de_una_inclusion_lo_aceptado_antes_solo_vale_si_sigue_siendo_general(
        AmbitoDocumentoRequisito nuevo, EstadoAptitudInbound esperado)
    {
        var evaluacion = EvaluacionDeRiesgos();
        var ayer = new DateOnly(2026, 11, 16);
        var general = Inclusion(evaluacion, AmbitoDocumentoRequisito.GeneralTec, new DateOnly(2026, 11, 1));
        var pilar = PilarAcreditada();
        Aceptada(pilar, evaluacion, new(2026, 11, 2));
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "control: pedía uno general");

        general.Retirar(ayer);
        Inclusion(evaluacion, nuevo, new DateOnly(2026, 11, 17), ayer);

        var fila = (await Evaluar(pilar)).Trabajadores.Single().Dto;
        fila.Estado.Should().Be(esperado);
        if (esperado == EstadoAptitudInbound.NoApto)
            (fila.Requisito, fila.Causa).Should().Be((evaluacion.Nombre, CausaNoAptitudInbound.SinDocumentoValidado));
    }

    [Fact]
    public async Task Un_documento_aceptado_despues_del_cambio_acredita_y_editar_luego_otros_valores_no_lo_invalida()
    {
        var evaluacion = EvaluacionDeRiesgos();
        Inclusion(evaluacion, AmbitoDocumentoRequisito.GeneralTec, new(2026, 11, 1), hasta: new(2026, 11, 5));
        Inclusion(evaluacion, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 6), new(2026, 11, 5), new(2026, 11, 12));
        var pilar = PilarAcreditada();
        Aceptada(pilar, evaluacion, new(2026, 11, 8));
        var segunda = Inclusion(evaluacion, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 13), new(2026, 11, 12));

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto,
            "la exigencia específica empezó el día 6 y no se ha interrumpido");

        segunda.Retirar(new(2026, 11, 16));
        Inclusion(evaluacion, AmbitoDocumentoRequisito.EspecificoTce, new(2026, 11, 17), new(2026, 11, 16));
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto,
            "el documento de un Centro no es el del Cliente empresarial");
    }

    [Theory]
    [InlineData(16, EstadoAptitudInbound.NoApto)]
    [InlineData(17, EstadoAptitudInbound.Apto)]
    public async Task El_corte_es_el_comienzo_del_dia_en_que_empieza_la_exigencia_especifica(int dia, EstadoAptitudInbound esperado)
    {
        var evaluacion = EvaluacionDeRiesgos();
        Inclusion(evaluacion, AmbitoDocumentoRequisito.GeneralTec, new(2026, 11, 1), hasta: new(2026, 11, 16));
        Inclusion(evaluacion, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 17), new(2026, 11, 10));
        var pilar = PilarAcreditada();
        Aceptada(pilar, evaluacion, new(2026, 11, dia));

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Fact]
    public async Task Con_el_cambio_programado_para_otro_dia_lo_general_vale_hasta_la_vispera()
    {
        var evaluacion = EvaluacionDeRiesgos();
        Inclusion(evaluacion, AmbitoDocumentoRequisito.GeneralTec, new(2026, 11, 1), hasta: new(2026, 11, 19));
        Inclusion(evaluacion, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 20), new(2026, 11, 10));
        var pilar = PilarAcreditada();
        Aceptada(pilar, evaluacion, new(2026, 11, 2));

        (await EvaluarEl(pilar, new(2026, 11, 17))).Should().Be(EstadoAptitudInbound.Apto);
        (await EvaluarEl(pilar, new(2026, 11, 19))).Should().Be(EstadoAptitudInbound.Apto);
        (await EvaluarEl(pilar, new(2026, 11, 20))).Should().Be(EstadoAptitudInbound.NoApto);
    }

    [Fact]
    public async Task Al_volver_a_pedir_uno_general_cuenta_otra_vez_lo_aceptado_antes()
    {
        var evaluacion = EvaluacionDeRiesgos();
        Inclusion(evaluacion, AmbitoDocumentoRequisito.GeneralTec, new(2026, 11, 1), hasta: new(2026, 11, 5));
        var especifica = Inclusion(evaluacion, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 6), new(2026, 11, 5));
        var pilar = PilarAcreditada();
        Aceptada(pilar, evaluacion, new(2026, 11, 2));
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.NoApto, "control");

        especifica.Retirar(new(2026, 11, 16));
        Inclusion(evaluacion, AmbitoDocumentoRequisito.GeneralTec, new(2026, 11, 17), new(2026, 11, 16));

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Theory]
    [InlineData(9, EstadoAptitudInbound.NoApto)]
    [InlineData(11, EstadoAptitudInbound.Apto)]
    public async Task Sin_otra_inclusion_anterior_cuenta_lo_aceptado_desde_que_se_dio_de_alta(int dia, EstadoAptitudInbound esperado)
    {
        var evaluacion = EvaluacionDeRiesgos();
        Inclusion(evaluacion, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 15), new(2026, 11, 10));
        var pilar = PilarAcreditada();
        Aceptada(pilar, evaluacion, new(2026, 11, dia));

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(esperado,
            "lo entregado por adelantado, ya anunciada la exigencia, sirve el primer día");
    }

    [Fact]
    public async Task Un_No_apto_anterior_al_cambio_sigue_bloqueando()
    {
        // Un tipo que solo pide la inclusión: si el corte retirara el «No apto», bastaría el «Apto» aceptado después.
        var reconocimiento = Tipo("Reconocimiento para trabajos en altura", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        Inclusion(reconocimiento, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 15), new(2026, 11, 10));
        var pilar = PilarAcreditada();
        Dar(pilar, "Pilar Sanjuán Aznar", reconocimiento, new DateOnly(2026, 9, 2), ConclusionAptitud.Apto);
        FijarAceptacion(_evidencias[^1], new(2026, 11, 16));
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "control");

        Dar(pilar, "Pilar Sanjuán Aznar", reconocimiento, new DateOnly(2026, 9, 2), ConclusionAptitud.NoApto);
        FijarAceptacion(_evidencias[^1], new(2026, 11, 2));

        (await Evaluar(pilar)).Trabajadores.Single().Dto.Causa.Should().Be(CausaNoAptitudInbound.NoAcreditado);
    }

    [Theory]
    [InlineData(null, EstadoAptitudInbound.NoApto, EstadoAptitudInbound.NoApto)]
    [InlineData(5, EstadoAptitudInbound.Apto, EstadoAptitudInbound.NoApto)]
    [InlineData(16, EstadoAptitudInbound.Apto, EstadoAptitudInbound.Apto)]
    public async Task Un_Apto_anterior_al_cambio_levanta_el_No_apto_pero_no_acredita_el_contrato_que_pide_el_suyo(
        int? diaDelApto, EstadoAptitudInbound esperadoEnElCentro, EstadoAptitudInbound esperadoEnElQueLoPide)
    {
        var reconocimiento = Tipo("Reconocimiento para trabajos en altura", AmbitoAplicacion.Trabajador,
            GrupoTipoDocumento.VigilanciaDeLaSalud, SensibilidadDocumental.CategoriaEspecialSalud);
        Inclusion(reconocimiento, AmbitoDocumentoRequisito.EspecificoCentro, new(2026, 11, 15), new(2026, 11, 10));
        var pilar = PilarAcreditada();
        var otro = OtroContratoDelCentro();
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, contrato: otro);
        Dar(pilar, "Pilar Sanjuán Aznar", reconocimiento, new DateOnly(2026, 9, 2), ConclusionAptitud.NoApto);
        FijarAceptacion(_evidencias[^1], new(2026, 11, 2));
        if (diaDelApto is { } dia)
        {
            Dar(pilar, "Pilar Sanjuán Aznar", reconocimiento, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto);
            FijarAceptacion(_evidencias[^1], new(2026, 11, dia));
        }

        var evaluacion = await Evaluar(pilar);

        evaluacion.Trabajadores.Single().Dto.Estado.Should().Be(esperadoEnElCentro);
        evaluacion.EstadosPorContrato[(pilar, _contrato.Id)].Should().Be(esperadoEnElQueLoPide);
    }

    private TipoDocumento EvaluacionDeRiesgos() => Tipo("Evaluación de riesgos", AmbitoAplicacion.Trabajador,
        GrupoTipoDocumento.HabilitacionesYOficios, SensibilidadDocumental.DatosPersonales);

    private void Aceptada(Guid trabajador, TipoDocumento tipo, DateOnly dia)
    {
        Dar(trabajador, "Pilar Sanjuán Aznar", tipo, new DateOnly(2026, 11, 1));
        FijarAceptacion(_evidencias[^1], dia);
    }

    private static void FijarAceptacion(EvidenciaInbound evidencia, DateOnly dia) =>
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.ValidadaEnUtc))!
            .SetValue(evidencia, DiaDeNegocio.EnUtc(dia, new TimeOnly(9, 0)));

    private async Task<EstadoAptitudInbound> EvaluarEl(Guid trabajador, DateOnly dia)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(DiaDeNegocio.EnUtc(dia, new TimeOnly(11, 0))));
        var evaluacion = await new EvaluadorAptitudInbound(
                _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso())
            .EvaluarAsync(_centro, trabajador, CancellationToken.None);
        return evaluacion.Trabajadores.Single().Dto.Estado;
    }

    private AjusteRequisitoContrato Inclusion(
        TipoDocumento tipo, AmbitoDocumentoRequisito ambito, DateOnly desde, DateOnly? hechoEl = null, DateOnly? hasta = null)
    {
        var ajuste = AjusteRequisitoContrato.Incluir(
            _contrato.Id, tipo, new AtributosInclusionRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, true,
                TiposContratacion.Todos, false, null, ambito),
            "Lo pide la dirección de la obra", _usuario, desde, hasta, hechoEl ?? desde);
        // La base lo guarda el día en que se hace; la prueba no depende de la fecha real.
        typeof(AjusteRequisitoContrato).GetProperty(nameof(AjusteRequisitoContrato.CreadoEnUtc))!
            .SetValue(ajuste, DiaDeNegocio.EnUtc(hechoEl ?? desde, new TimeOnly(8, 0)));
        _plantillasConsulta.Ajustes.Add(ajuste);
        return ajuste;
    }
}
