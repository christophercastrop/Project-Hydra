using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.Requisitos;

/// <summary>
/// Qué plantillas alcanzan a un contrato de acceso tiene una sola definición (<see cref="PlantillasQueAlcanzanContrato"/>), y la
/// comparten el recuento de usos, los ajustes de requisito y el «No aplica» (<see cref="PlantillasQueAlcanzanContrato.FiltrarAsync"/>)
/// y la resolución por capas de la aptitud (<see cref="ValoradorRequisitoInbound.ExigidosAsync"/>). Cada caso de borde comprueba
/// el resultado esperado de cada lectura, porque un cambio en el criterio compartido las movería a la vez. Las
/// Actividades de los casos compartidos cuentan hoy. El caso de la Actividad cerrada comprueba la diferencia entre ambos
/// consumidores cuando ya pasó su último día. Los datos son ficticios.
/// </summary>
public class PlantillasQueAlcanzanContratoTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Hoy = new(2026, 11, 17);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _formacion;
    private readonly ActividadCatalogo _soldadura = new("soldadura-criterio-unico", "Soldadura");
    private readonly RiesgoCatalogo _altura = RiesgoCatalogo.Nuevo("trabajos-en-altura-criterio-unico", "Trabajos en altura");

    public PlantillasQueAlcanzanContratoTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratos.ListaContratos.Add(_contrato);
        _formacion = new TipoDocumento("Formación en trabajos en caliente", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        _formacion.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        _tipos.ListaTiposDocumento.Add(_formacion);
    }

    [Fact]
    public void El_pendiente_vencido_sigue_abierto_y_puede_confirmarse_y_renovarse()
    {
        var centro = Guid.NewGuid();
        var pendiente = ContratoAcceso.Crear(_cliente, centro, Guid.NewGuid(), Hoy.AddDays(-10), Hoy.AddDays(-1),
            null, pendienteDeConfirmar: true);
        _contratos.ListaContratos.Add(pendiente);
        var plantilla = PlantillaRequisitos.ParaCentro(centro);

        pendiente.EstaAbierto.Should().BeTrue();
        ContratosDePlantilla.Abiertos(_contratos, plantilla, Hoy).Single().Id.Should().Be(pendiente.Id);
        pendiente.ConfirmarPorTenantContratista();
        pendiente.Renovar(Hoy.AddDays(10), _usuario, Ahora.UtcDateTime);
        pendiente.EstaAbierto.Should().BeTrue();
    }

    [Fact]
    public void La_edicion_general_cuenta_una_vez_cada_contrato_con_algun_vinculo_vigente()
    {
        var otro = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), Guid.NewGuid(), Hoy, null, null);
        _contratos.ListaContratos.Add(otro);
        var actividad = ConActividad(_contrato, PlantillaRequisitos.ParaActividad(_soldadura));
        _contratos.ListaActividades.Single().Cerrar(_contrato, Hoy, "Fin del tramo", _usuario, Ahora.UtcDateTime);
        // Aislar el límite antes de añadir otro tramo que también alcance al contrato.
        ContratosDePlantilla.Abiertos(_contratos, actividad, Hoy).Single().Id.Should().Be(_contrato.Id);
        ContratosDePlantilla.Abiertos(_contratos, actividad, Hoy.AddDays(1)).Should().BeEmpty();
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy.AddDays(1), Hoy));
        var anulada = ActividadContrato.Anadir(otro, _soldadura, _usuario, Hoy.AddDays(1), Hoy);
        anulada.Anular(otro, "Error de alta", _usuario, Ahora.UtcDateTime);
        _contratos.ListaActividades.Add(anulada);
        var riesgo = ConRiesgo(_contrato, PlantillaRequisitos.ParaRiesgo(_altura), validado: true);
        ConRiesgo(otro, riesgo, validado: false);

        var abiertos = ContratosDePlantilla.AbiertosDelTenant(_contratos, Hoy).ToList();
        var porActividad = abiertos.Where(c => _contratos.ListaActividades.Any(a => a.ContratoAccesoId == c.Id
            && a.ActividadId == actividad.ActividadId && !a.EstaAnulada && (a.VigenteHasta == null || a.VigenteHasta >= Hoy)));
        var porRiesgo = abiertos.Where(c => _contratos.ListaRiesgos.Any(r => r.ContratoAccesoId == c.Id
            && r.Validado && r.RiesgoId == riesgo.RiesgoId));

        ContratosDePlantilla.Abiertos(_contratos, actividad, Hoy).ToList().Should().Equal(porActividad);
        ContratosDePlantilla.Abiertos(_contratos, riesgo, Hoy).ToList().Should().Equal(porRiesgo);
    }

    [Fact]
    public void La_suspension_y_el_ultimo_dia_del_contrato_aun_impiden_perder_el_N1()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _contrato.Suspender();
        ContratosDePlantilla.Abiertos(_contratos, plantilla, Hoy).Any().Should().BeTrue();

        _contrato.Finalizar(Hoy, Hoy);
        ContratosDePlantilla.Abiertos(_contratos, plantilla, Hoy).Any().Should().BeTrue();
        ContratosDePlantilla.Abiertos(_contratos, plantilla, Hoy.AddDays(1)).Any().Should().BeFalse();
    }

    // Mata, en los dos consumidores a la vez: quitar de Filtrar la rama del Centro, la del Cliente empresarial, la de Actividad o
    // la de riesgo, o negar su comparación o su Contains. En la aptitud, además, «DeCentro», «ExigenciasClienteEmpresarial»,
    // «PorActividad» o «PorRiesgo» «=> false» en Alcanza.
    [Theory]
    [InlineData("de su Centro")]
    [InlineData("de las exigencias de su Cliente empresarial")]
    [InlineData("de una de sus Actividades")]
    [InlineData("de uno de sus riesgos Validados")]
    public async Task Una_plantilla_que_alcanza_al_contrato_le_alcanza_en_los_ajustes_y_en_la_aptitud(string caso)
    {
        var plantilla = caso switch
        {
            "de su Centro" => PlantillaRequisitos.ParaCentro(_centro),
            "de las exigencias de su Cliente empresarial" => PlantillaRequisitos.ParaExigenciasDe(_cliente),
            "de una de sus Actividades" => ConActividad(_contrato, PlantillaRequisitos.ParaActividad(_soldadura)),
            _ => ConRiesgo(_contrato, PlantillaRequisitos.ParaRiesgo(_altura), validado: true),
        };
        Con(plantilla);

        var (ajustes, aptitud) = await AlcanzaAlContrato(plantilla);

        ajustes.Should().BeTrue("los ajustes y el «No aplica» la ven alcanzar al contrato");
        aptitud.Should().BeTrue("la aptitud le pide sus requisitos al contrato");
        ContratosDePlantilla.Abiertos(_contratos, plantilla, Hoy).Single().Id.Should().Be(_contrato.Id,
            "retirar la plantilla con un N1 afectaría al mismo contrato");
    }

    // Mata: «p.CentroId == centroId» a «!=» o quitado (otro Centro); quitar la comparación del Cliente empresarial (otro
    // Cliente empresarial); quitar el Contains de Actividad o de riesgo (Actividad o riesgo que el contrato no tiene); quitar
    // «r.Validado» en FiltrarAsync o en la lectura de riesgos de la aptitud (riesgo sin validar; cada consumidor lee los suyos).
    [Theory]
    [InlineData("de otro Centro")]
    [InlineData("de las exigencias de otro Cliente empresarial")]
    [InlineData("de una Actividad que el contrato no tiene")]
    [InlineData("de un puesto individual")]
    [InlineData("de un riesgo del contrato sin validar")]
    [InlineData("de un riesgo que el contrato no tiene")]
    public async Task Una_plantilla_ajena_al_contrato_no_le_alcanza_ni_en_los_ajustes_ni_en_la_aptitud(string caso)
    {
        var plantilla = caso switch
        {
            "de otro Centro" => PlantillaRequisitos.ParaCentro(Guid.NewGuid()),
            "de las exigencias de otro Cliente empresarial" => PlantillaRequisitos.ParaExigenciasDe(Guid.NewGuid()),
            "de una Actividad que el contrato no tiene" => PlantillaRequisitos.ParaActividad(_soldadura),
            "de un puesto individual" => PlantillaRequisitos.ParaPuesto(PuestoCatalogo.Nuevo("montaje", "Montaje")),
            "de un riesgo del contrato sin validar" => ConRiesgo(_contrato, PlantillaRequisitos.ParaRiesgo(_altura), validado: false),
            _ => PlantillaRequisitos.ParaRiesgo(_altura),
        };
        Con(plantilla);

        var (ajustes, aptitud) = await AlcanzaAlContrato(plantilla);

        ajustes.Should().BeFalse();
        aptitud.Should().BeFalse();
        if (plantilla.Tipo != TipoPlantillaRequisitos.PorPuesto)
            ContratosDePlantilla.Abiertos(_contratos, plantilla, Hoy).Any().Should().BeFalse();
    }

    // Mata: quitar «p.Activa» de Filtrar. Una plantilla retirada de cada tipo, que sin retirar alcanzaría al contrato.
    [Theory]
    [InlineData(TipoPlantillaRequisitos.DeCentro)]
    [InlineData(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial)]
    [InlineData(TipoPlantillaRequisitos.PorActividad)]
    [InlineData(TipoPlantillaRequisitos.PorRiesgo)]
    public async Task Una_plantilla_retirada_no_alcanza_ni_en_los_ajustes_ni_en_la_aptitud(TipoPlantillaRequisitos tipo)
    {
        var plantilla = tipo switch
        {
            TipoPlantillaRequisitos.DeCentro => PlantillaRequisitos.ParaCentro(_centro),
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial => PlantillaRequisitos.ParaExigenciasDe(_cliente),
            TipoPlantillaRequisitos.PorActividad => ConActividad(_contrato, PlantillaRequisitos.ParaActividad(_soldadura)),
            _ => ConRiesgo(_contrato, PlantillaRequisitos.ParaRiesgo(_altura), validado: true),
        };
        Con(plantilla);
        plantilla.Retirar();

        var (ajustes, aptitud) = await AlcanzaAlContrato(plantilla);

        ajustes.Should().BeFalse();
        aptitud.Should().BeFalse();
    }

    // Mata, en el reparto de la aptitud entre los contratos del Centro: «ExigenciasClienteEmpresarial => true»,
    // «PorActividad => true» y «PorRiesgo => true» en Alcanza (la plantilla la trae otro contrato y la lectura conjunta la
    // devuelve). Que el otro contrato sí la reciba descarta que el caso pase en vacío. El de otro Cliente empresarial en el mismo
    // Centro es hoy irrepresentable en la base de datos (FK del contrato contra el Centro), pero el reparto lo sigue filtrando.
    [Theory]
    [InlineData("las exigencias de su Cliente empresarial")]
    [InlineData("una de sus Actividades")]
    [InlineData("uno de sus riesgos Validados")]
    public async Task Una_plantilla_que_solo_alcanza_a_otro_contrato_del_Centro_no_alcanza_a_este(string caso)
    {
        var otroCliente = caso == "las exigencias de su Cliente empresarial" ? Guid.NewGuid() : _cliente;
        var otro = ContratoAcceso.Crear(otroCliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratos.ListaContratos.Add(otro);
        var plantilla = caso switch
        {
            "las exigencias de su Cliente empresarial" => PlantillaRequisitos.ParaExigenciasDe(otroCliente),
            "una de sus Actividades" => ConActividad(otro, PlantillaRequisitos.ParaActividad(_soldadura)),
            _ => ConRiesgo(otro, PlantillaRequisitos.ParaRiesgo(_altura), validado: true),
        };
        Con(plantilla);

        var (ajustes, aptitud) = await AlcanzaAlContrato(plantilla, otro);

        ajustes.Should().BeFalse();
        aptitud.Should().BeFalse();
        (await Exigencias(otro)).Pedidos(otro.Id, null, EntidadRequisito.Trabajador, null)
            .Should().ContainSingle("al otro contrato sí le alcanza").Which.TipoDocumentoId.Should().Be(_formacion.Id);
    }

    [Fact]
    public async Task Una_Actividad_cuyo_ultimo_dia_ya_paso_conserva_su_plantilla_para_los_ajustes()
    {
        var plantilla = ConActividad(_contrato, PlantillaRequisitos.ParaActividad(_soldadura));
        var ayer = Hoy.AddDays(-1);
        _contratos.ListaActividades.Single().Cerrar(_contrato, ayer, "Fin de los trabajos", _usuario, Ahora.AddDays(-1).UtcDateTime);
        Con(plantilla);

        var (ajustes, aptitud) = await AlcanzaAlContrato(plantilla);

        ajustes.Should().BeTrue("los ajustes y el «No aplica» siguen viendo la plantilla");
        aptitud.Should().BeFalse("el requisito solo se pide hasta el último día de la Actividad");
    }

    [Fact]
    public async Task El_uso_por_contrato_respeta_la_cartera_y_Q25_y_solo_cuenta_una_vez_cada_plantilla_aplicable()
    {
        var otro = ContratoAcceso.Crear(_cliente, Guid.NewGuid(), Guid.NewGuid(), Hoy, null, null);
        var ajeno = ContratoAcceso.Crear(Guid.NewGuid(), _centro, _contrato.EmpresaContratistaId, Hoy, null, null);
        _contratos.ListaContratos.AddRange([otro, ajeno]);
        var actividad = ConActividad(_contrato, PlantillaRequisitos.ParaActividad(_soldadura));
        _contratos.ListaActividades.Single().Cerrar(_contrato, Hoy.AddDays(-1), "Fin del tramo", _usuario, Ahora.AddDays(-1).UtcDateTime);
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy, Hoy));
        var anulada = ActividadContrato.Anadir(otro, _soldadura, _usuario, Hoy.AddDays(1), Hoy);
        anulada.Anular(otro, "Error de alta", _usuario, Ahora.UtcDateTime);
        _contratos.ListaActividades.Add(anulada);
        var riesgo = ConRiesgo(_contrato, PlantillaRequisitos.ParaRiesgo(_altura), validado: true);
        ConRiesgo(otro, riesgo, validado: false);
        ConRiesgo(ajeno, riesgo, validado: true);
        var centro = PlantillaRequisitos.ParaCentro(_centro);
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        var resumenes = new[] { centro, exigencias, actividad, riesgo }.Select(p => new PlantillaRequisitosResumenDto(
            p.Id, p.Tipo, PlantillaRequisitosAutorizacion.ReferenciaDe(p), p.Activa, 0, p.Version)).ToList();
        // Una plantilla retirada del mismo Centro no alcanza a ningún contrato.
        var retirada = resumenes[0] with { Id = Guid.NewGuid(), Activa = false };
        var consulta = new ObtenerContratosAccesoQuery { Plantillas = [.. resumenes, retirada] };
        ObtenerContratosAccesoQueryHandler Handler(AlcanceDatosServiceFalso alcance) => new(
            _contratos, alcance, new PoliticaNotaInternaFalsa(false), new AutorizacionInboundQuePermite(),
            ContarAsignacionesPendientesQueryTests.RecuentoParaPruebas());

        var visibles = await Handler(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], empresaIdsVisibles: [])).Handle(consulta, CancellationToken.None);
        // Q25, opción B (la Asignación de Operación Inbound del Tenant entero, sin Asignación de Cartera, ve todos los contratos),
        // tal como la entrega el alcance: sin lista de Clientes empresariales. Que AlcanceDatosService la entregue así no lo fija
        // este test.
        var todoElTenant = await Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: true)).Handle(consulta, CancellationToken.None);
        var portal = await Handler(new AlcanceDatosServiceFalso(ladoDeGestion: false)).Handle(consulta, CancellationToken.None);

        visibles.Select(c => c.Id).Should().BeEquivalentTo(new[] { _contrato.Id, otro.Id });
        visibles.Single(c => c.Id == _contrato.Id).PlantillaIds.Should().BeEquivalentTo(
            new[] { centro.Id, exigencias.Id, actividad.Id, riesgo.Id });
        visibles.Single(c => c.Id == otro.Id).PlantillaIds.Should().Equal(exigencias.Id);
        todoElTenant.Single(c => c.Id == ajeno.Id).PlantillaIds.Should().BeEquivalentTo(new[] { centro.Id, riesgo.Id });
        portal.Should().NotBeEmpty().And.OnlyContain(c => c.PlantillaIds == null, "fuera del lado de gestión el uso es «sin dato», no cero");
    }

    // ── Apoyo ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Si la plantilla alcanza a <c>_contrato</c> en cada consumidor: en los ajustes, si <see cref="PlantillasQueAlcanzanContrato.FiltrarAsync"/>
    /// la devuelve; en la aptitud, si la resolución por capas del Centro, con <c>_contrato</c> y <paramref name="otros"/>, le pide
    /// su único requisito.
    /// </summary>
    private async Task<(bool Ajustes, bool Aptitud)> AlcanzaAlContrato(PlantillaRequisitos plantilla, params ContratoAcceso[] otros)
    {
        var filtradas = await PlantillasQueAlcanzanContrato.FiltrarAsync(
            _plantillasConsulta.PlantillasRequisitos, _contratos, _contrato, CancellationToken.None);
        var ajustes = filtradas.Any(p => p.Id == plantilla.Id);
        var pedidos = (await Exigencias(otros)).Pedidos(_contrato.Id, null, EntidadRequisito.Trabajador, null);
        var aptitud = pedidos.Any(r => r.TipoDocumentoId == _formacion.Id);
        return (ajustes, aptitud);
    }

    private Task<ExigenciasDelCentro> Exigencias(params ContratoAcceso[] otros) =>
        ValoradorRequisitoInbound.ExigidosAsync(
            _contratos, _plantillasConsulta, _tipos, _centro, [_contrato, .. otros], Hoy, ignorarInicioDelContrato: false,
            CancellationToken.None);

    private PlantillaRequisitos ConActividad(ContratoAcceso contrato, PlantillaRequisitos plantilla)
    {
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(contrato.Id, _soldadura, _usuario));
        return plantilla;
    }

    private PlantillaRequisitos ConRiesgo(ContratoAcceso contrato, PlantillaRequisitos plantilla, bool validado)
    {
        var riesgo = RiesgoContrato.Proponer(contrato.Id, _altura, _usuario);
        if (validado)
            riesgo.Validar(_usuario, Ahora.UtcDateTime);
        _contratos.ListaRiesgos.Add(riesgo);
        return plantilla;
    }

    // Un requisito de Trabajador que bloquea el acceso: N2 de convenio o, en la plantilla de exigencias del Cliente empresarial,
    // una exigencia N3.
    private void Con(PlantillaRequisitos plantilla)
    {
        var exigencia = plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial;
        plantilla.AnadirRequisito(
            _formacion,
            exigencia ? null : new RequisitoBase("criterio-unico-convenio", "Base convenio", "Convenio", NivelExigencia.N2),
            new AtributosRequisito(
                exigencia ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.Convenio, ModoVigenciaRequisito.Fija, 12, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        _plantillas.Plantillas.Add(plantilla);
    }
}
