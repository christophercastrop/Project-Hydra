using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio;
using CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;
using TipoDocumentoDominio = CaeManager.Domain.Documentos.TipoDocumento;

namespace CaeManager.Application.Tests.Inbound.Requisitos;

/// <summary>
/// Comandos y consultas de las plantillas de requisitos (B-14). Lo que no está en la cartera del Gestor CAE responde como
/// si no existiera y no guarda nada; las plantillas de Actividad o de riesgo, que valen para todo el Tenant TCE, solo las
/// cambia quien alcanza el Tenant entero; el usuario de portal no ve ni cambia ninguna.
/// </summary>
public class PlantillaRequisitosHandlersTests
{
    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    /// <summary>Con una base del catálogo, el origen puede ser de Actividad (D2: sin base solo propio o N3).</summary>
    private static readonly AtributosRequisito ConBase = Basicos with { Origen = OrigenRequisito.Actividad };

    private readonly Empresa _cliente = Empresa.CrearComoCliente("Cliente empresarial de la cartera", "B10380186", false, null, null);
    private readonly Empresa _otroCliente = Empresa.CrearComoCliente("Cliente empresarial de otra cartera", "B10380202", false, null, null);
    private readonly Centro _centro;
    private readonly Centro _centroAjeno;
    private readonly ActividadCatalogo _actividad = new("actividad-prueba", "Actividad de prueba");
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly TipoDocumentoRepositorioFalso _tipos = new();
    private readonly CatalogoBaseQueryContextFalso _catalogo = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    public PlantillaRequisitosHandlersTests()
    {
        _centro = new Centro(_cliente.Id, _cliente.Id, "Centro de la cartera");
        _centroAjeno = new Centro(_otroCliente.Id, _otroCliente.Id, "Centro de otra cartera");
        _centros.ListaCentros.AddRange([_centro, _centroAjeno]);
        _empresas.ListaEmpresas.AddRange([_cliente, _otroCliente]);
        _catalogo.Actividades.Add(_actividad);
    }

    /// <summary>Un Gestor CAE con cartera acotada: un Centro y un Cliente empresarial.</summary>
    private AlcanceDatosServiceFalso Acotado() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id], centroIdsVisibles: [_centro.Id]);

    private static AlcanceDatosServiceFalso Total() => new(tieneAccesoTotal: true);

    private CrearRequisitoPropioCommandHandler CrearPropio(IAlcanceDatosService alcance,
        IAutorizacionInbound? autorizacion = null, MediatorFalso? mediador = null)
    {
        return new(_plantillas, _tipos, alcance, _unitOfWork, autorizacion ?? new AutorizacionInboundQuePermite(),
            new TransaccionDeComandoFalsa(), new InvalidadorAlcanceInerte(), mediador);
    }

    private static AlcanceDatosServiceFalso Portal() => new(tieneAccesoTotal: false, ladoDeGestion: false, centroIdsParaGestion: []);

    private CrearPlantillaRequisitosCommandHandler Crear(IAlcanceDatosService alcance) =>
        new(_plantillas, _catalogo, _centros, _empresas, alcance, _unitOfWork, new AutorizacionInboundQuePermite(), _tipos);

    private RetirarPlantillaRequisitosCommandHandler RetirarPlantilla(IAlcanceDatosService alcance) =>
        new(_plantillas, alcance, _unitOfWork, new AutorizacionInboundQuePermite(), new TransaccionDeComandoFalsa(), TimeProvider.System);

    private RequisitoPlantilla AdoptarN1(PlantillaRequisitos plantilla)
    {
        var norma = new RequisitoBase("base-legal", "Base legal", "Fundamento", NivelExigencia.N1);
        _catalogo.Requisitos.Add(norma);
        return plantilla.AnadirRequisito(TipoGuardado(), norma, ConBase);
    }

    [Fact]
    public async Task Retirar_una_fila_N1_de_actividad_no_guarda_ni_cambia_la_version()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var fila = AdoptarN1(plantilla);
        var version = plantilla.Version;
        var handler = new RetirarRequisitoPlantillaCommandHandler(_plantillas, Acotado(), _unitOfWork, new AutorizacionInboundQuePermite());

        var resultado = await handler.Handle(new RetirarRequisitoPlantillaCommand(plantilla.Id, fila.Id, version), default);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        fila.Activo.Should().BeTrue();
        plantilla.Version.Should().Be(version);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task Retirar_la_plantilla_depende_del_N1_y_del_contrato_afectado(bool n1, bool mismoCentro, bool permitido)
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        if (n1)
            AdoptarN1(plantilla);
        else
            plantilla.AnadirRequisito(TipoGuardado(), null, Basicos);
        var version = plantilla.Version;
        _plantillas.Contratos.ListaContratos.Add(ContratoAcceso.Crear(_cliente.Id,
            mismoCentro ? _centro.Id : _centroAjeno.Id, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null));

        var resultado = await RetirarPlantilla(Acotado()).Handle(new RetirarPlantillaRequisitosCommand(plantilla.Id, version), default);

        resultado.EsExitoso.Should().Be(permitido);
        plantilla.Activa.Should().Be(!permitido);
        _unitOfWork.VecesGuardado.Should().Be(permitido ? 1 : 0);
        if (!permitido)
        {
            resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
            plantilla.Version.Should().Be(version);
        }
    }

    [Fact]
    public async Task Copiar_no_omite_ni_reactiva_un_N1_retirado_antes_de_la_guarda()
    {
        var origen = PlantillaDe(PlantillaRequisitos.ParaCentro(_centroAjeno.Id));
        var fila = AdoptarN1(origen);
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.Activo))!.SetValue(fila, false);

        var resultado = await Crear(Total()).Handle(Copiar(origen), default);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        fila.Activo.Should().BeFalse();
        _plantillas.Plantillas.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copiar_un_N1_exige_el_bloqueo_y_conserva_el_nivel(bool bloquea)
    {
        var origen = PlantillaDe(PlantillaRequisitos.ParaCentro(_centroAjeno.Id));
        origen.AnadirRequisito(TipoGuardado(), null, Basicos);
        var fila = AdoptarN1(origen);
        if (!bloquea)
            typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.BloqueaAcceso))!.SetValue(fila, false);

        var resultado = await Crear(Total()).Handle(Copiar(origen), default);

        resultado.EsExitoso.Should().Be(bloquea);
        fila.BloqueaAcceso.Should().Be(bloquea);
        _unitOfWork.VecesGuardado.Should().Be(bloquea ? 1 : 0);
        if (bloquea)
        {
            var destino = _plantillas.Plantillas.Single(p => p.Id == resultado.Valor);
            destino.Requisitos.Should().ContainSingle(r => r.NivelOrigen == NivelExigencia.N1
                && r.RequisitoBaseId == fila.RequisitoBaseId && r.BloqueaAcceso && r.Activo);
        }
        else
        {
            resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
            _plantillas.Plantillas.Should().ContainSingle().Which.Should().BeSameAs(origen);
        }
    }

    private CrearPlantillaRequisitosCommand Copiar(PlantillaRequisitos origen) =>
        new(TipoPlantillaRequisitos.DeCentro, _centro.Id) { CopiarRequisitosDe = new(origen.Id, origen.Version) };

    [Fact]
    public async Task Copiar_crea_requisitos_activos_independientes_con_los_criterios_del_origen()
    {
        var origen = PlantillaDe(PlantillaRequisitos.ParaCentro(_centroAjeno.Id));
        var original = origen.AnadirRequisito(TipoGuardado(), null,
            Basicos with { Criterio = "Comprobar el periodo", Equivalencias = ["Alternativa"] });
        origen.RetirarRequisito(origen.AnadirRequisito(TipoGuardado(), null, Basicos).Id);
        var version = origen.Version;

        var resultado = await Crear(Total()).Handle(Copiar(origen), default);

        resultado.EsExitoso.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1);
        var destino = _plantillas.Plantillas.Single(p => p.Id == resultado.Valor);
        var copia = destino.Requisitos.Should().ContainSingle().Which;
        copia.Id.Should().NotBe(original.Id);
        copia.PlantillaId.Should().Be(destino.Id);
        copia.TipoDocumentoId.Should().Be(original.TipoDocumentoId);
        copia.Criterio.Should().Be(original.Criterio);
        copia.BloqueaAcceso.Should().BeTrue();
        copia.Equivalencias.Should().Equal("Alternativa");
        destino.RetirarRequisito(copia.Id);
        original.Activo.Should().BeTrue();
        origen.Version.Should().Be(version);
    }

    [Theory]
    [InlineData("sin cartera")]
    [InlineData("retirada")]
    [InlineData("otra capa")]
    [InlineData("versión obsoleta")]
    [InlineData("sin versión")]
    [InlineData("tipo archivado")]
    public async Task Una_copia_invalida_no_registra_ni_una_plantilla_parcial(string caso)
    {
        var origen = PlantillaDe(caso == "otra capa"
            ? PlantillaRequisitos.ParaActividad(_actividad)
            : PlantillaRequisitos.ParaCentro(_centroAjeno.Id));
        origen.AnadirRequisito(TipoGuardado(), null, Basicos);
        var tipo = TipoGuardado();
        origen.AnadirRequisito(tipo, null, Basicos);
        var solicitud = Copiar(origen);
        switch (caso)
        {
            case "sin versión":
                solicitud = solicitud with { CopiarRequisitosDe = new(origen.Id, Guid.Empty) };
                new CrearPlantillaRequisitosCommandValidator().Validate(solicitud).IsValid.Should().BeFalse();
                break;
            case "versión obsoleta": origen.AnadirRequisito(TipoGuardado(), null, Basicos); break;
            case "retirada": origen.Retirar(); break;
            case "tipo archivado": tipo.Archivar(null); break;
        }

        var resultado = await Crear(caso == "sin cartera" ? Acotado() : Total()).Handle(solicitud, default);

        resultado.EsExitoso.Should().BeFalse();
        _plantillas.Plantillas.Should().ContainSingle().Which.Should().BeSameAs(origen);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private AnadirRequisitoAPlantillaCommandHandler Anadir(IAlcanceDatosService alcance) =>
        new(_plantillas, _tipos, _catalogo, alcance, _unitOfWork, new AutorizacionInboundQuePermite());

    private TipoDocumentoDominio TipoGuardado(GrupoTipoDocumento? grupo = GrupoTipoDocumento.FormacionPrl)
    {
        var tipo = new TipoDocumentoDominio("Tipo de prueba " + Guid.NewGuid().ToString("N")[..6], null, false, 0,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(grupo);
        _tipos.Agregar(tipo);
        return tipo;
    }

    private PlantillaRequisitos PlantillaDe(PlantillaRequisitos plantilla)
    {
        _plantillas.Agregar(plantilla);
        return plantilla;
    }

    // ── Alta de la plantilla ────────────────────────────────────────────────────────

    [Fact]
    public async Task El_alta_por_Centro_admite_los_publicables_aunque_su_Cliente_empresarial_no_este_en_la_cartera()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id],
            centroIdsVisibles: [_centro.Id, _centroAjeno.Id], centroIdsParaGestion: [_centroAjeno.Id]);
        var consulta = new ObtenerCentrosParaPublicarInformacionQueryHandler(
            new AutorizacionInboundQuePermite(), alcance, _centros);
        var ofrecidos = await consulta.Handle(new ObtenerCentrosParaPublicarInformacionQuery(), default);
        ofrecidos!.Select(c => c.Id).Should().Equal([_centroAjeno.Id]);

        foreach (var centro in _centros.ListaCentros)
        {
            var resultado = await Crear(alcance).Handle(new CrearPlantillaRequisitosCommand(
                TipoPlantillaRequisitos.DeCentro, centro.Id), default);
            resultado.EsExitoso.Should().Be(ofrecidos!.Any(c => c.Id == centro.Id));
        }
    }

    [Fact]
    public async Task Crear_la_plantilla_de_un_Centro_de_la_cartera_la_guarda()
    {
        var resultado = await Crear(Acotado()).Handle(
            new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.DeCentro, _centro.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _plantillas.Plantillas.Should().ContainSingle(p => p.Id == resultado.Valor && p.CentroId == _centro.Id);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(TipoPlantillaRequisitos.DeCentro)]
    [InlineData(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial)]
    public async Task Una_referencia_fuera_de_la_cartera_responde_como_inexistente(TipoPlantillaRequisitos tipo)
    {
        var referencia = tipo == TipoPlantillaRequisitos.DeCentro ? _centroAjeno.Id : _otroCliente.Id;

        var resultado = await Crear(Acotado()).Handle(new CrearPlantillaRequisitosCommand(tipo, referencia), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.ReferenciaNoEncontrada");
        _plantillas.Plantillas.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_plantilla_por_Actividad_vale_para_todo_el_Tenant_y_una_cartera_acotada_no_la_crea()
    {
        var acotado = await Crear(Acotado()).Handle(
            new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.PorActividad, _actividad.Id), CancellationToken.None);
        acotado.Error.Codigo.Should().Be("PlantillaRequisitos.ReferenciaNoEncontrada");

        var total = await Crear(Total()).Handle(
            new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.PorActividad, _actividad.Id), CancellationToken.None);
        total.EsExitoso.Should().BeTrue();
        _plantillas.Plantillas.Should().ContainSingle(p => p.ActividadId == _actividad.Id);
    }

    [Fact]
    public async Task Una_Asignacion_de_Cartera_universal_sin_acceso_total_si_cambia_las_plantillas_por_Actividad()
    {
        // AlcanzaElTenantEntero, no TieneAccesoTotal: una cartera universal alcanza el Tenant entero sin acceso total. Con
        // la otra condición este test falla, y con OperaDesdeElLadoDeGestion falla el de la cartera acotada.
        var universal = new AlcanceUniversalSinAccesoTotal();
        (await universal.TieneAccesoTotalAsync()).Should().BeFalse("el instrumento simula de verdad una cartera sin acceso total");

        var resultado = await Crear(universal).Handle(
            new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.PorActividad, _actividad.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _plantillas.Plantillas.Should().ContainSingle(p => p.ActividadId == _actividad.Id);
    }

    /// <summary>Cartera universal vigente: alcanza el Tenant entero, pero no tiene acceso total.</summary>
    private sealed class AlcanceUniversalSinAccesoTotal() : AlcanceDatosServiceFalso(tieneAccesoTotal: false), IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task Las_exigencias_solo_son_de_un_Cliente_empresarial_aunque_el_acceso_sea_total()
    {
        // Una Empresa contratista (sin EsCritico) no es Cliente empresarial: no tiene exigencias N3 que imponer, y el acceso
        // total no filtra por cartera, así que la comprobación tiene que hacerla el comando.
        var contratista = new Empresa("Empresa contratista", "B10380210");
        _empresas.ListaEmpresas.Add(contratista);

        var rechazo = await Crear(Total()).Handle(
            new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, contratista.Id), CancellationToken.None);
        rechazo.Error.Codigo.Should().Be("PlantillaRequisitos.ReferenciaNoEncontrada");
        _plantillas.Plantillas.Should().BeEmpty();

        var alta = await Crear(Total()).Handle(
            new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, _cliente.Id), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        _plantillas.Plantillas.Should().ContainSingle(p => p.ClienteEmpresarialId == _cliente.Id);
    }

    [Fact]
    public void Toda_escritura_sobre_una_plantilla_exige_la_version_leida()
    {
        // Guid.Empty desactiva ConcurrenciaOptimista: el validador lo impide antes de llegar al comando.
        var id = Guid.NewGuid();
        new AnadirRequisitoAPlantillaCommandValidator().Validate(new AnadirRequisitoAPlantillaCommand(id, id, null, Basicos))
            .Errors.Should().Contain(e => e.PropertyName == "Version");
        new EditarRequisitoPlantillaCommandValidator().Validate(new EditarRequisitoPlantillaCommand(id, id, Basicos))
            .Errors.Should().Contain(e => e.PropertyName == "Version");
        new RetirarRequisitoPlantillaCommandValidator().Validate(new RetirarRequisitoPlantillaCommand(id, id))
            .Errors.Should().Contain(e => e.PropertyName == "Version");
        new RetirarPlantillaRequisitosCommandValidator().Validate(new RetirarPlantillaRequisitosCommand(id))
            .Errors.Should().Contain(e => e.PropertyName == "Version");
        new CrearRequisitoPropioCommandValidator()
            .Validate(new CrearRequisitoPropioCommand(id, "Permiso propio", AmbitoAplicacion.Trabajador, null, null, Basicos))
            .Errors.Should().Contain(e => e.PropertyName == "Version");

        new RetirarPlantillaRequisitosCommandValidator().Validate(new RetirarPlantillaRequisitosCommand(id, Guid.NewGuid()))
            .IsValid.Should().BeTrue("con la versión, el control positivo pasa");
    }

    [Fact]
    public async Task El_usuario_de_portal_no_crea_exigencias_de_su_Cliente_empresarial()
    {
        var portal = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id], ladoDeGestion: false);

        var resultado = await Crear(portal).Handle(
            new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, _cliente.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.ReferenciaNoEncontrada");
        _plantillas.Plantillas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_segunda_plantilla_activa_para_la_misma_referencia_se_rechaza()
    {
        var comando = new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.DeCentro, _centro.Id);
        (await Crear(Total()).Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();

        var segunda = await Crear(Total()).Handle(comando, CancellationToken.None);

        segunda.Error.Codigo.Should().Be("PlantillaRequisitos.YaExiste");
        _plantillas.Plantillas.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_Actividad_retirada_o_un_Centro_inexistente_no_reciben_plantilla()
    {
        _actividad.Retirar();

        (await Crear(Total()).Handle(new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.PorActividad, _actividad.Id), CancellationToken.None))
            .Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        (await Crear(Total()).Handle(new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.DeCentro, Guid.NewGuid()), CancellationToken.None))
            .Error.Codigo.Should().Be("PlantillaRequisitos.ReferenciaNoEncontrada");
        _plantillas.Plantillas.Should().BeEmpty();
    }

    // ── Requisitos de la plantilla ──────────────────────────────────────────────────

    [Fact]
    public async Task Anadir_un_requisito_a_una_plantilla_de_la_cartera_lo_guarda()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var tipo = TipoGuardado();

        var resultado = await Anadir(Acotado()).Handle(
            new AnadirRequisitoAPlantillaCommand(plantilla.Id, tipo.Id, null, Basicos, plantilla.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        plantilla.Requisitos.Should().ContainSingle(r => r.Id == resultado.Valor && r.TipoDocumentoId == tipo.Id);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Cada_escritura_sobre_una_plantilla_fuera_de_la_cartera_responde_no_encontrada_sin_guardar()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centroAjeno.Id));
        var tipo = TipoGuardado();
        var requisito = plantilla.AnadirRequisito(tipo, null, Basicos);
        var alcance = Acotado();

        var resultados = new[]
        {
            (Result)await Anadir(alcance).Handle(new AnadirRequisitoAPlantillaCommand(plantilla.Id, TipoGuardado().Id, null, Basicos), CancellationToken.None),
            await new EditarRequisitoPlantillaCommandHandler(_plantillas, _tipos, _catalogo, alcance, _unitOfWork, new AutorizacionInboundQuePermite()).Handle(
                new EditarRequisitoPlantillaCommand(plantilla.Id, requisito.Id, Basicos with { BloqueaAcceso = false }), CancellationToken.None),
            await new RetirarRequisitoPlantillaCommandHandler(_plantillas, alcance, _unitOfWork, new AutorizacionInboundQuePermite()).Handle(
                new RetirarRequisitoPlantillaCommand(plantilla.Id, requisito.Id), CancellationToken.None),
            await RetirarPlantilla(alcance).Handle(
                new RetirarPlantillaRequisitosCommand(plantilla.Id), CancellationToken.None),
            await CrearPropio(alcance).Handle(
                new CrearRequisitoPropioCommand(plantilla.Id, "Permiso de trabajo propio", AmbitoAplicacion.Trabajador, null, null, Basicos),
                CancellationToken.None),
        };

        resultados.Should().AllSatisfy(r => r.Error.Codigo.Should().Be("PlantillaRequisitos.NoEncontrada"));
        _unitOfWork.VecesGuardado.Should().Be(0);
        plantilla.Activa.Should().BeTrue();
        requisito.Activo.Should().BeTrue();
        requisito.BloqueaAcceso.Should().BeTrue();
        _tipos.Tipos.Should().NotContain(t => t.Nombre == "Permiso de trabajo propio");
    }

    [Fact]
    public async Task Una_version_vieja_es_un_conflicto_y_no_guarda()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var versionVieja = plantilla.Version;
        plantilla.AnadirRequisito(TipoGuardado(), null, Basicos);

        var resultado = await Anadir(Total()).Handle(
            new AnadirRequisitoAPlantillaCommand(plantilla.Id, TipoGuardado().Id, null, Basicos, versionVieja), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_tipo_o_un_requisito_de_base_inexistentes_o_pendientes_de_revision_legal_se_rechazan()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var pendiente = new RequisitoBase("a1-prueba", "A1 de prueba", "Fundamento", NivelExigencia.N1, pendienteRevisionLegal: true);
        _catalogo.Requisitos.Add(pendiente);

        (await Anadir(Total()).Handle(new AnadirRequisitoAPlantillaCommand(plantilla.Id, Guid.NewGuid(), null, Basicos), CancellationToken.None))
            .Error.Codigo.Should().Be("PlantillaRequisitos.TipoDocumentoNoEncontrado");
        (await Anadir(Total()).Handle(new AnadirRequisitoAPlantillaCommand(plantilla.Id, TipoGuardado().Id, Guid.NewGuid(), Basicos), CancellationToken.None))
            .Error.Codigo.Should().Be("PlantillaRequisitos.RequisitoBaseNoEncontrado");
        (await Anadir(Total()).Handle(
                new AnadirRequisitoAPlantillaCommand(plantilla.Id, TipoGuardado().Id, pendiente.Id, Basicos with { Origen = OrigenRequisito.LegalN1 }),
                CancellationToken.None))
            .Error.Codigo.Should().Be("PlantillaRequisitos.Invalido", "R-14: A1 y ETT no se adoptan hasta la revisión legal");
        plantilla.Requisitos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task D2_un_requisito_legal_sin_base_se_rechaza_en_el_comando_y_no_guarda()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));

        var resultado = await Anadir(Total()).Handle(
            new AnadirRequisitoAPlantillaCommand(plantilla.Id, TipoGuardado().Id, null, Basicos with { Origen = OrigenRequisito.LegalN1 },
                plantilla.Version),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        plantilla.Requisitos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task R6_una_tolerancia_en_formacion_PRL_se_rechaza_en_el_comando()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));

        var resultado = await Anadir(Total()).Handle(
            new AnadirRequisitoAPlantillaCommand(plantilla.Id, TipoGuardado(GrupoTipoDocumento.FormacionPrl).Id, null, Basicos with { ToleranciaDias = 10 }),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Un tipo del catálogo se pide general, también si el requisito se retiró y se vuelve a añadir.</summary>
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, true)]
    public async Task Un_tipo_del_catalogo_solo_se_anade_general(AmbitoDocumentoRequisito ambito, bool retiradoAntes)
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var tipo = TipoGuardado();
        if (retiradoAntes)
            plantilla.RetirarRequisito(plantilla.AnadirRequisito(tipo, null, Basicos).Id);
        var antes = plantilla.Requisitos.Count;

        var especifico = await Anadir(Acotado()).Handle(
            new AnadirRequisitoAPlantillaCommand(plantilla.Id, tipo.Id, null, Basicos with { AmbitoDocumento = ambito }, plantilla.Version), CancellationToken.None);

        especifico.Error.Codigo.Should().Be("PlantillaRequisitos.SoloDocumentoGeneral");
        plantilla.Requisitos.Should().HaveCount(antes);
        _unitOfWork.VecesGuardado.Should().Be(0);

        (await Anadir(Acotado()).Handle(
            new AnadirRequisitoAPlantillaCommand(plantilla.Id, tipo.Id, null, Basicos, plantilla.Version), CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    /// <summary>Lo guardado se conserva o pasa a general; nunca al revés ni de una forma específica a otra.</summary>
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, AmbitoDocumentoRequisito.GeneralTec, true)]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, AmbitoDocumentoRequisito.EspecificoTce, false)]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, AmbitoDocumentoRequisito.EspecificoCentro, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, AmbitoDocumentoRequisito.EspecificoTce, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, AmbitoDocumentoRequisito.GeneralTec, true)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoTce, AmbitoDocumentoRequisito.EspecificoCentro, false)]
    public async Task Al_editar_el_documento_se_conserva_o_pasa_a_general(AmbitoDocumentoRequisito guardado, AmbitoDocumentoRequisito pedido, bool admite)
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var requisito = plantilla.AnadirRequisito(TipoGuardado(), null, Basicos with { AmbitoDocumento = guardado });

        var resultado = await new EditarRequisitoPlantillaCommandHandler(_plantillas, _tipos, _catalogo, Acotado(), _unitOfWork, new AutorizacionInboundQuePermite(), new(true)).Handle(
            new EditarRequisitoPlantillaCommand(plantilla.Id, requisito.Id, Basicos with { AmbitoDocumento = pedido, Criterio = "Criterio nuevo" }, plantilla.Version),
            CancellationToken.None);

        resultado.EsExitoso.Should().Be(admite);
        if (!admite)
            resultado.Error.Codigo.Should().Be("PlantillaRequisitos.SoloDocumentoGeneral");
        requisito.AmbitoDocumento.Should().Be(admite ? pedido : guardado);
        requisito.Criterio.Should().Be(admite ? "Criterio nuevo" : null);
        _unitOfWork.VecesGuardado.Should().Be(admite ? 1 : 0);
    }

    [Fact]
    public async Task Crear_uno_escrito_a_mano_admite_el_documento_especifico()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));

        var mediador = new MediatorFalso { Respuesta = new ImpactoRequisitoInboundDto(DateTime.UtcNow, 0, 0) { PerdidasDeAcceso = 2, SelloDelImpacto = "actual" } };
        var crear = CrearPropio(Acotado(), mediador: mediador);
        var alta = new CrearRequisitoPropioCommand(plantilla.Id, "Permiso de trabajo propio", AmbitoAplicacion.Trabajador, null, null,
            Basicos with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro }, plantilla.Version);

        (await crear.Handle(alta, CancellationToken.None)).EsExitoso.Should().BeFalse();
        (await crear.Handle(alta with { PerdidasConfirmadas = 1, SelloConfirmado = "actual" }, CancellationToken.None)).EsExitoso.Should().BeFalse();
        plantilla.Requisitos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
        var mismoTotal = alta with { PerdidasConfirmadas = 2 };
        (await crear.Handle(mismoTotal, default)).EsExitoso.Should().BeFalse();
        (await crear.Handle(mismoTotal with { SelloConfirmado = "otro grupo" }, default)).EsExitoso.Should().BeFalse();
        plantilla.Requisitos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
        var resultado = await crear.Handle(mismoTotal with { SelloConfirmado = "actual" }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        plantilla.Requisitos.Should().ContainSingle().Which.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.EspecificoCentro);
    }

    [Fact]
    public async Task Editar_un_requisito_que_adopto_una_base_retirada_despues_conserva_la_base_y_guarda()
    {
        // La base sale del requisito guardado, no del comando, y su carga no filtra por Activo: si alguien la filtrara,
        // la edición volvería a quedar bloqueada con RequisitoBaseNoEncontrado.
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var requisitoBase = new RequisitoBase("requisito-luego-retirado", "Luego retirado", "Fundamento", NivelExigencia.N1);
        _catalogo.Requisitos.Add(requisitoBase);
        var requisito = plantilla.AnadirRequisito(TipoGuardado(), requisitoBase, ConBase);
        requisitoBase.Retirar();

        var resultado = await new EditarRequisitoPlantillaCommandHandler(_plantillas, _tipos, _catalogo, Acotado(), _unitOfWork, new AutorizacionInboundQuePermite(), new(true)).Handle(
            new EditarRequisitoPlantillaCommand(plantilla.Id, requisito.Id, ConBase with { Criterio = "Criterio nuevo" }, plantilla.Version),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        requisito.Criterio.Should().Be("Criterio nuevo");
        requisito.VersionSoloAltasPosteriores.Should().Be(plantilla.Version);
        requisito.RequisitoBaseId.Should().Be(requisitoBase.Id);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Lo_que_exige_la_ley_no_deja_de_ser_obligatorio_aunque_se_pida_por_comando()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var requisitoBase = new RequisitoBase("requisito-legal", "Exigencia legal", "Fundamento", NivelExigencia.N1);
        _catalogo.Requisitos.Add(requisitoBase);
        var requisito = plantilla.AnadirRequisito(TipoGuardado(), requisitoBase, ConBase);
        requisito.NivelOrigen.Should().Be(NivelExigencia.N1);
        requisito.BloqueaAcceso.Should().BeTrue();

        var resultado = await new EditarRequisitoPlantillaCommandHandler(_plantillas, _tipos, _catalogo, Acotado(), _unitOfWork, new AutorizacionInboundQuePermite(), new(true)).Handle(
            new EditarRequisitoPlantillaCommand(plantilla.Id, requisito.Id, ConBase with { BloqueaAcceso = false }, plantilla.Version),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        requisito.BloqueaAcceso.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Lo_que_exige_la_ley_no_se_da_de_alta_sin_bloquear_el_acceso()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var requisitoBase = new RequisitoBase("requisito-legal-alta", "Exigencia legal", "Fundamento", NivelExigencia.N1);
        _catalogo.Requisitos.Add(requisitoBase);

        var resultado = await Anadir(Total()).Handle(
            new AnadirRequisitoAPlantillaCommand(plantilla.Id, TipoGuardado().Id, requisitoBase.Id,
                ConBase with { BloqueaAcceso = false }, plantilla.Version),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        plantilla.Requisitos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void Lo_que_exige_la_ley_tampoco_deja_de_bloquear_con_la_edicion_general()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var requisitoBase = new RequisitoBase("requisito-legal-general", "Exigencia legal", "Fundamento", NivelExigencia.N1);
        var tipo = TipoGuardado();
        var requisito = plantilla.AnadirRequisito(tipo, requisitoBase, ConBase);

        var editar = () => plantilla.EditarRequisitoTambienParaExistentes(
            requisito.Id, tipo, requisitoBase, ConBase with { BloqueaAcceso = false });

        editar.Should().Throw<InvalidOperationException>();
        requisito.BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public async Task Durante_el_relevo_sin_lectores_compatibles_no_se_escriben_revisiones()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var requisito = plantilla.AnadirRequisito(TipoGuardado(), null, Basicos);
        var version = plantilla.Version;
        var editar = new EditarRequisitoPlantillaCommandHandler(_plantillas, _tipos, _catalogo, Acotado(),
            _unitOfWork, new AutorizacionInboundQuePermite());
        var resultado = await editar.Handle(new(plantilla.Id, requisito.Id, Basicos with { Criterio = "Nuevo" }, version), default);
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Requisitos.RelevoEnCurso");
        requisito.VersionSoloAltasPosteriores.Should().BeNull();
        plantilla.Version.Should().Be(version);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_sin_cambios_normalizados_no_genera_una_revision_ni_cambia_la_version()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var valores = Basicos with { Criterio = "Cobertura", Equivalencias = ["Certificado"] };
        var requisito = plantilla.AnadirRequisito(TipoGuardado(), null, valores);
        var version = plantilla.Version;
        var resultado = await new EditarRequisitoPlantillaCommandHandler(
            _plantillas, _tipos, _catalogo, Acotado(), _unitOfWork, new AutorizacionInboundQuePermite(), new(true)).Handle(
            new(plantilla.Id, requisito.Id, valores with { Criterio = " Cobertura ", Equivalencias = [" Certificado "] }, version),
            CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();
        plantilla.Version.Should().Be(version);
        requisito.VersionSoloAltasPosteriores.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Editar_y_retirar_un_requisito_cambian_lo_suyo()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var requisito = plantilla.AnadirRequisito(TipoGuardado(), null, Basicos);

        (await new EditarRequisitoPlantillaCommandHandler(_plantillas, _tipos, _catalogo, Acotado(), _unitOfWork, new AutorizacionInboundQuePermite(), new(true)).Handle(
                new EditarRequisitoPlantillaCommand(plantilla.Id, requisito.Id, Basicos with { BloqueaAcceso = false }), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        requisito.BloqueaAcceso.Should().BeFalse();

        (await new RetirarRequisitoPlantillaCommandHandler(_plantillas, Acotado(), _unitOfWork, new AutorizacionInboundQuePermite()).Handle(
                new RetirarRequisitoPlantillaCommand(plantilla.Id, requisito.Id), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        requisito.Activo.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(2);
    }

    // ── Requisito propio ────────────────────────────────────────────────────────────

    [Fact]
    public async Task El_alta_general_se_detiene_si_empieza_la_cobertura_al_consultar_el_nombre()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var autorizacion = new GestionSinCobertura();
        _tipos.AlConsultarNombre = () => autorizacion.HayGestorCae = true;
        var alta = new CrearRequisitoPropioCommand(plantilla.Id, "Permiso", AmbitoAplicacion.Trabajador, null, null,
            Basicos, plantilla.Version);

        var resultado = await CrearPropio(Acotado(), autorizacion).Handle(alta, default);

        autorizacion.HayGestorCae.Should().BeTrue();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        plantilla.Requisitos.Should().BeEmpty();
        _tipos.Tipos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private sealed class GestionSinCobertura : IAutorizacionInbound
    {
        public bool HayGestorCae { get; set; }

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.GestionarInbound && !HayGestorCae);
    }

    [Fact]
    public async Task El_alta_especifica_rechaza_la_previa_si_cambian_las_perdidas_al_consultar_el_nombre()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var previa = new ImpactoRequisitoInboundDto(DateTime.UtcNow, 0, 0) { PerdidasDeAcceso = 0, SelloDelImpacto = "antes" };
        var mediador = new MediatorFalso { Respuesta = previa };
        _tipos.AlConsultarNombre = () => mediador.Respuesta = previa with { PerdidasDeAcceso = 1, SelloDelImpacto = "después" };
        var alta = new CrearRequisitoPropioCommand(plantilla.Id, "Permiso", AmbitoAplicacion.Trabajador, null, null,
            Basicos with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro }, plantilla.Version)
        { PerdidasConfirmadas = 0, SelloConfirmado = "antes" };

        var resultado = await CrearPropio(Acotado(), mediador: mediador).Handle(alta, default);

        resultado.Error.Codigo.Should().Be("PlantillaRequisitos.Invalido");
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<ObtenerImpactoRequisitoInboundQuery>();
        plantilla.Requisitos.Should().BeEmpty();
        _tipos.Tipos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_requisito_propio_crea_su_tipo_de_documento_con_sus_alias_y_fuerza_el_origen()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));

        var resultado = await CrearPropio(Acotado()).Handle(
            new CrearRequisitoPropioCommand(plantilla.Id, "Permiso de trabajo en caliente", AmbitoAplicacion.Trabajador,
                ["Permiso de soldadura"], "Lo pide el Centro", Basicos with { Origen = OrigenRequisito.LegalN1 }),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var tipo = _tipos.Tipos.Should().ContainSingle(t => t.Nombre == "Permiso de trabajo en caliente").Subject;
        tipo.Aliases.Select(a => a.Texto).Should().Equal("Permiso de soldadura");
        tipo.Requerido.Should().Be(RequisitoDocumental.No);
        tipo.Naturaleza.Should().Be(NaturalezaJuridica.RequisitoCliente);
        var requisito = plantilla.Requisitos.Should().ContainSingle().Subject;
        requisito.Origen.Should().Be(OrigenRequisito.PropioTenant, "quien llama no elige el origen de un requisito propio");
        requisito.TipoDocumentoId.Should().Be(tipo.Id);
        requisito.RequisitoBaseId.Should().BeNull();
    }

    [Fact]
    public async Task D15_un_requisito_propio_en_las_exigencias_del_Cliente_empresarial_es_exigencia_N3()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaExigenciasDe(_cliente.Id));

        var resultado = await CrearPropio(Acotado()).Handle(
            new CrearRequisitoPropioCommand(plantilla.Id, "Curso interno del Cliente empresarial", AmbitoAplicacion.Trabajador, null, null, Basicos),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        plantilla.Requisitos.Should().ContainSingle().Which.Origen.Should().Be(OrigenRequisito.ExigenciaN3);
    }

    [Fact]
    public async Task Un_requisito_propio_con_un_nombre_que_ya_existe_o_con_tolerancia_no_crea_nada()
    {
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var existente = TipoGuardado();
        var handler = CrearPropio(Total());

        (await handler.Handle(new CrearRequisitoPropioCommand(plantilla.Id, existente.Nombre.ToUpperInvariant(), AmbitoAplicacion.Trabajador, null, null, Basicos),
                CancellationToken.None))
            .Error.Codigo.Should().Be("PlantillaRequisitos.NombreDuplicado");
        (await handler.Handle(new CrearRequisitoPropioCommand(plantilla.Id, "Nuevo con tolerancia", AmbitoAplicacion.Trabajador, null, null,
                Basicos with { ToleranciaDias = 10 }), CancellationToken.None))
            .Error.Codigo.Should().Be("PlantillaRequisitos.Invalido", "nace con la sensibilidad de salud: sin tolerancia (R-6)");

        _tipos.Tipos.Should().ContainSingle();
        plantilla.Requisitos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Lecturas ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Por_puesto_no_se_ofrece_en_el_listado_el_detalle_ni_las_equivalencias()
    {
        var puesto = PuestoCatalogo.Nuevo("montaje", "Montaje");
        var plantilla = PlantillaDe(PlantillaRequisitos.ParaPuesto(puesto));
        var requisito = plantilla.AnadirRequisito(TipoGuardado(), null, Basicos);
        var contexto = new PlantillasRequisitosQueryContextFalso(_plantillas);
        var permisos = new AutorizacionInboundQuePermite();

        var lista = await new ObtenerPlantillasRequisitosQueryHandler(contexto, Total(), permisos)
            .Handle(new(TipoPlantillaRequisitos.PorPuesto), CancellationToken.None);
        lista.TotalElementos.Should().Be(0);
        (await new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, Total(), permisos)
            .Handle(new(plantilla.Id), CancellationToken.None)).Should().BeNull();
        (await new ObtenerEquivalenciasDocumentalesQueryHandler(contexto, Total(), permisos)
            .Handle(new(requisito.Id), CancellationToken.None)).Should().BeNull();
        (await Crear(Total()).Handle(new(TipoPlantillaRequisitos.PorPuesto, puesto.Id), CancellationToken.None))
            .EsExitoso.Should().BeFalse();
    }

    [Fact]
    public async Task El_listado_solo_ensena_lo_de_la_cartera_y_las_plantillas_de_todo_el_Tenant()
    {
        var porActividad = PlantillaDe(PlantillaRequisitos.ParaActividad(_actividad));
        var deCentro = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        PlantillaDe(PlantillaRequisitos.ParaCentro(_centroAjeno.Id));
        var exigencias = PlantillaDe(PlantillaRequisitos.ParaExigenciasDe(_cliente.Id));
        PlantillaDe(PlantillaRequisitos.ParaExigenciasDe(_otroCliente.Id));
        var contexto = new PlantillasRequisitosQueryContextFalso(_plantillas);

        var acotado = await new ObtenerPlantillasRequisitosQueryHandler(contexto, Acotado(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerPlantillasRequisitosQuery(), CancellationToken.None);
        var total = await new ObtenerPlantillasRequisitosQueryHandler(contexto, Total(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerPlantillasRequisitosQuery(), CancellationToken.None);
        var portal = await new ObtenerPlantillasRequisitosQueryHandler(contexto, Portal(), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerPlantillasRequisitosQuery(), CancellationToken.None);

        acotado.Elementos.Select(p => p.Id).Should().BeEquivalentTo([porActividad.Id, deCentro.Id, exigencias.Id]);
        acotado.TotalElementos.Should().Be(3);
        acotado.Altas!.PorActividadORiesgo.Should().BeFalse();
        acotado.Altas.Centros.Should().BeEquivalentTo(new[] { _centro.Id });
        acotado.Altas.ClientesEmpresariales.Should().BeEquivalentTo(new[] { _cliente.Id });
        total.TotalElementos.Should().Be(5);
        total.Altas!.PorActividadORiesgo.Should().BeTrue();
        portal.Elementos.Should().BeEmpty();
        portal.Altas.Should().BeNull();
    }

    // Mutación: confundir visibilidad con gestión, o exigir acceso total a una Asignación de Cartera universal.
    [Fact]
    public async Task El_detalle_distingue_la_cartera_acotada_la_universal_y_el_Centro_solo_visible()
    {
        var actividad = PlantillaDe(PlantillaRequisitos.ParaActividad(_actividad));
        var riesgo = PlantillaDe(PlantillaRequisitos.ParaRiesgo(RiesgoCatalogo.Nuevo("altura", "Altura")));
        var centro = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        var contexto = new PlantillasRequisitosQueryContextFalso(_plantillas);
        var permisos = new AutorizacionInboundQuePermite();
        var acotada = new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, Acotado(), permisos);
        var universal = new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, new AlcanceUniversalSinAccesoTotal(), permisos);
        foreach (var plantilla in new[] { actividad, riesgo })
        {
            (await acotada.Handle(new(plantilla.Id), CancellationToken.None))!.PuedeEditar.Should().BeFalse();
            (await universal.Handle(new(plantilla.Id), CancellationToken.None))!.PuedeEditar.Should().BeTrue();
        }

        (await acotada.Handle(new(centro.Id), CancellationToken.None))!.PuedeEditar.Should().BeTrue();
        var soloVisible = new AlcanceDatosServiceFalso(false, centroIdsVisibles: [_centro.Id], centroIdsParaGestion: []);
        var detalle = await new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, soloVisible, permisos)
            .Handle(new(centro.Id), CancellationToken.None);
        detalle!.PuedeEditar.Should().BeFalse();
        var lista = await new ObtenerPlantillasRequisitosQueryHandler(contexto, soloVisible, permisos)
            .Handle(new(), CancellationToken.None);
        lista.Altas!.Centros.Should().BeEmpty();

        // Mutación: sustituir «el Tenant entero» por «acceso total» en el alta por Actividad o riesgo.
        var listaUniversal = await new ObtenerPlantillasRequisitosQueryHandler(contexto, new AlcanceUniversalSinAccesoTotal(), permisos)
            .Handle(new(), CancellationToken.None);
        listaUniversal.Altas!.PorActividadORiesgo.Should().BeTrue();

        // Mutación: no exigir que la plantilla esté activa para proyectar la capacidad de editar.
        actividad.Retirar();
        (await universal.Handle(new(actividad.Id), CancellationToken.None))!.PuedeEditar.Should().BeFalse();
    }

    private sealed class SoloLectura : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound);
    }

    // Mutación: deducir la capacidad GestionarInbound de la cobertura completa del Tenant.
    [Fact]
    public async Task Sin_GestionarInbound_se_puede_consultar_pero_no_crear_ni_editar()
    {
        var actividad = PlantillaDe(PlantillaRequisitos.ParaActividad(_actividad));
        var contexto = new PlantillasRequisitosQueryContextFalso(_plantillas);
        var lista = await new ObtenerPlantillasRequisitosQueryHandler(contexto, Total(), new SoloLectura())
            .Handle(new(), CancellationToken.None);
        lista.Elementos.Should().ContainSingle();
        lista.Altas.Should().BeNull();
        var detalle = await new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, Total(), new SoloLectura())
            .Handle(new(actividad.Id), CancellationToken.None);
        detalle!.PuedeEditar.Should().BeFalse();
    }

    [Fact]
    public async Task El_detalle_de_una_plantilla_ajena_o_para_el_portal_es_nulo()
    {
        var ajena = PlantillaDe(PlantillaRequisitos.ParaCentro(_centroAjeno.Id));
        var propia = PlantillaDe(PlantillaRequisitos.ParaCentro(_centro.Id));
        propia.AnadirRequisito(TipoGuardado(), null, Basicos with
        {
            BaseNormativa = "Norma",
            ReferenciaNormativa = "Referencia",
            BloqueaPago = true
        });
        var contexto = new PlantillasRequisitosQueryContextFalso(_plantillas);

        (await new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, Acotado(), new AutorizacionInboundQuePermite()).Handle(new(ajena.Id), CancellationToken.None))
            .Should().BeNull();
        (await new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, Portal(), new AutorizacionInboundQuePermite()).Handle(new(propia.Id), CancellationToken.None))
            .Should().BeNull();
        var detalle = await new ObtenerPlantillaRequisitosPorIdQueryHandler(contexto, Acotado(), new AutorizacionInboundQuePermite()).Handle(new(propia.Id), CancellationToken.None);
        detalle!.ReferenciaId.Should().Be(_centro.Id);
        var requisito = detalle.Requisitos.Should().ContainSingle().Which;
        requisito.BloqueaPago.Should().BeTrue();
        requisito.BaseNormativa.Should().Be("Norma");
        requisito.ReferenciaNormativa.Should().Be("Referencia");
    }

    [Fact]
    public async Task D28_la_sugerencia_encuentra_un_tipo_por_su_alias_y_un_requisito_de_base_activo()
    {
        var tipos = new TiposDocumentoQueryContextFalso();
        var conAlias = new TipoDocumentoDominio("Relación nominal de trabajadores", null, false, 0, AmbitoAplicacion.Empresa);
        var otro = new TipoDocumentoDominio("Seguro de responsabilidad civil", null, false, 0, AmbitoAplicacion.Empresa);
        tipos.ListaTiposDocumento.AddRange([conAlias, otro]);
        tipos.ListaTiposDocumentoAlias.Add(new TipoDocumentoAlias(conAlias.Id, "RNT"));
        var baseActivo = new RequisitoBase("rnt-base", "RNT", "Fundamento", NivelExigencia.N1);
        var basePendiente = new RequisitoBase("rnt-pendiente", "RNT pendiente", "Fundamento", NivelExigencia.N1, pendienteRevisionLegal: true);
        _catalogo.Requisitos.AddRange([baseActivo, basePendiente]);

        var sugerencias = await new BuscarRequisitosParecidosQueryHandler(tipos, _catalogo, Acotado(), new AutorizacionInboundQuePermite())
            .Handle(new BuscarRequisitosParecidosQuery("rnt"), CancellationToken.None);
        var paraElPortal = await new BuscarRequisitosParecidosQueryHandler(tipos, _catalogo, Portal(), new AutorizacionInboundQuePermite())
            .Handle(new BuscarRequisitosParecidosQuery("rnt"), CancellationToken.None);

        sugerencias.Select(s => s.Id).Should().Contain([conAlias.Id, baseActivo.Id]).And.NotContain([otro.Id]);
        sugerencias.Should().ContainSingle(s => s.Id == conAlias.Id).Which.CoincideCon.Should().Be("RNT");
        paraElPortal.Should().BeEmpty();
    }
}
