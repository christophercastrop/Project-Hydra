using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Un «No apto» vigente es de la persona en el Centro: impide entrar aunque ningún contrato que cuenta exija el certificado
/// (decisión del 2026-11-17, P3, punto 2).
/// </summary>
public sealed partial class EvaluadorAptitudInboundTests
{
    private static readonly DateOnly HoyDelCentro = new(2026, 11, 17);
    private readonly Guid _persona = Guid.NewGuid();

    [Theory]
    [InlineData("retirada la asignación", EstadoAptitudInbound.NoApto)]
    [InlineData("suspendido", EstadoAptitudInbound.NoApto)]
    [InlineData("finalizado", EstadoAptitudInbound.NoApto)]
    [InlineData("sin la actividad que lo pedía", EstadoAptitudInbound.NoApto)]
    [InlineData("con un apto posterior", EstadoAptitudInbound.NoApto)]
    [InlineData("vence hoy", EstadoAptitudInbound.NoApto)]
    [InlineData("venció ayer", EstadoAptitudInbound.Apto)]
    [InlineData("venció para el contrato que lo pedía", EstadoAptitudInbound.Apto)]
    [InlineData("rechazado", EstadoAptitudInbound.Apto)]
    [InlineData("de otro Tenant TEC", EstadoAptitudInbound.Apto)]
    public async Task Un_No_apto_vigente_del_Centro_bloquea_aunque_ningun_contrato_que_cuenta_pida_el_certificado(
        string caso, EstadoAptitudInbound esperado)
    {
        var (otro, actividad) = OtroQuePideElCertificado();
        Dar(_persona, "Pilar Sanjuán", _aptitud,
            caso == "venció para el contrato que lo pedía" ? HoyDelCentro.AddMonths(-13) : new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro,
            venc: caso switch { "vence hoy" => HoyDelCentro, "venció ayer" => HoyDelCentro.AddDays(-1), _ => null },
            tenantOrigen: caso == "de otro Tenant TEC" ? Guid.NewGuid() : null);
        if (caso == "rechazado")
            _evidencias.Last().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", _usuario, Ahora.UtcDateTime);
        if (caso == "con un apto posterior")
            Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 10, 1), ConclusionAptitud.Apto, otro);
        if (caso == "retirada la asignación")
            _contratos.AsignacionesIndividuales.Single(a => a.ContratoAccesoId == otro.Id).Retirar(_usuario, Ahora.UtcDateTime);
        else if (caso == "finalizado")
            otro.Finalizar(HoyDelCentro.AddDays(-1), HoyDelCentro);
        else
            otro.Suspender();
        if (caso == "sin la actividad que lo pedía")
            _contratos.ListaActividades.Remove(actividad);

        foreach (var filtro in new Guid?[] { _persona, null })
        {
            var evaluacion = await Evaluar(filtro);
            var fila = evaluacion.Trabajadores.Should().ContainSingle().Subject;
            fila.Dto.Estado.Should().Be(esperado);
            fila.Dto.ContratoAccesoId.Should().Be(_contrato.Id, "el que no cuenta no da fila");
            var participacion = _contrato.Participaciones.Single();
            evaluacion.AcreditaParaPermiso(_centro, _persona, _contrato.Id, participacion.Id, participacion.EmpresaContratistaId, HoyDelCentro)
                .Should().Be(esperado == EstadoAptitudInbound.Apto);
            if (esperado != EstadoAptitudInbound.NoApto)
                continue;
            (fila.Dto.Requisito, fila.Dto.Causa, fila.Dto.FechaVencimiento).Should().Be(
                (_aptitud.Nombre, CausaNoAptitudInbound.NoAcreditado, (DateOnly?)null), "ni la conclusión ni la fecha salen");
            var pendiente = fila.Pendientes.Should().ContainSingle().Subject;
            (pendiente.RevelaSalud, pendiente.Vencimiento).Should().Be((true, null), "la portería solo ve el texto genérico");
        }
    }

    [Theory]
    [InlineData("lo pide sin bloquear", EstadoAptitudInbound.NoApto)]
    [InlineData("lo pide sin bloquear y ya venció", EstadoAptitudInbound.Apto)]
    [InlineData("no aplica", EstadoAptitudInbound.Apto)]
    public async Task Lo_que_diga_del_certificado_el_contrato_que_cuenta_se_respeta(string caso, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        var requisito = _plantillas.Plantillas.Single(p => p.Tipo == TipoPlantillaRequisitos.DeCentro).AnadirRequisito(_aptitud, requisitoBase: null,
            new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, caso == "no aplica", null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        if (caso == "no aplica")
            _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
                _contrato.Id, requisito, sujetoId: _persona, "No entra en zona de riesgo", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
                _usuario, vigenteDesde: HoyDelCentro, vigenteHasta: null, hoy: HoyDelCentro));
        Dar(_persona, "Pilar Sanjuán", _aptitud, HoyDelCentro.AddMonths(caso == "lo pide sin bloquear y ya venció" ? -13 : -2),
            ConclusionAptitud.NoApto, otro);
        otro.Suspender();

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData(true, EstadoAptitudInbound.Apto)]
    [InlineData(false, EstadoAptitudInbound.NoApto)]
    public async Task Un_contrato_que_no_exige_nada_deja_entrar_por_si_solo_si_identifica_a_la_persona(
        bool conAceptadaEnEl, EstadoAptitudInbound esperado)
    {
        var (otro, _) = OtroQuePideElCertificado();
        _plantillas.Plantillas.RemoveAll(p => p.Tipo == TipoPlantillaRequisitos.DeCentro);
        if (!conAceptadaEnEl)
            _evidencias.Clear();
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1), contrato: otro);

        (await Evaluar(_persona)).Trabajadores.Single().Dto.Estado.Should().Be(esperado);
    }

    [Fact]
    public async Task El_No_apto_que_hoy_bloquea_no_da_relevo_en_la_prevision()
    {
        var (otro, _) = OtroQuePideElCertificado();
        Dar(_persona, "Pilar Sanjuán", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.NoApto, otro, venc: HoyDelCentro.AddDays(2));
        otro.Suspender();

        var resultado = (await Prever(7))!;

        resultado.ConAptitudHoy.Should().Be(0);
        resultado.PrimerasPerdidas.Should().BeEmpty("la fecha de un requisito de salud no se deduce de la previsión");
    }

    /// <summary>La persona, en regla en el contrato de la prueba, que no pide el certificado, y asignada en otro del Centro que sí.</summary>
    private (ContratoAcceso Otro, ActividadContrato Actividad) OtroQuePideElCertificado()
    {
        var catalogo = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var delCentro = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(delCentro, _formacion, ModoVigenciaRequisito.Fija, 12);
        var deActividad = PlantillaRequisitos.ParaActividad(catalogo);
        Requisito(deActividad, _aptitud, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Clear();
        _plantillas.Plantillas.AddRange([delCentro, deActividad]);
        Dar(_persona, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        var otro = OtroContratoDelCentro();
        var actividad = ActividadContrato.Anadir(otro, catalogo, _usuario, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
        _contratos.ListaActividades.Add(actividad);
        return (otro, actividad);
    }
}
