using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;
using TipoDocumentoDominio = CaeManager.Domain.Documentos.TipoDocumento;

namespace CaeManager.Application.Tests.Inbound.Requisitos;

/// <summary>
/// Declarar y retirar una equivalencia entre documentos (IN-07). La autoridad es la de la plantilla del requisito al que apunta
/// (PlantillaRequisitosAutorizacion): lo que queda fuera de la cartera del Gestor CAE responde como si no existiera y no guarda
/// nada. Las guardas del dominio salen como error, no como excepción. Los datos son ficticios.
/// </summary>
public class EquivalenciaDocumentalCommandsTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _centroAjeno = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly TipoDocumentoRepositorioFalso _tipos = new();
    private readonly TiposDocumentoQueryContextFalso _tiposConsulta = new();
    private readonly EquivalenciasRepositorioFalso _equivalencias;
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly PlantillaRequisitos _plantilla;
    private readonly TipoDocumentoDominio _formacion;
    private readonly RequisitoPlantilla _requisito;
    private readonly TipoDocumentoDominio _certificado;

    public EquivalenciaDocumentalCommandsTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas)
        {
            TiposDocumentoArchivadosIds = _tiposConsulta.TiposDocumento.Where(t => t.Archivado).Select(t => t.Id)
        };
        _equivalencias = new EquivalenciasRepositorioFalso(_plantillasConsulta.Equivalencias);
        _formacion = Tipo("Carné de operador de plataforma elevadora", AmbitoAplicacion.Trabajador);
        _certificado = Tipo("Certificado de formación IPAF", AmbitoAplicacion.Trabajador);
        _plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _requisito = Requisito(_plantilla, _formacion);
        _plantillas.Agregar(_plantilla);
    }

    /// <summary>Un Gestor CAE con cartera acotada a un Centro.</summary>
    private AlcanceDatosServiceFalso Acotado() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro], centroIdsParaGestion: [_centro]);

    private CrearEquivalenciaDocumentalCommandHandler Crear(IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null) =>
        new(_equivalencias, _plantillasConsulta, _tipos, alcance ?? Acotado(), autorizacion ?? new AutorizacionInboundQuePermite());

    private RetirarEquivalenciaDocumentalCommandHandler Retirar(IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null) =>
        new(_equivalencias, _plantillasConsulta, alcance ?? Acotado(), _unitOfWork, autorizacion ?? new AutorizacionInboundQuePermite());

    private Task<Result<Guid>> CrearCertificado(IAlcanceDatosService? alcance = null) =>
        Crear(alcance).Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, _requisito.Id), CancellationToken.None);

    private Task<EquivalenciasDocumentalesDto?> Leer(Guid requisitoId, IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null) =>
        new ObtenerEquivalenciasDocumentalesQueryHandler(_plantillasConsulta, alcance ?? Acotado(), autorizacion ?? new AutorizacionInboundQuePermite())
            .Handle(new ObtenerEquivalenciasDocumentalesQuery(requisitoId), CancellationToken.None);

    [Fact]
    public async Task Lee_solo_las_activas_del_requisito_con_el_tipo_y_la_version_para_retirar()
    {
        var anterior = await EquivalenciaGuardada();
        await Retirar().Handle(new RetirarEquivalenciaDocumentalCommand(anterior.Id, anterior.Version), CancellationToken.None);
        var vigente = await EquivalenciaGuardada();
        var otro = Requisito(_plantilla, Tipo("Otro requisito", AmbitoAplicacion.Trabajador));
        _equivalencias.Filas.Add(EquivalenciaDocumental.Crear(_certificado, otro));

        var datos = await Leer(_requisito.Id);

        datos!.AdmiteAlta.Should().BeTrue();
        datos.PuedeEditar.Should().BeTrue();
        datos.Activas.Should().Equal(new EquivalenciaDocumentalDto(vigente.Id, _certificado.Id, vigente.Version));
    }

    [Fact]
    public async Task Archivar_el_tipo_entre_lecturas_impide_el_alta_incluso_tras_retirar_la_ultima_equivalencia()
    {
        await EquivalenciaGuardada();
        (await Leer(_requisito.Id))!.AdmiteAlta.Should().BeTrue();

        _formacion.Archivar(sustituto: null);
        var datos = await Leer(_requisito.Id);

        datos!.TipoRequisitoArchivado.Should().BeTrue();
        datos.AdmiteAlta.Should().BeFalse();
        datos.PuedeEditar.Should().BeTrue();
        var fila = datos.Activas.Should().ContainSingle().Which;
        var retirada = await Retirar().Handle(new RetirarEquivalenciaDocumentalCommand(fila.Id, fila.Version), CancellationToken.None);
        retirada.EsExitoso.Should().BeTrue();

        var sinEquivalencias = await Leer(_requisito.Id);
        sinEquivalencias!.Activas.Should().BeEmpty();
        sinEquivalencias.TipoRequisitoArchivado.Should().BeTrue();
        sinEquivalencias.AdmiteAlta.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Archivar_el_tipo_propio_afecta_a_todas_las_equivalencias_y_el_equivalente_solo_a_su_fila(
        bool propioArchivado, bool equivalenteArchivado, bool certificadoSinEfecto)
    {
        var certificado = await EquivalenciaGuardada();
        var otro = Tipo("Otro certificado", AmbitoAplicacion.Trabajador);
        var segunda = EquivalenciaDocumental.Crear(otro, _requisito);
        _equivalencias.Filas.Add(segunda);
        if (propioArchivado) _formacion.Archivar(sustituto: null);
        if (equivalenteArchivado) _certificado.Archivar(sustituto: null);

        var datos = await Leer(_requisito.Id);

        datos!.PuedeEditar.Should().BeTrue();
        datos.TipoRequisitoArchivado.Should().Be(propioArchivado);
        datos.AdmiteAlta.Should().Be(!propioArchivado);
        datos.Activas.Should().BeEquivalentTo(new[]
        {
            new EquivalenciaDocumentalDto(certificado.Id, _certificado.Id, certificado.Version, propioArchivado, equivalenteArchivado),
            new EquivalenciaDocumentalDto(segunda.Id, otro.Id, segunda.Version, propioArchivado)
        });
        datos.Activas.Single(e => e.Id == certificado.Id).SinEfectoPorTipoArchivado.Should().Be(certificadoSinEfecto);
    }

    [Fact]
    public async Task No_distingue_un_requisito_inexistente_de_uno_invisible_ni_expone_sus_equivalencias()
    {
        await EquivalenciaGuardada();
        (await Leer(Guid.NewGuid())).Should().BeNull();
        (await Leer(_requisito.Id, new AlcanceDatosServiceFalso(false, centroIdsVisibles: [_centroAjeno]))).Should().BeNull();
        (await Leer(_requisito.Id, new AlcanceDatosServiceFalso(ladoDeGestion: false))).Should().BeNull();
        (await Leer(_requisito.Id, autorizacion: new AutorizacionInboundQueNiega())).Should().BeNull();
        (await Leer(_requisito.Id))!.Activas.Should().ContainSingle();
    }

    [Fact]
    public async Task Leer_sin_gestion_por_capacidad_o_por_cartera_no_habilita_escritura()
    {
        await EquivalenciaGuardada();
        var sinGestion = new AlcanceDatosServiceFalso(false, centroIdsVisibles: [_centro], centroIdsParaGestion: []);
        foreach (var datos in new[] { await Leer(_requisito.Id, sinGestion), await Leer(_requisito.Id, autorizacion: new SoloLectura()) })
        {
            datos!.Activas.Should().ContainSingle();
            datos.PuedeEditar.Should().BeFalse();
            datos.AdmiteAlta.Should().BeFalse();
        }
    }

    // ── Alta ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Crear_sobre_un_requisito_activo_con_otro_tipo_la_guarda_activa()
    {
        var resultado = await CrearCertificado();

        resultado.EsExitoso.Should().BeTrue();
        _equivalencias.Filas.Should().ContainSingle(e =>
            e.Id == resultado.Valor && e.TipoDocumentoId == _certificado.Id && e.RequisitoId == _requisito.Id && e.Activa);
        _equivalencias.AltasGuardadas.Should().Be(1);
    }

    [Fact]
    public async Task Un_duplicado_activo_da_el_error_de_dominio_y_no_guarda()
    {
        (await CrearCertificado()).EsExitoso.Should().BeTrue();

        var resultado = await CrearCertificado();

        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.YaExiste");
        _equivalencias.Filas.Should().ContainSingle();
        _equivalencias.AltasGuardadas.Should().Be(1);
    }

    [Fact]
    public async Task Si_otra_alta_se_cruza_el_indice_unico_da_el_mismo_error_de_dominio()
    {
        _equivalencias.ChocaConElIndiceUnico = true;

        var resultado = await CrearCertificado();

        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.YaExiste");
        _equivalencias.Filas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_se_crea_la_equivalencia_si_cualquiera_de_los_dos_tipos_esta_archivado(bool archivarElQueCubre)
    {
        (archivarElQueCubre ? _certificado : _formacion).Archivar(sustituto: null);

        var resultado = await CrearCertificado();

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.Invalida");
        resultado.Error.Mensaje.Should().Be("Un tipo de documento archivado no cubre requisitos.");
        _equivalencias.Filas.Should().BeEmpty();
        _equivalencias.AltasGuardadas.Should().Be(0);
    }

    [Theory]
    [InlineData("requisito retirado")]
    [InlineData("el propio tipo")]
    [InlineData("otro sujeto")]
    public async Task Las_guardas_del_dominio_dan_error_y_no_guardan(string caso)
    {
        var tipo = _certificado;
        switch (caso)
        {
            case "requisito retirado":
                _plantilla.RetirarRequisito(_requisito.Id);
                break;
            case "el propio tipo":
                tipo = _formacion;
                break;
            case "otro sujeto":
                tipo = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa);
                break;
        }

        var resultado = await Crear().Handle(new CrearEquivalenciaDocumentalCommand(tipo.Id, _requisito.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.Invalida");
        _equivalencias.Filas.Should().BeEmpty();
        _equivalencias.AltasGuardadas.Should().Be(0);
    }

    [Fact]
    public async Task Un_requisito_de_una_plantilla_retirada_no_recibe_equivalencias()
    {
        _plantilla.Retirar();

        var resultado = await CrearCertificado();

        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.PlantillaRetirada");
        (await Leer(_requisito.Id))!.AdmiteAlta.Should().BeFalse();
        _equivalencias.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tipo_o_un_requisito_que_no_existen_dan_su_error()
    {
        (await Crear().Handle(new CrearEquivalenciaDocumentalCommand(Guid.NewGuid(), _requisito.Id), CancellationToken.None))
            .Error.Codigo.Should().Be("EquivalenciaDocumental.TipoDocumentoNoEncontrado");
        (await Crear().Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, Guid.NewGuid()), CancellationToken.None))
            .Error.Codigo.Should().Be("EquivalenciaDocumental.RequisitoNoEncontrado");
        _equivalencias.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Gestor_CAE_sin_el_Centro_de_la_plantilla_en_su_cartera_no_la_crea_y_no_sabe_si_existe()
    {
        var fueraDeCartera = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centroAjeno], centroIdsParaGestion: [_centroAjeno]);

        var resultado = await CrearCertificado(fueraDeCartera);

        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.RequisitoNoEncontrado",
            "el mismo error que un requisito que no existe: no revela qué hay fuera de la cartera");
        _equivalencias.Filas.Should().BeEmpty();
        _equivalencias.AltasGuardadas.Should().Be(0);
    }

    [Fact]
    public async Task Sobre_una_plantilla_por_Actividad_una_cartera_acotada_no_la_crea()
    {
        var actividad = new CaeManager.Domain.Inbound.CatalogoBase.ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        var requisito = Requisito(plantilla, Tipo("Carné de montador de andamios", AmbitoAplicacion.Trabajador));
        _plantillas.Agregar(plantilla);
        var comando = new CrearEquivalenciaDocumentalCommand(_certificado.Id, requisito.Id);

        (await Crear().Handle(comando, CancellationToken.None)).Error.Codigo.Should().Be("EquivalenciaDocumental.RequisitoNoEncontrado");
        (await Crear(new AlcanceDatosServiceFalso(tieneAccesoTotal: true)).Handle(comando, CancellationToken.None))
            .EsExitoso.Should().BeTrue("vale para todo el Tenant: solo la cambia quien alcanza el Tenant entero");
    }

    [Theory]
    [InlineData(CasoPlantillaAjena.PorRiesgo)]
    [InlineData(CasoPlantillaAjena.ExigenciasDeUnClienteEmpresarialFueraDeCartera)]
    public async Task Sobre_una_plantilla_por_riesgo_o_de_un_Cliente_empresarial_fuera_de_cartera_no_se_crea_y_no_sabe_si_existe(
        CasoPlantillaAjena caso)
    {
        var requisito = RequisitoDePlantillaAjena(caso);
        var comando = new CrearEquivalenciaDocumentalCommand(_certificado.Id, requisito.Id);

        var denegado = await Crear().Handle(comando, CancellationToken.None);

        denegado.Error.Codigo.Should().Be("EquivalenciaDocumental.RequisitoNoEncontrado",
            "el mismo error que un requisito que no existe: no revela qué hay fuera de la cartera");
        _equivalencias.Filas.Should().BeEmpty();
        _equivalencias.AltasGuardadas.Should().Be(0);
        (await Crear(new AlcanceDatosServiceFalso(tieneAccesoTotal: true)).Handle(comando, CancellationToken.None))
            .EsExitoso.Should().BeTrue("control: con alcance sobre el Tenant entero la misma alta se guarda");
    }

    // ── Un requisito N1 es una exigencia legal: no admite equivalencias (2026-12-05) ──────

    [Theory]
    [InlineData(OrigenRequisito.LegalN1)]
    [InlineData(OrigenRequisito.Actividad)]
    public async Task Sobre_un_requisito_N1_visible_da_el_error_propio_y_no_guarda(OrigenRequisito origen)
    {
        var n1 = RequisitoN1(_plantilla, origen);
        (await Leer(n1.Id))!.AdmiteAlta.Should().BeFalse();

        var resultado = await Crear().Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, n1.Id), CancellationToken.None);

        n1.NivelOrigen.Should().Be(NivelExigencia.N1, "control: el requisito es N1");
        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Should().Be(EquivalenciaDocumentalErrores.SobreExigenciaLegal);
        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.SobreExigenciaLegal");
        _equivalencias.Filas.Should().BeEmpty();
        _equivalencias.AltasGuardadas.Should().Be(0);
    }

    [Fact]
    public async Task Sobre_un_requisito_N2_el_mismo_alta_si_se_guarda()
    {
        var n2 = _plantilla.AnadirRequisito(
            Tipo("Convenio de formación sectorial", AmbitoAplicacion.Trabajador), new RequisitoBase("convenio-n2", "Requisito dos", "Convenio de prueba", NivelExigencia.N2),
            AtributosDe(OrigenRequisito.Convenio));
        var n1 = RequisitoN1(_plantilla, OrigenRequisito.LegalN1);

        var sobreN2 = await Crear().Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, n2.Id), CancellationToken.None);
        var sobreN1 = await Crear().Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, n1.Id), CancellationToken.None);

        n2.NivelOrigen.Should().Be(NivelExigencia.N2, "control: el requisito es N2");
        sobreN2.EsExitoso.Should().BeTrue("la guarda es solo de N1: un N2 con el mismo tipo sí admite la equivalencia");
        sobreN1.Error.Should().Be(EquivalenciaDocumentalErrores.SobreExigenciaLegal);
        _equivalencias.Filas.Should().ContainSingle().Which.RequisitoId.Should().Be(n2.Id);
        _equivalencias.AltasGuardadas.Should().Be(1);
    }

    [Fact]
    public async Task Un_requisito_N1_fuera_de_la_cartera_responde_como_inexistente_y_el_orden_de_comprobaciones_se_mantiene()
    {
        var ajena = PlantillaRequisitos.ParaCentro(_centroAjeno);
        var n1Ajeno = RequisitoN1(ajena, OrigenRequisito.LegalN1);
        _plantillas.Agregar(ajena);
        var n1Propio = RequisitoN1(_plantilla, OrigenRequisito.LegalN1);

        var fuera = await Crear().Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, n1Ajeno.Id), CancellationToken.None);
        var sinCapacidad = await Crear(autorizacion: new AutorizacionInboundQueNiega())
            .Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, n1Propio.Id), CancellationToken.None);
        var conAlcanceTotal = await Crear(new AlcanceDatosServiceFalso(tieneAccesoTotal: true))
            .Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, n1Ajeno.Id), CancellationToken.None);

        fuera.Error.Should().Be(EquivalenciaDocumentalErrores.RequisitoNoEncontrado,
            "la cartera se mira antes que el nivel: un error propio de N1 revelaría que existe fuera de la cartera");
        sinCapacidad.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad, "la capacidad se mira antes que el nivel");
        conAlcanceTotal.Error.Should().Be(EquivalenciaDocumentalErrores.SobreExigenciaLegal,
            "control: con el requisito visible, la misma petición sí da el error de N1");
        _equivalencias.Filas.Should().BeEmpty();
        _equivalencias.AltasGuardadas.Should().Be(0);
    }

    [Fact]
    public async Task Sin_capacidad_se_deniega_sin_efectos()
    {
        var crear = await Crear(autorizacion: new AutorizacionInboundQueNiega())
            .Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, _requisito.Id), CancellationToken.None);
        var equivalencia = await EquivalenciaGuardada();
        var retirar = await Retirar(autorizacion: new AutorizacionInboundQueNiega())
            .Handle(new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version), CancellationToken.None);

        crear.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        retirar.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _equivalencias.Filas.Should().ContainSingle().Which.Activa.Should().BeTrue();
        _equivalencias.AltasGuardadas.Should().Be(1, "solo la de preparación");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Retirada ─────────────────────────────────────────────────────────────────────

    private async Task<EquivalenciaDocumental> EquivalenciaGuardada()
    {
        var id = (await CrearCertificado()).Valor;
        return _equivalencias.Filas.Single(e => e.Id == id);
    }

    [Fact]
    public async Task Retirar_la_desactiva_y_deja_volver_a_crearla()
    {
        var equivalencia = await EquivalenciaGuardada();

        var resultado = await Retirar().Handle(
            new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        equivalencia.Activa.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(1);

        var otraVez = await CrearCertificado();
        otraVez.EsExitoso.Should().BeTrue();
        otraVez.Valor.Should().NotBe(equivalencia.Id, "la retirada no se reactiva: queda como histórico y se crea otra");
        _equivalencias.Filas.Where(e => e.Activa).Should().ContainSingle(e => e.Id == otraVez.Valor);
    }

    [Theory]
    [InlineData("plantilla retirada")]
    [InlineData("requisito retirado")]
    public async Task Con_la_plantilla_o_el_requisito_ya_retirados_se_sigue_pudiendo_retirar(string caso)
    {
        var equivalencia = await EquivalenciaGuardada();
        if (caso == "plantilla retirada")
            _plantilla.Retirar();
        else
            _plantilla.RetirarRequisito(_requisito.Id);

        var resultado = await Retirar().Handle(
            new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        equivalencia.Activa.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Retirar_una_ya_retirada_no_cambia_nada()
    {
        var equivalencia = await EquivalenciaGuardada();
        var leida = equivalencia.Version;
        equivalencia.Retirar();
        // En la base, retirarla le da una versión nueva (ConcurrenciaOptimistaInterceptor); quien la leyó antes trae la vieja.
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.Version))!.SetValue(equivalencia, Guid.NewGuid());

        var resultado = await Retirar().Handle(new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, leida), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Retirar_con_una_version_vieja_da_conflicto_y_no_la_retira()
    {
        var equivalencia = await EquivalenciaGuardada();

        var resultado = await Retirar().Handle(
            new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        equivalencia.Activa.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Retirar_fuera_de_la_cartera_responde_como_inexistente_y_no_la_retira()
    {
        var equivalencia = await EquivalenciaGuardada();
        var fueraDeCartera = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centroAjeno], centroIdsParaGestion: [_centroAjeno]);

        var resultado = await Retirar(fueraDeCartera).Handle(
            new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version), CancellationToken.None);
        var inexistente = await Retirar().Handle(
            new RetirarEquivalenciaDocumentalCommand(Guid.NewGuid(), equivalencia.Version), CancellationToken.None);
        var conVersionFalsa = await Retirar(fueraDeCartera).Handle(
            new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.NoEncontrada");
        conVersionFalsa.Error.Codigo.Should().Be("EquivalenciaDocumental.NoEncontrada",
            "la cartera se mira antes que la versión: un conflicto revelaría que existe fuera de la cartera");
        inexistente.Error.Codigo.Should().Be("EquivalenciaDocumental.NoEncontrada");
        equivalencia.Activa.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Retirar_fuera_de_la_cartera_una_ya_retirada_responde_como_inexistente_y_no_como_exito()
    {
        var equivalencia = await EquivalenciaGuardada();
        equivalencia.Retirar();
        var fueraDeCartera = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centroAjeno], centroIdsParaGestion: [_centroAjeno]);

        var resultado = await Retirar(fueraDeCartera).Handle(
            new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version), CancellationToken.None);
        var dentroDeCartera = await Retirar().Handle(
            new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse("un éxito sobre una ya retirada revelaría que existe fuera de la cartera");
        resultado.Error.Codigo.Should().Be("EquivalenciaDocumental.NoEncontrada");
        dentroDeCartera.EsExitoso.Should().BeTrue("control: dentro de la cartera, retirar una ya retirada no cambia nada");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(CasoPlantillaAjena.PorActividad)]
    [InlineData(CasoPlantillaAjena.PorRiesgo)]
    [InlineData(CasoPlantillaAjena.ExigenciasDeUnClienteEmpresarialFueraDeCartera)]
    public async Task Retirar_sobre_una_plantilla_por_Actividad_o_riesgo_o_de_un_Cliente_empresarial_fuera_de_cartera_responde_como_inexistente(
        CasoPlantillaAjena caso)
    {
        var requisito = RequisitoDePlantillaAjena(caso);
        var altaConAlcanceTotal = await Crear(new AlcanceDatosServiceFalso(tieneAccesoTotal: true))
            .Handle(new CrearEquivalenciaDocumentalCommand(_certificado.Id, requisito.Id), CancellationToken.None);
        altaConAlcanceTotal.EsExitoso.Should().BeTrue("preparación");
        var equivalencia = _equivalencias.Filas.Single(e => e.Id == altaConAlcanceTotal.Valor);
        var comando = new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version);

        var denegado = await Retirar().Handle(comando, CancellationToken.None);

        denegado.Error.Codigo.Should().Be("EquivalenciaDocumental.NoEncontrada");
        equivalencia.Activa.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
        (await Retirar(new AlcanceDatosServiceFalso(tieneAccesoTotal: true)).Handle(comando, CancellationToken.None))
            .EsExitoso.Should().BeTrue("control: con alcance sobre el Tenant entero la misma retirada se guarda");
        equivalencia.Activa.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public void Retirar_sin_la_version_leida_no_pasa_la_validacion()
    {
        new RetirarEquivalenciaDocumentalCommandValidator()
            .Validate(new RetirarEquivalenciaDocumentalCommand(Guid.NewGuid())).IsValid.Should().BeFalse();
    }

    // ── La aptitud la usa sin más cambios ─────────────────────────────────────────────

    [Fact]
    public async Task Con_la_equivalencia_activa_un_documento_del_tipo_equivalente_cubre_el_requisito_en_la_aptitud()
    {
        var contratos = new ContratosAccesoQueryContextFalso();
        var contrato = ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null);
        contrato.VincularTenantContratista(_tenantContratista);
        contratos.ListaContratos.Add(contrato);
        var pilar = Guid.NewGuid();
        contratos.SembrarAsignacion(contrato, _tenantContratista, pilar);
        var evidencias = new List<EvidenciaInbound>
        {
            EvidenciaInbound.Registrar(
                new EvidenciaInbound.Procedencia(contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()),
                _certificado.Id, new EvidenciaInbound.Sujeto(pilar, "Pilar Sanjuán Aznar", "12345678Z"),
                new DateOnly(2026, 6, 1), null, soloConclusionAptitud: false, null,
                new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), _usuario, Ahora.UtcDateTime),
        };

        async Task<EstadoAptitudInbound> Estado()
        {
            using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
            var evaluacion = await new EvaluadorAptitudInbound(
                contratos, new EvidenciasQueryContextFalso(evidencias), _plantillasConsulta, _tiposConsulta,
                new AlcanceDatosServiceFalso()).EvaluarAsync(_centro, pilar, CancellationToken.None);
            return evaluacion.Trabajadores.Single().Dto.Estado;
        }

        (await Estado()).Should().Be(EstadoAptitudInbound.NoApto, "control: sin la equivalencia, el certificado no cubre la formación");

        var equivalencia = await EquivalenciaGuardada();
        (await Estado()).Should().Be(EstadoAptitudInbound.Apto);

        await Retirar().Handle(new RetirarEquivalenciaDocumentalCommand(equivalencia.Id, equivalencia.Version), CancellationToken.None);
        (await Estado()).Should().Be(EstadoAptitudInbound.NoApto, "retirada, deja de cubrir");
    }

    private TipoDocumentoDominio Tipo(string nombre, AmbitoAplicacion ambito)
    {
        var tipo = new TipoDocumentoDominio(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        _tipos.Agregar(tipo);
        _tiposConsulta.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    /// <summary>Plantillas que <c>Acotado()</c> no alcanza: cuelgan del Tenant entero o de un Cliente empresarial que no está en su cartera.</summary>
    public enum CasoPlantillaAjena
    {
        PorActividad,
        PorRiesgo,
        ExigenciasDeUnClienteEmpresarialFueraDeCartera,
    }

    private RequisitoPlantilla RequisitoDePlantillaAjena(CasoPlantillaAjena caso)
    {
        var plantilla = caso switch
        {
            CasoPlantillaAjena.PorActividad =>
                PlantillaRequisitos.ParaActividad(new CaeManager.Domain.Inbound.CatalogoBase.ActividadCatalogo("montaje-de-andamios", "Montaje de andamios")),
            CasoPlantillaAjena.PorRiesgo =>
                PlantillaRequisitos.ParaRiesgo(CaeManager.Domain.Inbound.CatalogoBase.RiesgoCatalogo.Nuevo("trabajos-en-altura", "Trabajos en altura")),
            _ => PlantillaRequisitos.ParaExigenciasDe(Guid.NewGuid()),
        };
        // En la plantilla de exigencias de un Cliente empresarial todo requisito es una exigencia N3.
        var origen = caso == CasoPlantillaAjena.ExigenciasDeUnClienteEmpresarialFueraDeCartera
            ? OrigenRequisito.ExigenciaN3
            : OrigenRequisito.PropioTenant;
        var requisito = Requisito(plantilla, Tipo("Carné de montador de andamios", AmbitoAplicacion.Trabajador), origen);
        _plantillas.Agregar(plantilla);
        return requisito;
    }

    private static AtributosRequisito AtributosDe(OrigenRequisito origen) => new(
        origen, ModoVigenciaRequisito.Fija, 12, null, BloqueaAcceso: true, Criterio: null,
        DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);

    private static RequisitoPlantilla Requisito(
        PlantillaRequisitos plantilla, TipoDocumentoDominio tipo, OrigenRequisito origen = OrigenRequisito.PropioTenant) =>
        plantilla.AnadirRequisito(tipo, requisitoBase: null, AtributosDe(origen));

    /// <summary>Un requisito de nivel N1: legal, o de otro origen que adopta una base N1 (su nivel es el más exigente).</summary>
    private RequisitoPlantilla RequisitoN1(PlantillaRequisitos plantilla, OrigenRequisito origen) =>
        plantilla.AnadirRequisito(
            Tipo($"Requisito legal {Guid.NewGuid():N}", AmbitoAplicacion.Trabajador),
            new RequisitoBase($"norma-{Guid.NewGuid():N}", "Requisito uno", "Norma de prueba, art. 1", NivelExigencia.N1),
            AtributosDe(origen));

    /// <summary>Las equivalencias viven en la misma lista que lee la consulta: lo que guarda el comando lo ve la aptitud.</summary>
    private sealed class EquivalenciasRepositorioFalso(List<EquivalenciaDocumental> filas) : IEquivalenciaDocumentalRepository
    {
        private readonly List<EquivalenciaDocumental> _pendientes = [];

        public List<EquivalenciaDocumental> Filas => filas;
        public int AltasGuardadas { get; private set; }

        /// <summary>Simula que otra alta se cruzó: la base rechaza la fila por el índice único y no guarda nada.</summary>
        public bool ChocaConElIndiceUnico { get; set; }

        public Task<EquivalenciaDocumental?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(filas.FirstOrDefault(e => e.Id == id));

        public Task<bool> ExisteActivaAsync(Guid tipoDocumentoId, Guid requisitoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(filas.Any(e => e.Activa && e.TipoDocumentoId == tipoDocumentoId && e.RequisitoId == requisitoId));

        public void Agregar(EquivalenciaDocumental equivalencia) => _pendientes.Add(equivalencia);

        public Task<bool> GuardarAltaAsync(CancellationToken cancellationToken = default)
        {
            if (ChocaConElIndiceUnico)
            {
                _pendientes.Clear();
                return Task.FromResult(false);
            }
            filas.AddRange(_pendientes);
            _pendientes.Clear();
            AltasGuardadas++;
            return Task.FromResult(true);
        }
    }

    private sealed class SoloLectura : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound);
    }

    private sealed class AutorizacionInboundQueNiega : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
