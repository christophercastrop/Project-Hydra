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
    }

    private async Task<PrevisionAccesoInboundDto?> Prever(int dias, bool linea = true,
        AlcanceDatosServiceFalso? cartera = null, IAutorizacionInbound? puerta = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerPrevisionAccesoInboundQueryHandler(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            cartera ?? new AlcanceDatosServiceFalso(), puerta ?? new AutorizacionInboundQuePermite(),
            new MediatorFalso { Respuesta = linea }, new InvalidadorAlcanceInerte());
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
        resultado.Empresas.Single(e => e.EmpresaContratistaId == _contrato.EmpresaContratistaId)
            .PrimerasPerdidas.Should().Equal(new PerdidaAccesoInboundDto(Inicio.AddDays(1), 1, 0));
        resultado.Empresas.Single(e => e.EmpresaContratistaId == otro.EmpresaContratistaId)
            .PrimerasPerdidas.Should().Equal(resultado.PrimerasPerdidas);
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
        }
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
