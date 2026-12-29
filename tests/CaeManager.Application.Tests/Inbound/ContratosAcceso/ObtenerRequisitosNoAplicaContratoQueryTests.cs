using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CatalogoBase;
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
    private readonly CatalogoBaseQueryContextFalso _catalogo = new();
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

    [Theory]
    [InlineData(1, null, false)]
    [InlineData(-2, -1, false)]
    [InlineData(-2, 0, true)]
    [InlineData(0, null, true)]
    public async Task La_Actividad_solo_suma_y_bloquea_durante_su_vigencia_sin_perder_la_fila_ni_sus_ajustes(
        int desde, int? hasta, bool cuenta)
    {
        var centro = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        Ajustar(centro, Hoy); // El Centro por sí solo no bloquea la entrada.
        var actividad = ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy.AddDays(desde), Hoy.AddDays(-2));
        if (hasta is { } fin)
            actividad.Cerrar(_contrato, Hoy.AddDays(fin), "Fin del trabajo", _usuario, Ahora.AddDays(fin).UtcDateTime);
        _contratosConsulta.ListaActividades.Add(actividad);
        var requisito = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));
        var ajuste = Ajustar(requisito, Hoy.AddDays(1));

        var filas = (await Leer())!.Requisitos;
        var nivelCentro = filas.Single(r => r.RequisitoId == centro.Id).NivelHoy!;
        nivelCentro.CubreNiveles.Should().Be(cuenta ? 2 : 1);
        nivelCentro.BloqueaAccesoConjunto.Should().Be(cuenta);
        var fila = filas.Single(r => r.RequisitoId == requisito.Id);
        fila.Ajustes.Single().AjusteId.Should().Be(ajuste.Id);
        fila.SinActividadHoy.Should().Be(!cuenta);
        (fila.NivelHoy is not null).Should().Be(cuenta);
    }

    [Theory]
    [InlineData(null, DestinatarioRequisito.Todos, false)]
    [InlineData("ES", DestinatarioRequisito.Extranjeros, true)]
    [InlineData("FR", DestinatarioRequisito.Extranjeros, false)]
    public async Task Una_Actividad_futura_conserva_la_exclusion_por_pais_de_la_Empresa_contratista(
        string? pais, DestinatarioRequisito destinatario, bool excluido)
    {
        if (pais is not null) _contrato.FijarPaisEmpresaContratista(pais);
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy.AddDays(1), Hoy));
        var plantilla = PlantillaRequisitos.ParaActividad(_soldadura);
        var tipo = new TipoDocumento("Certificado fiscal", 12, true, 2, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(tipo);
        plantilla.AnadirRequisito(tipo, new RequisitoBase("base-fiscal", "Base fiscal", "Convenio", NivelExigencia.N2),
            Atributos(OrigenRequisito.Convenio) with { SePideA = destinatario });
        _plantillas.Plantillas.Add(plantilla);

        var fila = (await Leer())!.Requisitos.Single();
        fila.NivelHoy.Should().BeNull();
        fila.SinActividadHoy.Should().BeTrue();
        fila.ExcluidoPorPais.Should().Be(excluido);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_Actividad_abierta_deja_de_contar_tras_el_fin_del_contrato(bool cierreReal)
    {
        Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));
        if (cierreReal) _contrato.Finalizar(Hoy.AddDays(-1), Hoy);
        else _contrato.Actualizar(Hoy.AddDays(-1), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime);

        var fila = (await Leer())!.Requisitos.Single();
        fila.SinActividadHoy.Should().BeTrue();
        fila.NivelHoy.Should().BeNull();
    }

    [Fact]
    public async Task Dos_requisitos_del_mismo_tipo_conservan_cada_uno_la_Actividad_de_su_plantilla()
    {
        var montaje = new ActividadCatalogo("montaje", "Soldadura");
        _catalogo.Actividades.AddRange([montaje, _soldadura]);
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(_contrato, montaje, _usuario, Hoy, Hoy));
        var primero = Requisito(PlantillaRequisitos.ParaActividad(montaje));
        var segundo = Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));

        var filas = (await Leer())!.Requisitos;
        filas.Single(r => r.RequisitoId == primero.Id).ActividadId.Should().Be(montaje.Id);
        filas.Single(r => r.RequisitoId == segundo.Id).ActividadId.Should().Be(_soldadura.Id);
        filas.Single(r => r.RequisitoId == primero.Id).CapaNombre.Should().Be("Soldadura (montaje)");
        filas.Single(r => r.RequisitoId == segundo.Id).CapaNombre.Should().Be("Soldadura (soldadura-b11l)");
    }

    [Theory]
    [InlineData(false, "Soldadura (soldadura-b11l)")]
    [InlineData(true, "Soldadura")]
    public async Task Solo_una_homonima_activa_exige_codigo_aunque_no_tenga_plantilla(bool retirada, string nombre)
    {
        var otra = new ActividadCatalogo("soldadura-altura", "SOLDADURA");
        if (retirada) otra.Retirar();
        _catalogo.Actividades.AddRange([_soldadura, otra]);
        Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));

        var fila = (await Leer())!.Requisitos.Should().ContainSingle().Which;
        fila.CapaNombre.Should().Be(nombre);
        fila.ActividadId.Should().Be(_soldadura.Id);
    }

    [Fact]
    public async Task Una_Actividad_retirada_conserva_su_referencia_sin_presentar_el_nombre_antiguo()
    {
        _catalogo.Actividades.Add(_soldadura);
        Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));
        _soldadura.Retirar();

        var fila = (await Leer())!.Requisitos.Should().ContainSingle().Which;
        fila.ActividadId.Should().Be(_soldadura.Id);
        fila.CapaNombre.Should().BeNull();
        fila.ActividadSinIdentificar.Should().BeFalse();
    }

    private sealed class CatalogoInterrumpido : CatalogoBaseQueryContextFalso, ICatalogoBaseQueryContext
    {
        IQueryable<ActividadCatalogo> ICatalogoBaseQueryContext.CatalogoActividades => throw new InvalidOperationException();
    }

    [Fact]
    public async Task Un_fallo_del_catalogo_no_equivale_a_una_Actividad_retirada_ni_afecta_al_Centro()
    {
        var actividad = Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));
        var centro = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var consulta = new ObtenerRequisitosNoAplicaContratoQueryHandler(
            _contratosConsulta, _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso(), new RelojFijo(Ahora),
            new AutorizacionInboundQuePermite(), _documentos, new CatalogoInterrumpido());

        var lectura = await consulta.Handle(new ObtenerRequisitosNoAplicaContratoQuery(_contrato.Id), CancellationToken.None);

        var fila = lectura!.Requisitos.Single(r => r.RequisitoId == actividad.Id);
        fila.ActividadSinIdentificar.Should().BeTrue();
        fila.NivelHoy.Should().NotBeNull();
        lectura.Requisitos.Single(r => r.RequisitoId == centro.Id).ActividadSinIdentificar.Should().BeFalse();
        var retirada = (await Leer())!.Requisitos.Single(r => r.RequisitoId == actividad.Id);
        retirada.ActividadSinIdentificar.Should().BeFalse();
        retirada.CapaNombre.Should().BeNull();
        retirada.ActividadId.Should().Be(_soldadura.Id);
    }

    [Fact]
    public async Task Dos_Actividades_y_un_riesgo_que_piden_el_mismo_tipo_salen_con_su_nombre()
    {
        var montaje = new ActividadCatalogo("montaje-b11l", "Montaje");
        _catalogo.Actividades.AddRange([_soldadura, montaje]);
        _catalogo.Riesgos.Add(_altura);
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(_contrato.Id, montaje, _usuario));
        var deSoldadura = Requisito(ConActividad(PlantillaRequisitos.ParaActividad(_soldadura)));
        var deMontaje = Requisito(PlantillaRequisitos.ParaActividad(montaje));
        var deRiesgo = Requisito(ConRiesgo(PlantillaRequisitos.ParaRiesgo(_altura), validado: true));
        var deCentro = Requisito(PlantillaRequisitos.ParaCentro(_centro));

        var lectura = await Leer();

        lectura!.Requisitos.Select(r => (r.RequisitoId, r.CapaNombre)).Should().Equal(
            (deMontaje.Id, "Montaje"), (deSoldadura.Id, "Soldadura"), (deRiesgo.Id, "Trabajos en altura"), (deCentro.Id, null));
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
            Atributos(OrigenRequisito.LegalN1) with { TiposContratacion = TiposContratacion.CuentaAjena });
        var vehiculo = plantilla.AnadirRequisito(plataforma, new RequisitoBase("b11l-vehiculo", "Base vehículo", "Convenio", NivelExigencia.N2),
            Atributos(OrigenRequisito.Convenio));
        _plantillas.Plantillas.Add(plantilla);

        var lectura = await Leer();

        var filaN1 = lectura!.Requisitos.Should().ContainSingle(r => r.RequisitoId == n1.Id).Subject;
        filaN1.NivelOrigen.Should().Be(NivelExigencia.N1);
        filaN1.Origen.Should().Be(OrigenRequisito.LegalN1);
        filaN1.TiposContratacion.Should().Be(TiposContratacion.CuentaAjena);
        filaN1.NivelHoy.Should().NotBeNull("la consulta resuelve el nivel sin un Trabajador concreto");
        filaN1.AdmiteNoAplica.Should().BeFalse("un requisito legal nunca admite «No aplica» (Q-9)");
        var filaVehiculo = lectura.Requisitos.Should().ContainSingle(r => r.RequisitoId == vehiculo.Id).Subject;
        filaVehiculo.Entidad.Should().Be(EntidadRequisito.VehiculoOMaquina);
        filaVehiculo.TiposContratacion.Should().Be(TiposContratacion.Todos);
        filaVehiculo.AdmiteNoAplica.Should().BeTrue();
        vehiculo.BloqueaAcceso.Should().BeTrue("control positivo: está marcado como obligatorio");
        filaVehiculo.NivelHoy!.BloqueaAcceso.Should().BeFalse("los documentos de un vehículo o máquina no impiden la entrada");
        filaVehiculo.NivelHoy.BloqueaAccesoConjunto.Should().NotBe(true);
    }

    // ── «No aplica» vigente ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_No_aplica_vigente_sale_con_todo_lo_que_Editar_sustituye_y_su_Version()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var sinNoAplica = Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente));
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);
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
        var trabajador = _contratos.AsignarTrabajador(_contrato.Id);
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
    public async Task El_ajuste_sustituye_solo_su_nivel_en_su_contrato_y_conserva_la_Version()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var segundaCapa = Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente));
        var otro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), Hoy, null, null);
        _contratosConsulta.ListaContratos.Add(otro);
        var ajuste = Ajustar(requisito, Hoy);

        var lectura = (await Leer())!;
        var fila = lectura.Requisitos.Single(r => r.RequisitoId == requisito.Id);
        fila.Ajustes.Single().Should().Be(new AjusteContratoDto(ajuste.Id, ajuste.Version, Hoy, null, ajuste.Motivo,
            new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, false), null));
        fila.BloqueaAcceso.Should().BeTrue("el dato original de la plantilla sigue intacto");
        fila.NivelHoy!.Vigencias.Single().Meses.Should().Be(6);
        fila.NivelHoy.BloqueaAcceso.Should().BeFalse();
        fila.NivelHoy.CubreNiveles.Should().Be(2);
        fila.NivelHoy.BloqueaAccesoConjunto.Should().BeTrue("la segunda capa sigue bloqueando");
        lectura.Requisitos.Single(r => r.RequisitoId == segundaCapa.Id).NivelHoy!.Vigencias.Single().Meses.Should().Be(12);

        var otraFila = (await Leer(contratoId: otro.Id))!.Requisitos.Single(r => r.RequisitoId == requisito.Id);
        otraFila.Ajustes.Should().BeEmpty();
        otraFila.NivelHoy!.Vigencias.Single().Meses.Should().Be(12);
        otraFila.NivelHoy.BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public async Task El_ajuste_de_una_plantilla_invisible_no_sale_ni_suma_un_nivel_del_mismo_tipo()
    {
        var oculto = Ajustar(Requisito(PlantillaRequisitos.ParaCentro(_centro)), Hoy);
        var visible = Ajustar(Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente)), Hoy);
        var acotada = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []);

        var fila = (await Leer(acotada))!.Requisitos.Single();
        fila.Ajustes.Single().AjusteId.Should().Be(visible.Id);
        fila.NivelHoy!.CubreNiveles.Should().BeNull();
        fila.NivelHoy.BloqueaAccesoConjunto.Should().BeNull();
        (await Leer())!.Requisitos.SelectMany(r => r.Ajustes).Select(a => a.AjusteId)
            .Should().BeEquivalentTo([visible.Id, oculto.Id], "con ambos requisitos visibles se leen los dos ajustes");
    }

    [Fact]
    public async Task Con_cartera_acotada_dos_niveles_visibles_no_revelan_si_un_Centro_fuera_de_cartera_bloquea()
    {
        Ajustar(Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente)), Hoy);
        var atributos = new AtributosInclusionRequisito(ModoVigenciaRequisito.Fija, 4, null, false,
            TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec);
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Incluir(
            _contrato.Id, _formacion, atributos, "Control adicional", _usuario, Hoy, null, Hoy));
        var acotada = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []);
        var sinCentro = (await Leer(acotada))!;

        Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var conCentro = (await Leer(acotada))!;

        conCentro.Should().BeEquivalentTo(sinCentro);
        foreach (var nivel in new[] { conCentro.Requisitos.Single().NivelHoy!, conCentro.Inclusiones.Single().NivelHoy! })
        {
            nivel.BloqueaAcceso.Should().BeFalse();
            nivel.CubreNiveles.Should().BeNull();
            nivel.BloqueaAccesoConjunto.Should().BeNull();
        }
        var completo = (await Leer())!.Inclusiones.Single().NivelHoy!;
        completo.CubreNiveles.Should().Be(3);
        completo.BloqueaAccesoConjunto.Should().BeTrue();
    }

    [Fact]
    public async Task La_cartera_del_Tenant_entero_sin_acceso_total_ve_el_bloqueo_conjunto()
    {
        Ajustar(Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente)), Hoy);
        Requisito(PlantillaRequisitos.ParaCentro(_centro));

        var lectura = (await Leer(new CarteraUniversal(_cliente, _centro)))!;

        var nivel = lectura.Requisitos.Single(r => r.NivelOrigen == NivelExigencia.N3).NivelHoy!;
        nivel.BloqueaAcceso.Should().BeFalse();
        nivel.CubreNiveles.Should().Be(2);
        nivel.BloqueaAccesoConjunto.Should().BeTrue();
    }

    private sealed class CarteraUniversal(Guid clienteEmpresarial, Guid centro)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteEmpresarial], centroIdsVisibles: [centro]),
            IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task Una_inclusion_sin_tipo_legible_conserva_su_nivel_y_el_mismo_texto_que_la_plantilla()
    {
        Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var atributos = new AtributosInclusionRequisito(ModoVigenciaRequisito.Fija, 4, null, true,
            TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec);
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Incluir(
            _contrato.Id, _formacion, atributos, "Control adicional", _usuario, Hoy, null, Hoy));
        _tipos.ListaTiposDocumento.Clear();

        var lectura = (await Leer())!;
        var incluida = lectura.Inclusiones.Single();
        incluida.TipoDocumentoNombre.Should().Be("Requisito sin nombre").And.Be(lectura.Requisitos.Single().TipoDocumentoNombre);
        incluida.NivelHoy!.CubreNiveles.Should().Be(2);
    }

    [Fact]
    public async Task El_pais_distingue_la_causa_sin_quitar_la_fila_ni_el_No_aplica()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var tipo = new TipoDocumento("Certificado fiscal", 12, true, 2, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(tipo);
        var requisito = plantilla.AnadirRequisito(tipo, new RequisitoBase("b11l-pais", "Base fiscal", "Convenio", NivelExigencia.N2),
            Atributos(OrigenRequisito.Convenio) with { SePideA = DestinatarioRequisito.Extranjeros });
        _plantillas.Plantillas.Add(plantilla);
        _contrato.FijarPaisEmpresaContratista("ES");
        var nacional = (await Leer())!.Requisitos.Single();
        nacional.ExcluidoPorPais.Should().BeTrue();
        nacional.NivelHoy.Should().BeNull();
        nacional.AdmiteNoAplica.Should().BeTrue();

        _contrato.FijarPaisEmpresaContratista("FR");
        (await Leer())!.Requisitos.Single().NivelHoy.Should().NotBeNull();
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, requisito, null, "Exención", "Ana Ruiz", "Directora de PRL", _respaldo.Id, _usuario, Hoy, null, Hoy));
        var exenta = (await Leer())!.Requisitos.Single();
        exenta.ExcluidoPorPais.Should().BeFalse();
        exenta.NivelHoy.Should().BeNull();
        exenta.NoAplica.Should().ContainSingle();
    }

    [Fact]
    public async Task El_fin_de_hoy_es_inclusivo_el_futuro_no_sustituye_aun_y_el_anulado_y_el_vencido_desaparecen()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var pasado = Hoy.AddDays(-2);
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(_contrato.Id, requisito, _formacion,
            new ValoresModificadosRequisito(null, null, null, false), "Anterior", _usuario, pasado, Hoy.AddDays(-1), pasado));
        var actual = Ajustar(requisito, Hoy);
        actual.Acabar(Hoy, Hoy);
        var futuro = Ajustar(requisito, Hoy.AddDays(1));
        futuro.EditarModificacion(requisito, _formacion, new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 3, null, null),
            "Nuevo periodo", Hoy.AddDays(1), null, Hoy);

        var fila = (await Leer())!.Requisitos.Single();
        fila.Ajustes.Select(a => a.AjusteId).Should().Equal(actual.Id, futuro.Id);
        fila.Ajustes.First().VigenteHasta.Should().Be(Hoy);
        fila.Ajustes.Last().Valores!.VigenciaMeses.Should().Be(3);
        fila.NivelHoy!.Vigencias.Single().Meses.Should().Be(6);

        futuro.Anular("Se cancela la ampliación", _usuario, Ahora.UtcDateTime);
        (await Leer())!.Requisitos.Single().Ajustes.Single().AjusteId.Should().Be(actual.Id);
    }

    [Fact]
    public async Task La_inclusion_conserva_el_ajuste_e_indica_si_su_tipo_se_archivo_despues()
    {
        var atributos = new AtributosInclusionRequisito(ModoVigenciaRequisito.Fija, 4, null, true,
            TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec);
        var ajuste = AjusteRequisitoContrato.Incluir(_contrato.Id, _formacion, atributos, "Exigencia local", _usuario, Hoy, null, Hoy);
        _plantillasConsulta.Ajustes.Add(ajuste);
        (await Leer())!.Inclusiones.Single().TipoArchivado.Should().BeFalse();

        _formacion.Archivar(null);

        var incluida = (await Leer())!.Inclusiones.Single();
        incluida.TipoArchivado.Should().BeTrue();
        incluida.Ajuste.AjusteId.Should().Be(ajuste.Id);
    }

    [Fact]
    public async Task La_inclusion_conserva_sus_atributos_y_suma_un_nivel_sin_crear_otra_fila_de_No_aplica()
    {
        var atributos = new AtributosInclusionRequisito(ModoVigenciaRequisito.Fija, 4, 7, true, TiposContratacion.Todos,
            true, "Documento completo", AmbitoDocumentoRequisito.EspecificoCentro);
        var ajuste = AjusteRequisitoContrato.Incluir(_contrato.Id, _formacion, atributos, "Exigencia local", _usuario, Hoy, null, Hoy);
        _plantillasConsulta.Ajustes.Add(ajuste);
        var sinPlantilla = (await Leer())!;
        sinPlantilla.Requisitos.Should().BeEmpty();
        var incluida = sinPlantilla.Inclusiones.Single();
        incluida.TipoDocumentoId.Should().Be(_formacion.Id);
        incluida.AdmiteTolerancia.Should().BeTrue();
        incluida.Ajuste.Should().Be(new AjusteContratoDto(ajuste.Id, ajuste.Version, Hoy, null, ajuste.Motivo, null, atributos));
        incluida.NivelHoy!.Vigencias.Single().Meses.Should().Be(4);
        incluida.NivelHoy.ToleranciaDias.Should().Be(7);
        incluida.NivelHoy.CubreNiveles.Should().Be(1);

        _formacion.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        var requisito = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var conPlantilla = (await Leer())!;
        conPlantilla.Inclusiones.Single().AdmiteTolerancia.Should().BeFalse();
        conPlantilla.Inclusiones.Single().NivelHoy!.ToleranciaDias.Should().Be(0, "la formación obligatoria no admite tolerancia");
        conPlantilla.Inclusiones.Single().Ajuste.Atributos!.ToleranciaDias.Should().Be(7, "el ajuste conserva lo registrado");
        var fila = conPlantilla.Requisitos.Single();
        fila.RequisitoId.Should().Be(requisito.Id);
        fila.Ajustes.Should().BeEmpty();
        fila.NivelHoy!.CubreNiveles.Should().Be(2);
    }

    private AjusteRequisitoContrato Ajustar(RequisitoPlantilla requisito, DateOnly desde)
    {
        var ajuste = AjusteRequisitoContrato.Modificar(_contrato.Id, requisito, _formacion,
            new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, false), "Revisión semestral", _usuario, desde, null, Hoy);
        _plantillasConsulta.Ajustes.Add(ajuste);
        return ajuste;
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

    // ── Actividades que hoy no cuentan ───────────────────────────────────────────────

    [Theory]
    [InlineData("futura")]
    [InlineData("acabada")]
    [InlineData("en curso")]
    [InlineData("acaba hoy")]
    public async Task El_nivel_de_una_Actividad_solo_sale_como_de_hoy_mientras_cuenta_en_el_contrato(string caso)
    {
        var deCentro = Requisito(PlantillaRequisitos.ParaCentro(_centro));
        var deActividad = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));
        ActividadContrato enContrato;
        if (caso == "futura")
            enContrato = ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy.AddDays(5), Hoy);
        else
        {
            enContrato = ActividadContrato.Anadir(_contrato.Id, _soldadura, _usuario);
            if (caso == "acabada") enContrato.Cerrar(_contrato, Hoy.AddDays(-1), "Fin de los trabajos", _usuario, Ahora.AddDays(-1).UtcDateTime);
            if (caso == "acaba hoy") enContrato.Cerrar(_contrato, Hoy, "Fin de los trabajos", _usuario, Ahora.UtcDateTime);
        }
        _contratosConsulta.ListaActividades.Add(enContrato);
        var cuenta = caso is "en curso" or "acaba hoy";

        var lectura = await Leer();

        var fila = lectura!.Requisitos.Single(r => r.RequisitoId == deActividad.Id);
        fila.SinActividadHoy.Should().Be(!cuenta);
        (fila.NivelHoy is not null).Should().Be(cuenta);
        fila.AdmiteNoAplica.Should().BeTrue("se puede preparar o corregir aunque hoy no se exija");
        var centro = lectura.Requisitos.Single(r => r.RequisitoId == deCentro.Id);
        centro.SinActividadHoy.Should().BeFalse();
        centro.NivelHoy!.CubreNiveles.Should().Be(cuenta ? 2 : 1, "el conjunto de hoy no suma lo que hoy no se pide");
    }

    [Fact]
    public async Task Con_dos_periodos_de_la_misma_Actividad_basta_con_que_uno_cuente_hoy()
    {
        var requisito = Requisito(PlantillaRequisitos.ParaActividad(_soldadura));
        var acabada = ActividadContrato.Anadir(_contrato.Id, _soldadura, _usuario);
        acabada.Cerrar(_contrato, Hoy.AddDays(-1), "Fin de los trabajos", _usuario, Ahora.AddDays(-1).UtcDateTime);
        _contratosConsulta.ListaActividades.AddRange([acabada, ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy, Hoy)]);

        var fila = (await Leer())!.Requisitos.Single(r => r.RequisitoId == requisito.Id);

        fila.SinActividadHoy.Should().BeFalse();
        fila.NivelHoy.Should().NotBeNull();
    }

    [Fact]
    public async Task En_un_contrato_que_aun_no_ha_empezado_la_Actividad_se_mira_en_su_primer_dia()
    {
        var inicio = Hoy.AddDays(10);
        var futuro = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), inicio, null, null);
        _contratosConsulta.ListaContratos.Add(futuro);
        Requisito(PlantillaRequisitos.ParaActividad(_soldadura));
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(futuro.Id, _soldadura, _usuario));

        (await Leer(contratoId: futuro.Id))!.Requisitos.Single().SinActividadHoy.Should().BeFalse();
    }

    [Fact]
    public async Task Un_requisito_de_Empresa_de_una_Actividad_acabada_no_se_atribuye_al_pais()
    {
        var plantilla = PlantillaRequisitos.ParaActividad(_soldadura);
        var tipo = new TipoDocumento("Certificado fiscal", 12, true, 2, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(tipo);
        plantilla.AnadirRequisito(tipo, new RequisitoBase("b11l-act", "Base fiscal", "Convenio", NivelExigencia.N2), Atributos(OrigenRequisito.Convenio));
        _plantillas.Plantillas.Add(plantilla);
        var acabada = ActividadContrato.Anadir(_contrato.Id, _soldadura, _usuario);
        acabada.Cerrar(_contrato, Hoy.AddDays(-1), "Fin de los trabajos", _usuario, Ahora.AddDays(-1).UtcDateTime);
        _contratosConsulta.ListaActividades.Add(acabada);

        var fila = (await Leer())!.Requisitos.Single();

        fila.SinActividadHoy.Should().BeTrue();
        fila.ExcluidoPorPais.Should().BeFalse();
    }

    [Fact]
    public async Task El_pais_sigue_constando_aunque_la_Actividad_que_lo_pide_no_haya_empezado()
    {
        var plantilla = PlantillaRequisitos.ParaActividad(_soldadura);
        var tipo = new TipoDocumento("Certificado fiscal", 12, true, 2, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(tipo);
        plantilla.AnadirRequisito(tipo, new RequisitoBase("b11l-act-pais", "Base fiscal", "Convenio", NivelExigencia.N2),
            Atributos(OrigenRequisito.Convenio) with { SePideA = DestinatarioRequisito.Extranjeros });
        _plantillas.Plantillas.Add(plantilla);
        _contratosConsulta.ListaActividades.Add(ActividadContrato.Anadir(_contrato, _soldadura, _usuario, Hoy.AddDays(5), Hoy));

        _contrato.FijarPaisEmpresaContratista("ES");
        (await Leer())!.Requisitos.Single().ExcluidoPorPais.Should().BeTrue("tampoco se le pedirá cuando empiece");

        _contrato.FijarPaisEmpresaContratista("FR");
        var extranjera = (await Leer())!.Requisitos.Single();
        extranjera.ExcluidoPorPais.Should().BeFalse();
        extranjera.SinActividadHoy.Should().BeTrue();
    }

    // ── Apoyo ────────────────────────────────────────────────────────────────────────

    private Task<RequisitosNoAplicaContratoDto?> Leer(AlcanceDatosServiceFalso? alcance = null, Guid? contratoId = null) =>
        new ObtenerRequisitosNoAplicaContratoQueryHandler(
                _contratosConsulta, _plantillasConsulta, _tipos, alcance ?? new AlcanceDatosServiceFalso(), new RelojFijo(Ahora),
                new AutorizacionInboundQuePermite(), _documentos, _catalogo)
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
                new RelojFijo(Ahora), new AutorizacionInboundQuePermite(), _documentos, _catalogo)));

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
