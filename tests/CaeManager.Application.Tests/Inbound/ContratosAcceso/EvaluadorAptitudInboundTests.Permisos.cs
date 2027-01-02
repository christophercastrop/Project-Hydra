using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public partial class EvaluadorAptitudInboundTests
{
    [Fact]
    public async Task La_previa_documental_exige_cada_nivel_de_la_actividad_y_no_extiende_la_tolerancia_del_Centro()
    {
        var dia = new DateOnly(2026, 11, 17);
        var actividad = new ActividadCatalogo("montaje", "Montaje");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        var curso = Tipo("Curso", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.FormacionPrl,
            SensibilidadDocumental.DatosPersonales);
        var entrega = Tipo("Entrega", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.InformacionYEpi,
            SensibilidadDocumental.DatosPersonales);
        var formacion = Requisito(plantilla, curso, ModoVigenciaRequisito.Fija, 12);
        var epi = Requisito(plantilla, entrega, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(plantilla);
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, actividad, _usuario));
        var pilar = PilarAcreditada();
        var participacion = _contrato.Participaciones.Single().Id;
        var mapa = new SimulacionDocumentalPermiso(actividad.Id, TipoPermisoTrabajo.EnAltura, [formacion.Id], [epi.Id]);
        var evaluador = new EvaluadorAptitudInbound(_contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso());
        async Task<ResultadoSimulacionPermiso?> Simular(SimulacionDocumentalPermiso propuesta, Guid? vinculo = null) =>
            (await evaluador.EvaluarAsync(_centro, pilar, default, dia: dia,
                permisos: [new(_contrato.Id, vinculo ?? participacion, pilar, propuesta)])).DocumentosPermisos.Values.SingleOrDefault();

        Dar(pilar, "Pilar", curso, dia.AddMonths(-1));
        Dar(pilar, "Pilar", entrega, dia.AddYears(-1).AddDays(-2));
        (await Evaluar(pilar)).Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.EnTolerancia);
        (await Simular(mapa)).Should().Be(new ResultadoSimulacionPermiso(mapa.Tipo,
            EstadoDocumentalPermiso.VigenteHoy, EstadoDocumentalPermiso.Pendiente));
        Dar(pilar, "Pilar", entrega, dia.AddMonths(-1));
        (await Simular(mapa))!.EntregaEpi.Should().Be(EstadoDocumentalPermiso.VigenteHoy);
        (await Simular(mapa with { ActividadId = Guid.NewGuid() }))!.EntregaEpi.Should().Be(EstadoDocumentalPermiso.RevisarSeleccion);
        (await Simular(mapa with { EntregaEpi = [] }))!.EntregaEpi.Should().Be(EstadoDocumentalPermiso.SinConfigurar);
        (await Simular(mapa with { Formacion = [epi.Id], EntregaEpi = [formacion.Id] }))!.Formacion.Should().Be(EstadoDocumentalPermiso.RevisarSeleccion);
        (await Simular(mapa with { Formacion = [formacion.Id, Guid.NewGuid()] }))!.Formacion.Should().Be(EstadoDocumentalPermiso.RevisarSeleccion);
        (await Simular(mapa with { Formacion = [epi.Id] })).Should().BeNull();
        (await Simular(mapa, Guid.NewGuid())).Should().BeNull();
        _evidencias.RemoveAll(e => e.TipoDocumentoId == entrega.Id);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(curso, epi));
        (await Simular(mapa))!.EntregaEpi.Should().Be(EstadoDocumentalPermiso.RevisarSeleccion);
    }

    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, EstadoAptitudInbound.Apto, EstadoDocumentalPermiso.VigenteHoy)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, EstadoAptitudInbound.NoApto, EstadoDocumentalPermiso.Pendiente)]
    public async Task El_permiso_cuenta_un_documento_especifico_desde_la_misma_fecha_que_la_aptitud(
        AmbitoDocumentoRequisito ambito, EstadoAptitudInbound aptitud, EstadoDocumentalPermiso permiso)
    {
        var dia = new DateOnly(2026, 11, 17);
        var actividad = new ActividadCatalogo("montaje", "Montaje");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        var curso = Tipo("Curso", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.FormacionPrl,
            SensibilidadDocumental.DatosPersonales);
        var requisito = plantilla.AnadirRequisito(curso, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], ambito));
        _plantillas.Plantillas.Add(plantilla);
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, actividad, _usuario));
        var pilar = PilarAcreditada();
        Dar(pilar, "Pilar", curso, dia.AddMonths(-1));

        var resultado = await new EvaluadorAptitudInbound(_contratos, new EvidenciasQueryContextFalso(_evidencias),
            _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso()).EvaluarAsync(_centro, pilar, default, dia: dia,
            permisos: [new(_contrato.Id, _contrato.Participaciones.Single().Id, pilar,
                new SimulacionDocumentalPermiso(actividad.Id, TipoPermisoTrabajo.EnAltura, [requisito.Id], []))]);

        resultado.Trabajadores.Single().Dto.Estado.Should().Be(aptitud, "control: es lo que decide «Aptos hoy»");
        resultado.DocumentosPermisos.Values.Single().Formacion.Should().Be(permiso);
    }

    [Fact]
    public async Task El_permiso_exige_estar_Apto_en_su_contrato_aunque_se_pueda_entrar_por_otro()
    {
        var pilar = PilarAcreditada();
        var otro = OtroContratoDelCentro();
        bool Acredita(EvaluacionAptitudCentro resultado, ContratoAcceso contrato) => resultado.AcreditaParaPermiso(_centro, pilar,
            contrato.Id, contrato.Participaciones.Single().Id, contrato.EmpresaContratistaId, new DateOnly(2026, 11, 17));
        Acredita(await Evaluar(pilar), _contrato).Should().BeTrue("control");

        _contratos.SembrarAsignacion(otro, _tenantContratista, pilar);

        var resultado = await Evaluar(pilar);
        Acredita(resultado, _contrato).Should().BeTrue();
        Acredita(resultado, otro).Should().BeFalse("la identidad de otro contrato no acredita este");

        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        resultado = await Evaluar(pilar);
        resultado.Trabajadores.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto, "control: entra por el primero");
        Acredita(resultado, otro).Should().BeFalse("en este le falta el certificado");
        Dar(pilar, "Pilar Sanjuán Aznar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, otro);
        Acredita(await Evaluar(pilar), otro).Should().BeTrue();
    }

    [Fact]
    public async Task El_permiso_exige_que_la_identidad_corresponda_al_Trabajador_y_al_contrato()
    {
        var pilar = PilarAcreditada();
        var otro = OtroContratoDelCentro();
        Dar(pilar, "Pilar", _formacion, new DateOnly(2026, 6, 1), contrato: otro);
        Dar(pilar, "Pilar", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto, otro);
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván", _formacion, new DateOnly(2026, 6, 1));
        Dar(ivan, "Iván", _aptitud, new DateOnly(2026, 9, 1), ConclusionAptitud.Apto);

        var hoy = await Evaluar(null);
        var participacion = _contrato.Participaciones.Single();
        bool Acredita(EvaluacionAptitudCentro resultado) => resultado.AcreditaParaPermiso(
            _centro, pilar, _contrato.Id, participacion.Id, participacion.EmpresaContratistaId, HoyDelCentro);

        Acredita(hoy).Should().BeTrue("la presencia de otro Trabajador no impide acreditar a Pilar");
        // Cambia solo el valor bajo la clave de Pilar. Su estado en el contrato sigue siendo Apto.
        var identidades = hoy.Identidades.ToDictionary();
        identidades[(pilar, _contrato.Id)] = hoy.Identidades[(pilar, otro.Id)];
        Acredita(hoy with { Identidades = identidades }).Should().BeFalse("es Pilar en otro contrato");
        identidades[(pilar, _contrato.Id)] = hoy.Identidades[(ivan, _contrato.Id)];
        Acredita(hoy with { Identidades = identidades }).Should().BeFalse("es otra persona en el mismo contrato");

        var soloIvan = hoy.Trabajadores.Where(t => t.Dto.TrabajadorId == ivan).ToList();
        soloIvan.Single().Dto.Estado.Should().Be(EstadoAptitudInbound.Apto);
        Acredita(hoy with { Trabajadores = soloIvan }).Should().BeFalse("la aptitud de Iván no acredita a Pilar");
    }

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
