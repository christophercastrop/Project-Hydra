using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// B-11: la lectura de los requisitos de un contrato de acceso con su «No aplica» vigente. Enseña el mismo universo que Marcar
/// admite (<see cref="RequisitosNoAplicaDelContrato"/>) y, de cada «No aplica» vigente, lo que Editar necesita (Version incluida).
/// Fuera de la cartera, desde el portal o en otro Tenant responde nulo, como si el contrato no existiera. Los datos son ficticios.
/// </summary>
public class ObtenerRequisitosNoAplicaContratoQueryTests
{
    // Martes 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Hoy = new(2026, 11, 17);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _contratos = new();
    private readonly ContratosAccesoQueryContextFalso _contratosConsulta = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly ContratoAcceso _contrato;
    private readonly TipoDocumento _formacion;
    private readonly Documento _respaldo;
    private readonly ActividadCatalogo _soldadura = new("soldadura-b11l", "Soldadura");
    private readonly RiesgoCatalogo _altura = RiesgoCatalogo.Nuevo("trabajos-en-altura-b11l", "Trabajos en altura");

    public ObtenerRequisitosNoAplicaContratoQueryTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.Agregar(_contrato);
        _contratosConsulta.ListaContratos.Add(_contrato);

        _formacion = new TipoDocumento("Carné de operador de plataforma elevadora", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        _formacion.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        _tipos.ListaTiposDocumento.Add(_formacion);

        _respaldo = Documento.DeEmpresa(_cliente, Guid.NewGuid(), new DateOnly(2026, 11, 1), VigenciaDocumento.NoCaduca, "respaldo.pdf");
        _documentos.ListaDocumentos.Add(_respaldo);
    }

    // ── Universo ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Salen_los_requisitos_de_las_plantillas_que_alcanzan_al_contrato_y_no_los_ajenos_ni_los_retirados()
    {
        var deCentro = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var deCliente = Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente));
        var deActividad = Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));
        var deRiesgo = Requisito(ConRiesgo(PlantillaRequisitos.ParaRiesgo(_altura), validado: true));
        Requisito(PlantillaRequisitos.ParaCentro(Guid.NewGuid()));
        Requisito(PlantillaRequisitos.ParaExigenciasDe(Guid.NewGuid()));
        Requisito(PlantillaRequisitos.ParaActividad(new ActividadCatalogo("pintura-b11l", "Pintura")));
        var retirada = PlantillaRequisitos.ParaCentro(_centro);
        Requisito(retirada);
        retirada.Retirar();
        var conRetirado = PlantillaRequisitos.ParaCentro(_centro);
        var retirado = Requisito(conRetirado);
        conRetirado.RetirarRequisito(retirado.Id);

        var lectura = await Leer();

        lectura.Should().NotBeNull();
        lectura!.ContratoAccesoId.Should().Be(_contrato.Id);
        lectura.Hoy.Should().Be(Hoy);
        lectura.ContratoCerrado.Should().BeFalse();
        lectura.Requisitos.Select(r => r.RequisitoId).Should().BeEquivalentTo(new[] { deCentro.Id, deCliente.Id, deActividad.Id, deRiesgo.Id });
        // Mismo tipo y Entidad: el orden es el de la capa.
        lectura.Requisitos.Select(r => r.Capa).Should().Equal(
            TipoPlantillaRequisitos.PorActividad, TipoPlantillaRequisitos.PorRiesgo, TipoPlantillaRequisitos.DeCentro,
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial);
        lectura.Requisitos.Should().OnlyContain(r =>
            r.TipoDocumentoId == _formacion.Id && r.TipoDocumentoNombre == _formacion.Nombre && r.Entidad == EntidadRequisito.Trabajador
            && r.AdmiteNoAplica && r.NoAplica.Count == 0);
    }

    [Fact]
    public async Task Cada_requisito_que_lee_es_uno_que_Marcar_admite_y_uno_que_no_sale_Marcar_lo_rechaza()
    {
        // Paridad con el Command: el universo es una sola definición, pero esto lo comprueba desde fuera.
        var deCentro = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var ajeno = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));

        var lectura = await Leer();

        lectura!.Requisitos.Select(r => r.RequisitoId).Should().Equal(deCentro.Id);
        (await Marcar().Handle(Peticion(deCentro.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Marcar().Handle(Peticion(ajeno.Id), CancellationToken.None)).Error.Codigo
            .Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo);
    }

    [Fact]
    public async Task Un_requisito_N1_sale_sin_admitir_No_aplica_y_uno_de_vehiculo_sale_con_su_Entidad()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var legal = new TipoDocumento("Formación en prevención", 12, aplicaVencimientoAutomatico: true, orden: 2, AmbitoAplicacion.Trabajador);
        var plataforma = new TipoDocumento("Inspección periódica de la plataforma elevadora", 12, aplicaVencimientoAutomatico: true,
            orden: 3, AmbitoAplicacion.Vehiculo);
        _tipos.ListaTiposDocumento.AddRange([legal, plataforma]);
        var n1 = plantilla.AnadirRequisito(legal, new RequisitoBase("b11l-n1", "Base N1", "Norma", NivelExigencia.N1),
            Atributos(OrigenRequisito.LegalN1));
        var vehiculo = plantilla.AnadirRequisito(plataforma, new RequisitoBase("b11l-vehiculo", "Base vehículo", "Convenio", NivelExigencia.N2),
            Atributos(OrigenRequisito.Convenio));
        _plantillas.Plantillas.Add(plantilla);

        var lectura = await Leer();

        var filaN1 = lectura!.Requisitos.Should().ContainSingle(r => r.RequisitoId == n1.Id).Subject;
        filaN1.NivelOrigen.Should().Be(NivelExigencia.N1);
        filaN1.Origen.Should().Be(OrigenRequisito.LegalN1);
        filaN1.AdmiteNoAplica.Should().BeFalse("un requisito legal nunca admite «No aplica» (Q-9)");
        var filaVehiculo = lectura.Requisitos.Should().ContainSingle(r => r.RequisitoId == vehiculo.Id).Subject;
        filaVehiculo.Entidad.Should().Be(EntidadRequisito.VehiculoOMaquina);
        filaVehiculo.AdmiteNoAplica.Should().BeTrue();
    }

    // ── «No aplica» vigente ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_No_aplica_vigente_sale_con_todo_lo_que_Editar_sustituye_y_su_Version()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var sinNoAplica = Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente));
        var trabajador = Guid.NewGuid();
        var marcado = await Marcar().Handle(Peticion(requisito.Id) with { SujetoId = trabajador, VigenteHasta = Hoy.AddDays(30) },
            CancellationToken.None);
        marcado.EsExitoso.Should().BeTrue(marcado.Error.Mensaje);
        var guardada = _plantillasConsulta.Excepciones.Single();

        var lectura = await Leer();

        lectura!.Requisitos.Single(r => r.RequisitoId == sinNoAplica.Id).NoAplica.Should().BeEmpty();
        var noAplica = lectura.Requisitos.Single(r => r.RequisitoId == requisito.Id).NoAplica.Should().ContainSingle().Subject;
        noAplica.Should().Be(new NoAplicaVigenteDto(
            marcado.Valor, guardada.Version, trabajador, "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL",
            _respaldo.Id, Hoy, Hoy.AddDays(30)));
        guardada.Version.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task La_Version_leida_es_la_que_Editar_acepta_y_otra_responde_conflicto_sin_cambiar_nada()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        (await Marcar().Handle(Peticion(requisito.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var leido = (await Leer())!.Requisitos.Single().NoAplica.Single();

        var obsoleta = await Editar().Handle(Edicion(leido, Guid.NewGuid(), "Otro motivo"), CancellationToken.None);
        obsoleta.EsFallido.Should().BeTrue("una Version que no es la leída es una edición sobre datos viejos");
        _plantillasConsulta.Excepciones.Single().Motivo.Should().Be("No subirá a la plataforma elevadora");

        var editada = await Editar().Handle(Edicion(leido, leido.Version, "Otro motivo"), CancellationToken.None);
        editada.EsExitoso.Should().BeTrue(editada.Error.Mensaje);
        (await Leer())!.Requisitos.Single().NoAplica.Single().Motivo.Should().Be("Otro motivo");
    }

    [Fact]
    public async Task El_de_todo_el_contrato_sale_primero_y_despues_los_de_un_sujeto_concreto()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var trabajador = Guid.NewGuid();
        (await Marcar().Handle(Peticion(requisito.Id) with { SujetoId = trabajador }, CancellationToken.None)).EsExitoso.Should().BeTrue();
        (await Marcar().Handle(Peticion(requisito.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var noAplica = (await Leer())!.Requisitos.Single().NoAplica;

        noAplica.Select(n => n.SujetoId).Should().Equal(null, trabajador);
    }

    [Fact]
    public async Task Uno_vencido_no_sale_y_uno_retirado_hoy_sigue_vigente_y_sale()
    {
        var vencido = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var retirado = Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente));
        // Marcado hace un mes con fin ayer: vencido. El otro, retirado hoy (D-23: Editar con fin hoy), vale hasta esta noche.
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, vencido, null, "Obra terminada", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario, Hoy.AddDays(-30),
            Hoy.AddDays(-1), Hoy.AddDays(-30)));
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, retirado, null, "Retirado hoy", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario, Hoy.AddDays(-30),
            Hoy, Hoy.AddDays(-30)));

        var lectura = await Leer();

        lectura!.Requisitos.Single(r => r.RequisitoId == vencido.Id).NoAplica.Should().BeEmpty();
        var hoy = lectura.Requisitos.Single(r => r.RequisitoId == retirado.Id).NoAplica.Should().ContainSingle().Subject;
        hoy.VigenteDesde.Should().Be(Hoy.AddDays(-30), "la fecha desde que se marca no cambia (Q11)");
        hoy.VigenteHasta.Should().Be(Hoy);
    }

    [Fact]
    public async Task El_No_aplica_del_mismo_requisito_en_otro_contrato_no_sale()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        _contratosConsulta.ListaContratos.Add(otro);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            otro.Id, requisito, null, "Del otro contrato", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario, Hoy, null, Hoy));

        var lectura = await Leer();

        lectura!.Requisitos.Single().NoAplica.Should().BeEmpty();
        (await Leer(contratoId: otro.Id))!.Requisitos.Single().NoAplica.Should().ContainSingle("control: en su contrato sí sale");
    }

    [Fact]
    public async Task Un_contrato_finalizado_se_lee_marcado_como_cerrado()
    {
        Requisito(PlantillaRequisitos.ParaCentro(_centro));
        _contrato.Finalizar(Hoy.AddDays(-1), Hoy);

        var lectura = await Leer();

        lectura!.ContratoCerrado.Should().BeTrue();
        lectura.Requisitos.Should().ContainSingle();
    }

    [Fact]
    public async Task El_tipo_del_respaldo_registrado_sale_aunque_se_haya_sustituido_y_el_contrato_este_cerrado()
    {
        // El tipo sale del Documento registrado, no de los respaldos elegibles: con el contrato cerrado no hay elegibles, y un
        // Documento sustituido ya no lo es.
        var acta = new TipoDocumento("Acta de autorización", null, aplicaVencimientoAutomatico: false, orden: 9, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(acta);
        var registrado = Documento.DeEmpresa(_cliente, acta.Id, new DateOnly(2026, 11, 2), VigenciaDocumento.NoCaduca, "acta.pdf");
        var nuevo = Documento.DeEmpresa(_cliente, acta.Id, new DateOnly(2026, 11, 10), VigenciaDocumento.NoCaduca, "acta-v2.pdf");
        _documentos.ListaDocumentos.AddRange([registrado, nuevo]);
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        (await Marcar().Handle(Peticion(requisito.Id) with { DocumentoRespaldoId = registrado.Id }, CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        registrado.SustituirPor(nuevo, MotivoSustitucionDocumento.SubidaNueva, new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc));
        _contrato.Finalizar(Hoy, Hoy);

        var noAplica = (await Leer())!.Requisitos.Single().NoAplica.Should().ContainSingle().Subject;

        noAplica.DocumentoRespaldoId.Should().Be(registrado.Id);
        noAplica.DocumentoRespaldoTipoNombre.Should().Be("Acta de autorización");
    }

    // ── Alcance y Tenant ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sin_el_Cliente_empresarial_del_contrato_en_cartera_responde_nulo_aunque_tenga_No_aplica()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        (await Marcar().Handle(Peticion(requisito.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);

        (await Leer(fueraDeCartera)).Should().BeNull();
        (await Leer(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro])))
            .Should().NotBeNull("control: con su Cliente empresarial y su Centro en cartera se lee");
    }

    [Fact]
    public async Task Con_el_contrato_en_cartera_pero_un_Centro_fuera_no_sale_el_requisito_de_la_plantilla_de_ese_Centro()
    {
        // La plantilla de Centro se ve con el criterio de las lecturas de plantillas: el Centro en la cartera visible.
        var deCentro = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var deCliente = Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente));
        var acotada = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []);

        var lectura = await Leer(acotada);

        lectura!.Requisitos.Select(r => r.RequisitoId).Should().Equal(deCliente.Id);
        (await Marcar(acotada).Handle(Peticion(deCentro.Id), CancellationToken.None)).Error.Codigo
            .Should().Be(NoAplicaRequisitoErrores.RequisitoNoEncontrado.Codigo, "Marcar tampoco lo admite");
    }

    [Fact]
    public async Task Un_usuario_de_portal_recibe_nulo()
    {
        Requisito(PlantillaRequisitos.ParaCentro(_centro));

        (await Leer(new AlcanceDatosServiceFalso(ladoDeGestion: false))).Should().BeNull();
    }

    [Fact]
    public async Task Un_contrato_de_otro_Tenant_responde_nulo_como_uno_que_no_existe()
    {
        // El filtro global de Tenant y la RLS no dejan ver el contrato de otro Tenant TCE: no está en el contexto de la sesión.
        // Que la base no lo devuelva bajo cae_app_runtime lo prueba NoAplicaRequisitoCommandsBajoRuntimeTests (solo en CI).
        Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var deOtroTenant = Guid.NewGuid();

        (await Leer(contratoId: deOtroTenant)).Should().BeNull();
        (await Leer()).Should().NotBeNull("control: el contrato del Tenant de la sesión sí se lee");
    }

    // ── Apoyo ────────────────────────────────────────────────────────────────────────

    private Task<RequisitosNoAplicaContratoDto?> Leer(AlcanceDatosServiceFalso? alcance = null, Guid? contratoId = null) =>
        new ObtenerRequisitosNoAplicaContratoQueryHandler(
                _contratosConsulta, _plantillasConsulta, _tipos, alcance ?? new AlcanceDatosServiceFalso(), new RelojFijo(Ahora),
                new AutorizacionInboundQuePermite(), _documentos)
            .Handle(new ObtenerRequisitosNoAplicaContratoQuery(contratoId ?? _contrato.Id), CancellationToken.None);

    private PlantillaRequisitos ConActividad(PlantillaRequisitos plantilla)
    {
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, _soldadura, _usuario));
        return plantilla;
    }

    private PlantillaRequisitos ConRiesgo(PlantillaRequisitos plantilla, bool validado)
    {
        var riesgo = RiesgoContrato.Proponer(_contrato.Id, _altura, _usuario);
        if (validado)
            riesgo.Validar(_usuario, Ahora.UtcDateTime);
        _contratosConsulta.ListaRiesgos.Add(riesgo);
        return plantilla;
    }

    private static AtributosRequisito Atributos(OrigenRequisito origen) => new(
        origen, ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    // Un requisito N2 de convenio o, en la plantilla de exigencias del Cliente empresarial, una exigencia N3.
    private RequisitoPlantilla Requisito(PlantillaRequisitos plantilla)
    {
        var exigencia = plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial;
        var requisito = plantilla.AnadirRequisito(
            _formacion,
            exigencia ? null : new RequisitoBase("b11l-convenio", "Base convenio", "Convenio", NivelExigencia.N2),
            Atributos(exigencia ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.Convenio));
        _plantillas.Plantillas.Add(plantilla);
        return requisito;
    }

    private MarcarNoAplicaRequisitoCommandHandler Marcar(AlcanceDatosServiceFalso? alcance = null) =>
        new(_contratos, new ExcepcionesFalsas(_plantillasConsulta.Excepciones), _plantillasConsulta, _contratosConsulta, _documentos,
            alcance ?? new AlcanceDatosServiceFalso(), new TransaccionDeComandoFalsa(), _unitOfWork, new CurrentUserServiceFalso(_usuario),
            new RelojFijo(Ahora), new AutorizacionInboundQuePermite());

    private EditarNoAplicaRequisitoCommandHandler Editar() =>
        new(new ExcepcionesFalsas(_plantillasConsulta.Excepciones), _contratos, _documentos, new AlcanceDatosServiceFalso(),
            new TransaccionDeComandoFalsa(), _unitOfWork, new RelojFijo(Ahora), new AutorizacionInboundQuePermite(),
            new EmisorRequisitosNoAplica(new(_contratosConsulta, _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso(),
                new RelojFijo(Ahora), new AutorizacionInboundQuePermite(), _documentos)));

    private MarcarNoAplicaRequisitoCommand Peticion(Guid requisitoId) =>
        new(_contrato.Id, requisitoId, null, "No subirá a la plataforma elevadora", "Ana Ruiz", "Directora de PRL", _respaldo.Id);

    private static EditarNoAplicaRequisitoCommand Edicion(NoAplicaVigenteDto leido, Guid version, string motivo) =>
        new(leido.ExcepcionId, version, motivo, leido.AutorizadoPorNombre, leido.AutorizadoPorCargo, leido.DocumentoRespaldoId,
            leido.VigenteHasta);

    private sealed class ExcepcionesFalsas(List<ExcepcionRequisito> excepciones) : IExcepcionRequisitoRepository
    {
        public Task<ExcepcionRequisito?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(excepciones.FirstOrDefault(e => e.Id == id));

        public void Agregar(ExcepcionRequisito excepcion) => excepciones.Add(excepcion);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
