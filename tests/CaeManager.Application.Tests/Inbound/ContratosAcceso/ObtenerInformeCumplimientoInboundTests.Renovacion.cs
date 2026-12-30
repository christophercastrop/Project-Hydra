using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public partial class ObtenerInformeCumplimientoInboundTests
{
    private static readonly DateOnly HoyRenovacion = new(2026, 11, 17);

    private async Task<PrevisionRenovacionInboundDto?> Prever(DateOnly fin, bool linea = true,
        AlcanceDatosServiceFalso? cartera = null, IAutorizacionInbound? puerta = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerPrevisionRenovacionInboundQueryHandler(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            cartera ?? new AlcanceDatosServiceFalso(), puerta ?? new AutorizacionInboundQuePermite(),
            new MediatorFalso { Respuesta = linea }, new InvalidadorAlcanceInerte(), new UsuarioLecturaInboundFalso());
        return await handler.Handle(new(_contrato.Id, fin), default);
    }

    private sealed class CambioDeVinculo(Action cambiar) : IInvalidadorAlcance
    {
        public void Invalidar() => cambiar();
    }

    private async Task<PreviaAvisosVigenciaContratoDto?> AvisosDeVigencia(Guid? version = null, Action? alReleer = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerAvisosVigenciaContratoQueryHandler(_contratos, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new MediatorFalso { Respuesta = true },
            new CambioDeVinculo(alReleer ?? (() => { })), new UsuarioLecturaInboundFalso());
        return await handler.Handle(new(_contrato.Id, version ?? _contrato.Version), default);
    }

    [Fact]
    public async Task La_prevision_no_prolonga_la_Participacion_acotada_al_renovar_el_general()
    {
        var fin = HoyRenovacion.AddDays(10);
        var acotada = ContratoAcceso.Crear(_cliente, _centro.Id, _montajes.Id, HoyRenovacion.AddDays(-20),
            fin, null, general: true, periodo: new(HoyRenovacion.AddDays(-3), HoyRenovacion.AddDays(2)));
        acotada.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(acotada);
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = new ObtenerPrevisionRenovacionInboundQueryHandler(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite(),
            new MediatorFalso { Respuesta = true }, new InvalidadorAlcanceInerte(), new UsuarioLecturaInboundFalso());
        (await handler.Handle(new(acotada.Id, fin.AddDays(30)), default)).Should().BeNull();
    }

    [Fact]
    public async Task La_previa_de_renovacion_distingue_los_destinos_repetibles_y_caduca_al_ampliar_el_contrato()
    {
        _contrato.Actualizar(HoyRenovacion.AddDays(30), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        _contrato.AnadirParticipacion(Guid.NewGuid(), HoyRenovacion);
        var previa = (await AvisosDeVigencia())!;
        previa.Motivo.Should().Be(MotivoAvisoVigenciaContrato.Renovacion);
        previa.ParticipacionesSinDestino.Should().Be(1);
        previa.Propuestas.Select(p => p.Destino).Should().Equal(
            DestinoAvisoVigenciaContrato.EquipoDelCentro, DestinoAvisoVigenciaContrato.EmpresaParticipante);
        previa.Propuestas.Select(p => p.Clave).Should().OnlyHaveUniqueItems();
        (await AvisosDeVigencia())!.Propuestas.Should().Equal(previa.Propuestas);
        _contrato.Renovar(HoyRenovacion.AddMonths(6), _usuario, Ahora.UtcDateTime);
        (await AvisosDeVigencia(previa.Version)).Should().BeNull();
        (await AvisosDeVigencia()).Should().BeNull();
    }

    [Fact]
    public async Task Se_puede_recordar_el_vencimiento_de_un_contrato_suspendido_sin_reanudarlo()
    {
        _contrato.Actualizar(HoyRenovacion.AddDays(7), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        _contrato.Suspender();
        (await AvisosDeVigencia())!.Propuestas.Should().HaveCount(2);
        _contrato.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        _contrato.VigenteEn(HoyRenovacion).Should().BeFalse();
    }

    [Fact]
    public async Task El_cierre_anticipado_solo_propone_la_Empresa_vinculada_y_descarta_un_cambio_de_vinculo()
    {
        _contrato.Actualizar(HoyRenovacion.AddDays(10), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        var renovacion = (await AvisosDeVigencia())!;
        _contrato.Finalizar(HoyRenovacion, HoyRenovacion);
        var cierre = (await AvisosDeVigencia())!;
        cierre.Motivo.Should().Be(MotivoAvisoVigenciaContrato.CierreAnticipado);
        cierre.Propuestas.Should().ContainSingle().Which.ParticipacionId.Should().Be(_contrato.Participaciones.Single().Id);
        renovacion.Propuestas.Select(p => p.Clave).Should().NotContain(cierre.Propuestas.Single().Clave);
        (await AvisosDeVigencia(alReleer: () =>
            typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
                .SetValue(_contrato.Participaciones.Single(), Guid.NewGuid()))).Should().BeNull();
    }

    [Fact]
    public async Task La_renovacion_cuenta_las_asignaciones_confirmadas_aun_sin_documentos_y_recomprueba_la_cartera()
    {
        _contrato.Actualizar(HoyRenovacion, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());
        var fin = HoyRenovacion.AddMonths(1);
        var prevision = (await Prever(fin))!;
        prevision.Actual.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 0, 1));
        prevision.Proyectada.Recuento.Should().Be(prevision.Actual.Recuento);

        var visibles = new List<Guid> { _cliente };
        _contratos.AlLeerAsignaciones = _ => visibles.Clear();
        (await Prever(fin, cartera: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: visibles, centroIdsVisibles: [_centro.Id]))).Should().BeNull();
        visibles.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public async Task Prevision_renovacion_proyecta_vencimientos_sin_cambiar_el_contrato(int dias, bool sugerir)
    {
        var fin = HoyRenovacion.AddDays(dias);
        _contrato.Actualizar(fin, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        var version = _contrato.Version;
        var historial = _contrato.HistorialVigencia.Count;
        Dar(null, "Montajes", _seguro, HoyRenovacion, venc: fin.AddDays(1));
        var persona = Guid.NewGuid();
        Dar(persona, "Pilar", _formacion, HoyRenovacion);

        var resultado = await Prever(fin.AddDays(2));

        resultado!.SugerirRenovacion.Should().Be(sugerir);
        resultado.DiasHastaElFin.Should().Be(dias);
        resultado.Version.Should().Be(version);
        resultado.Actual.Recuento.Should().Be((await Consultar()).Total);
        resultado.Actual.Recuento.RequisitosEmpresaAlDia.Should().Be(1);
        resultado.Proyectada.Recuento.RequisitosEmpresaNoAlDia.Should().Be(1);
        resultado.Proyectada.Recuento.RequisitosTrabajadorNoAlDia.Should().Be(0);
        resultado.Proyectada.RequiereRevisionManual.Should().BeFalse();
        resultado.Proyectada.PendientesDesglosables.Should().ContainSingle()
            .Which.Should().Be(new PendienteRenovacionInboundDto(_seguro.Id, _seguro.Nombre, 1, 0));
        _contrato.FechaFin.Should().Be(fin);
        _contrato.Version.Should().Be(version);
        _contrato.HistorialVigencia.Should().HaveCount(historial);
    }

    [Fact]
    public async Task Prevision_renovacion_respeta_el_ultimo_dia_y_la_tolerancia_del_nivel()
    {
        _contrato.Actualizar(HoyRenovacion, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        var vence = HoyRenovacion.AddDays(14);
        Dar(null, "Montajes", _seguro, HoyRenovacion, venc: vence);
        Dar(Guid.NewGuid(), "Pilar", _formacion, vence.AddMonths(-12));
        (await Prever(vence))!.Proyectada.Recuento.TotalNoAlDia.Should().Be(0);
        (await Prever(vence.AddDays(15)))!.Proyectada.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 1, 0));
        (await Prever(vence.AddDays(16)))!.Proyectada.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 0, 1));
    }

    [Fact]
    public async Task Prevision_renovacion_no_permite_deducir_la_caducidad_de_una_aptitud_por_diferencia()
    {
        _contrato.Actualizar(HoyRenovacion, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        var vence = HoyRenovacion.AddDays(10);
        var persona = Guid.NewGuid();
        Dar(persona, "Pilar", _formacion, HoyRenovacion);
        Dar(persona, "Pilar", Aptitud(), vence.AddMonths(-12), conclusion: ConclusionAptitud.Apto);

        var antes = (await Prever(vence))!;
        var despues = (await Prever(vence.AddDays(1)))!;
        antes.Actual.RequiereRevisionManual.Should().BeTrue();
        antes.Actual.Recuento.Should().Be(new RecuentoCumplimientoInbound(0, 1, 1, 0));
        antes.Proyectada.Should().BeEquivalentTo(antes.Actual with { Fecha = vence });
        despues.Proyectada.Should().BeEquivalentTo(antes.Actual with { Fecha = vence.AddDays(1) });
    }

    [Fact]
    public async Task Prevision_renovacion_requiere_ampliacion_y_no_anticipa_la_reanudacion()
    {
        var fin = HoyRenovacion.AddDays(10);
        (await Prever(fin)).Should().BeNull();
        _contrato.Actualizar(fin, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        (await Prever(fin)).Should().BeNull();
        (await Prever(fin.AddDays(-1))).Should().BeNull();
        _contrato.Suspender();
        (await Prever(fin.AddDays(1))).Should().BeNull();
    }

    [Fact]
    public async Task Prevision_renovacion_exige_producto_capacidades_cartera_y_centro_vigente()
    {
        _contrato.Actualizar(HoyRenovacion, CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);
        var fin = HoyRenovacion.AddMonths(1);
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            (await Prever(fin)).Should().BeNull();
        (await Prever(fin, linea: false)).Should().BeNull();
        (await Prever(fin, puerta: new AutorizacionInboundSoloCon(CapacidadInbound.GestionarInbound))).Should().BeNull();
        (await Prever(fin, puerta: new AutorizacionInboundSoloCon(CapacidadInbound.ValidarInbound))).Should().BeNull();
        (await Prever(fin, cartera: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_cliente], centroIdsVisibles: []))).Should().BeNull();
        (await Prever(fin, cartera: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [], centroIdsVisibles: [_centro.Id]))).Should().BeNull();
        _contratos.CentrosDeBaja.Add(_centro.Id);
        (await Prever(fin)).Should().BeNull();
    }
}
