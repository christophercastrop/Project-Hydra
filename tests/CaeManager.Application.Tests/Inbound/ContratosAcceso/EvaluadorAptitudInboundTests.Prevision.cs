using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public partial class EvaluadorAptitudInboundTests
{
    private static readonly DateOnly Inicio = new(2026, 11, 17);

    private sealed class TenantPrevision : ITenantActual
    {
        public Guid? TenantId { get; set; } = Guid.NewGuid();
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == concedida);
    }

    [Fact]
    public async Task Prevision_incluye_la_actividad_que_empieza_manana_sin_afectar_a_la_aptitud_de_hoy()
    {
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        var carne = Tipo("Carné de montador", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios,
            SensibilidadDocumental.DatosPersonales);
        Requisito(plantilla, carne, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla);
        PilarAcreditada();
        _contratos.ListaActividades.Add(ActividadDelContrato(actividad, "empieza mañana"));

        var resultado = (await Prever(7))!;

        resultado.ConAptitudHoy.Should().Be(1);
        resultado.PrimerasPerdidas.Should().Equal(new PerdidaAccesoInboundDto(Inicio.AddDays(1), 0, 1));
        resultado.Prioridades.Should().Equal(new PrioridadPrevisionInboundDto(_contrato.EmpresaContratistaId,
            Inicio.AddDays(1), AccionPrevisionInbound.RevisarRequisitos, 1, 1));
    }

    private async Task<PrevisionAccesoInboundDto?> Prever(int dias, bool linea = true,
        AlcanceDatosServiceFalso? cartera = null, IAutorizacionInbound? puerta = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerPrevisionAccesoInboundQueryHandler(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            cartera ?? new AlcanceDatosServiceFalso(), puerta ?? new AutorizacionInboundQuePermite(),
            new MediatorFalso { Respuesta = linea }, new InvalidadorAlcanceInerte(),
            new TenantPrevision(), new CurrentUserServiceFalso(_usuario));
        return await handler.Handle(new(_centro, dias), default);
    }

    [Fact]
    public async Task Prevision_advierte_de_la_continuidad_sin_confirmar_solo_para_el_periodo_y_la_cartera_consultados()
    {
        var pilar = PilarAcreditada();
        _contrato.Actualizar(Inicio.AddDays(1), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        var futuro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), Inicio.AddDays(2), null, null);
        futuro.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(futuro);
        Dar(pilar, "Pilar", _formacion, Inicio, contrato: futuro);
        Dar(pilar, "Pilar", _aptitud, Inicio, ConclusionAptitud.Apto, futuro);
        (await Prever(1))!.HayAltasProgramadasSinValorar.Should().BeFalse();
        var resultado = (await Prever(2))!;
        resultado.HayAltasProgramadasSinValorar.Should().BeTrue();
        resultado.PrimerasPerdidas.Should().Equal(new PerdidaAccesoInboundDto(Inicio.AddDays(2), 1, 0));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [], centroIdsVisibles: [_centro]);
        var acotada = (await Prever(2, cartera: cartera))!;
        acotada.HayAltasProgramadasSinValorar.Should().BeFalse();
        acotada.ConAptitudHoy.Should().Be(0);
    }

    [Fact]
    public async Task Prevision_distingue_el_fin_de_una_Empresa_del_ultimo_dia_de_acceso_al_Centro()
    {
        var pilar = PilarAcreditada();
        var otro = OtroContratoDelCentro();
        Dar(pilar, "Pilar", _formacion, Inicio, contrato: otro);
        Dar(pilar, "Pilar", _aptitud, Inicio, ConclusionAptitud.Apto, otro);
        _contrato.Actualizar(Inicio, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        otro.Actualizar(Inicio.AddDays(2), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);

        var resultado = (await Prever(5))!;
        resultado.ConAptitudHoy.Should().Be(1);
        resultado.PrimerasPerdidas.Should().Equal(new PerdidaAccesoInboundDto(Inicio.AddDays(3), 1, 0));
        resultado.Empresas.Should().HaveCount(2);
        resultado.Prioridades.Should().Equal(
            new PrioridadPrevisionInboundDto(_contrato.EmpresaContratistaId, Inicio.AddDays(1), AccionPrevisionInbound.RevisarVinculo, 1, 0),
            new PrioridadPrevisionInboundDto(otro.EmpresaContratistaId, Inicio.AddDays(3), AccionPrevisionInbound.RevisarVinculo, 1, 1));
        resultado.Empresas.Single(e => e.EmpresaContratistaId == _contrato.EmpresaContratistaId)
            .PrimerasPerdidas.Should().Equal(new PerdidaAccesoInboundDto(Inicio.AddDays(1), 1, 0));
        resultado.Empresas.Single(e => e.EmpresaContratistaId == otro.EmpresaContratistaId)
            .PrimerasPerdidas.Should().Equal(resultado.PrimerasPerdidas);
    }

    [Fact]
    public async Task Prevision_no_descuenta_a_quien_esta_en_regla_en_uno_de_sus_contratos()
    {
        var pilar = PilarAcreditada();
        (await Prever(1))!.ConAptitudHoy.Should().Be(1, "control");
        _contratos.SembrarAsignacion(OtroContratoDelCentro(), _tenantContratista, pilar);

        (await Prever(1))!.ConAptitudHoy.Should().Be(1);
    }

    [Fact]
    public async Task Prevision_respeta_el_ultimo_dia_de_tolerancia_y_cuenta_solo_la_primera_perdida()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, Inicio.AddYears(-1).AddDays(-7));
        Dar(pilar, "Pilar", _aptitud, Inicio, ConclusionAptitud.Apto);
        _contrato.Actualizar(Inicio.AddDays(10), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        (await Prever(8))!.PrimerasPerdidas.Should().BeEmpty();
        var resultado = (await Prever(15))!;
        resultado.ConAptitudHoy.Should().Be(1);
        resultado.PrimerasPerdidas.Should().Equal(new PerdidaAccesoInboundDto(Inicio.AddDays(9), 0, 1));
    }

    [Fact]
    public async Task Prevision_no_revela_por_diferencia_la_fecha_de_salud_y_excluye_a_quien_ya_esta_bloqueado()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, Inicio);
        Dar(pilar, "Pilar", _aptitud, Inicio.AddYears(-1), ConclusionAptitud.Apto);
        Dar(Guid.NewGuid(), "Iván", _formacion, Inicio);
        foreach (var dias in new[] { 1, 7, 30 })
        {
            var resultado = (await Prever(dias))!;
            resultado.ConAptitudHoy.Should().Be(1);
            resultado.PrimerasPerdidas.Should().BeEmpty();
            resultado.Empresas.Single().PrimerasPerdidas.Should().BeEmpty();
            resultado.Prioridades.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Prevision_avisa_cuando_deja_de_tener_un_contrato_en_regla_no_cuando_falla_el_primero()
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, Inicio.AddYears(-1).AddDays(-15));
        Dar(pilar, "Pilar", _aptitud, Inicio, ConclusionAptitud.Apto);
        var otro = OtroContratoDelCentro();
        Dar(pilar, "Pilar", _formacion, Inicio.AddYears(-1).AddDays(-13), contrato: otro);
        Dar(pilar, "Pilar", _aptitud, Inicio, ConclusionAptitud.Apto, otro);

        (await Prever(2))!.PrimerasPerdidas.Should().BeEmpty("mañana falla en el primero, pero sigue en regla en el otro");
        var resultado = (await Prever(4))!;
        resultado.PrimerasPerdidas.Should().Equal(new PerdidaAccesoInboundDto(Inicio.AddDays(3), 0, 1));
        resultado.Empresas.Should().HaveCount(2);
        resultado.Empresas.Should().OnlyContain(e => e.PrimerasPerdidas.Count == 1);
        resultado.Prioridades.Should().BeEquivalentTo(new[] { _contrato, otro }.Select(c => new PrioridadPrevisionInboundDto(
            c.EmpresaContratistaId, Inicio.AddDays(3), AccionPrevisionInbound.RevisarRequisitos, 1, 1)));
    }

    [Theory]
    [InlineData("sin certificado")]
    [InlineData("caducado")]
    [InlineData("vigente")]
    public async Task Prevision_no_cuenta_como_relevo_un_contrato_al_que_hoy_ya_le_falta_el_certificado(string certificado)
    {
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, Inicio.AddYears(-1).AddDays(-13));
        Dar(pilar, "Pilar", _aptitud, Inicio, ConclusionAptitud.Apto);
        var otro = OtroContratoDelCentro();
        Dar(pilar, "Pilar", _formacion, Inicio, contrato: otro);
        if (certificado != "sin certificado")
            Dar(pilar, "Pilar", _aptitud, certificado == "vigente" ? Inicio : Inicio.AddYears(-2), ConclusionAptitud.Apto, otro);

        var resultado = (await Prever(7))!;

        resultado.ConAptitudHoy.Should().Be(1);
        resultado.PrimerasPerdidas.Should().Equal(certificado == "vigente" ? [] : [new PerdidaAccesoInboundDto(Inicio.AddDays(3), 0, 1)]);
        resultado.Prioridades.Should().Equal(certificado == "vigente" ? [] : [new PrioridadPrevisionInboundDto(
            _contrato.EmpresaContratistaId, Inicio.AddDays(3), AccionPrevisionInbound.RevisarRequisitos, 1, 1)]);
    }

    [Fact]
    public async Task Prevision_pide_revisar_requisitos_y_no_el_vinculo_donde_solo_faltan_documentos()
    {
        var pilar = PilarAcreditada();
        var otro = OtroContratoDelCentro();
        _contratos.SembrarAsignacion(otro, _tenantContratista, pilar);
        _contrato.Actualizar(Inicio.AddDays(1), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);

        (await Prever(3))!.Prioridades.Select(p => (p.EmpresaContratistaId, p.Dia, p.Accion)).Should().BeEquivalentTo(new[]
        {
            (_contrato.EmpresaContratistaId, Inicio.AddDays(2), AccionPrevisionInbound.RevisarVinculo),
            (otro.EmpresaContratistaId, Inicio.AddDays(2), AccionPrevisionInbound.RevisarRequisitos),
        });
    }

    [Fact]
    public async Task Prevision_prioriza_el_mayor_impacto_si_el_plazo_es_el_mismo()
    {
        PilarAcreditada();
        var otro = OtroContratoDelCentro();
        foreach (var persona in new[] { Guid.NewGuid(), Guid.NewGuid() })
        {
            Dar(persona, "Alex", _formacion, Inicio, contrato: otro);
            Dar(persona, "Alex", _aptitud, Inicio, ConclusionAptitud.Apto, otro);
        }
        _contrato.Actualizar(Inicio, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        otro.Actualizar(Inicio, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);

        var resultado = (await Prever(2))!;
        resultado.Prioridades.Select(p => p.AfectadosEnElCentro).Should().Equal(2, 1);
    }

    [Fact]
    public async Task Prevision_descarta_el_resultado_si_cambia_la_cartera_durante_el_calculo()
    {
        PilarAcreditada();
        var empresas = new List<Guid> { _cliente };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: empresas, centroIdsVisibles: [_centro]);
        _contratos.AlLeerAsignaciones = _ => empresas.Clear();
        (await Prever(7, cartera: cartera)).Should().BeNull();
        empresas.Should().BeEmpty();
    }

    [Fact]
    public async Task Prevision_exige_linea_cartera_Centro_y_capacidades_y_limita_el_periodo()
    {
        PilarAcreditada();
        (await Prever(0)).Should().BeNull();
        (await Prever(367)).Should().BeNull();
        (await Prever(5, linea: false)).Should().BeNull();
        (await Prever(5, puerta: new AutorizacionInboundSoloCon(CapacidadInbound.ValidarInbound))).Should().BeNull();
        (await Prever(5, puerta: new AutorizacionInboundSoloCon(CapacidadInbound.GestionarInbound))).Should().BeNull();
        (await Prever(5, cartera: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []))).Should().BeNull();
        _contratos.CentrosDeBaja.Add(_centro);
        (await Prever(5)).Should().BeNull();
    }
}
