using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;
using TipoDocumentoDominio = CaeManager.Domain.Documentos.TipoDocumento;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Commands de B15b-5 sobre el contrato de acceso: ajustes de requisito (crear, cambiar, acabar, anular) y Actividades (añadir,
/// quitar), con «retirar con fecha, sin borrado». Lo ya vivido no cambia (D-1 a, D-2); un contrato fuera de la cartera del
/// Gestor CAE responde como si no existiera y no guarda nada; un choque con la exclusión por periodo (23P01) es un error de
/// negocio, no un 500.
/// </summary>
public class RetirarConFechaCommandsTests
{
    /// <summary>Hoy, a media mañana en Madrid.</summary>
    private static readonly DateOnly Hoy = new(2026, 6, 10);
    private static readonly DateOnly Manana = Hoy.AddDays(1);
    private static readonly TimeProvider Reloj = new RelojFijo(new DateTimeOffset(2026, 6, 10, 8, 0, 0, TimeSpan.Zero));

    /// <summary>22:30 UTC del 10/6: en Madrid ya es el 11.</summary>
    private static readonly TimeProvider NocheUtc = new RelojFijo(new DateTimeOffset(2026, 6, 10, 22, 30, 0, TimeSpan.Zero));

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private static readonly ValoresModificadosRequisito NoBloquea = new(null, null, null, BloqueaAcceso: false);

    private static readonly AtributosInclusionRequisito Inclusion = new(
        ModoVigenciaRequisito.LaPoneElDocumento, null, null, BloqueaAcceso: true, TiposContratacion.Todos, BloqueaPago: false,
        Criterio: null, AmbitoDocumentoRequisito.GeneralTec);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _otroCliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _centroAjeno = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _contratos = new();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratosContext = new();
    private readonly AjustesFalsos _ajustes;
    private readonly ActividadesFalsas _actividades = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly TipoDocumentoRepositorioFalso _tipos = new();
    private readonly CatalogoBaseQueryContextFalso _catalogo = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly ActividadCatalogo _actividad = new("actividad-prueba", "Actividad de prueba");

    public RetirarConFechaCommandsTests()
    {
        _catalogo.Actividades.Add(_actividad);
        _ajustes = new(new PlantillasRequisitosQueryContextFalso(_plantillas), _contratosContext);
    }

    /// <summary>Un Gestor CAE con cartera acotada a un Cliente empresarial y su Centro.</summary>
    private AlcanceDatosServiceFalso Acotado() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro]);

    private AlcanceDatosServiceFalso Portal() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro], ladoDeGestion: false);

    private ContratoAcceso Contrato(DateOnly inicio, Guid? cliente = null, DateOnly? fin = null, bool pendienteDeConfirmar = false)
    {
        var contrato = ContratoAcceso.Crear(cliente ?? _cliente, _centro, Guid.NewGuid(), inicio, fin, null, pendienteDeConfirmar: pendienteDeConfirmar);
        TenantDeEntidad.Fijar(contrato, _tenant);
        _contratos.Agregar(contrato);
        _contratosContext.ListaContratos.Add(contrato);
        return contrato;
    }

    private ContratoAcceso Empezado(Guid? cliente = null, DateOnly? fin = null) => Contrato(new DateOnly(2026, 3, 1), cliente, fin);

    private ContratoAcceso SinEmpezar() => Contrato(new DateOnly(2026, 7, 1));

    private (RequisitoPlantilla Requisito, TipoDocumentoDominio Tipo) Requisito(
        PlantillaRequisitos? plantilla = null, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
    {
        var tipo = Tipo(ambito);
        plantilla ??= PlantillaRequisitos.ParaCentro(_centro);
        _plantillas.Agregar(plantilla);
        // En la plantilla de exigencias del Cliente empresarial todo requisito es una exigencia N3 (D-15).
        var atributos = plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial
            ? Basicos with { Origen = OrigenRequisito.ExigenciaN3 }
            : Basicos;
        return (plantilla.AnadirRequisito(tipo, null, atributos), tipo);
    }

    private TipoDocumentoDominio Tipo(AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
    {
        var tipo = new TipoDocumentoDominio("Tipo " + Guid.NewGuid().ToString("N")[..6], null, false, 0,
            ambito, sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        _tipos.Agregar(tipo);
        return tipo;
    }

    private AjusteRequisitoContrato Ajuste(ContratoAcceso contrato, DateOnly desde, DateOnly? hasta = null)
    {
        var (requisito, tipo) = Requisito();
        var ajuste = AjusteRequisitoContrato.Modificar(contrato.Id, requisito, tipo, NoBloquea, "Motivo", _usuario, desde, hasta, desde);
        _ajustes.Agregar(ajuste);
        return ajuste;
    }

    private static DbUpdateException Solape() => new("exclusión", new ExcepcionPostgres("23P01"));

    // ── Handlers ─────────────────────────────────────────────────────────────────────

    private CrearAjusteRequisitoContratoCommandHandler Crear(IAlcanceDatosService alcance, IAutorizacionInbound? puerta = null, TimeProvider? reloj = null) =>
        new(_ajustes, _contratos, new PlantillasRequisitosQueryContextFalso(_plantillas), _contratosContext, _tipos, alcance,
            new CurrentUserServiceFalso(_usuario), _transaccion, _unitOfWork, reloj ?? Reloj, puerta ?? new AutorizacionInboundQuePermite());

    private CambiarAjusteRequisitoContratoCommandHandler Cambiar(IAlcanceDatosService alcance, TimeProvider? reloj = null) =>
        new(_ajustes, _contratos, new PlantillasRequisitosQueryContextFalso(_plantillas), _contratosContext, _tipos, alcance,
            new CurrentUserServiceFalso(_usuario), _transaccion, _unitOfWork, reloj ?? Reloj, new AutorizacionInboundQuePermite());

    private AcabarAjusteRequisitoContratoCommandHandler Acabar(IAlcanceDatosService alcance, TimeProvider? reloj = null) =>
        new(_ajustes, _contratos, alcance, _transaccion, _unitOfWork, reloj ?? Reloj, new AutorizacionInboundQuePermite());

    private AnularAjusteRequisitoContratoCommandHandler Anular(IAlcanceDatosService alcance, TimeProvider? reloj = null) =>
        new(_ajustes, _contratos, alcance, new CurrentUserServiceFalso(_usuario), _transaccion, _unitOfWork, reloj ?? Reloj,
            new AutorizacionInboundQuePermite());

    private AnadirActividadContratoCommandHandler Anadir(IAlcanceDatosService alcance, IAutorizacionInbound? puerta = null, TimeProvider? reloj = null) =>
        new(_contratos, _actividades, _catalogo, alcance, new CurrentUserServiceFalso(_usuario), _transaccion, _unitOfWork, reloj ?? Reloj,
            puerta ?? new AutorizacionInboundQuePermite(), new Configuracion.TenantActualFijo(_tenant),
            new InvalidadorAlcanceInerte(), _contratosContext);

    private QuitarActividadContratoCommandHandler Quitar(IAlcanceDatosService alcance, IAutorizacionInbound? puerta = null) =>
        new(_contratos, _actividades, alcance, new CurrentUserServiceFalso(_usuario), _unitOfWork, Reloj,
            puerta ?? new AutorizacionInboundQuePermite(), new Configuracion.TenantActualFijo(_tenant),
            new InvalidadorAlcanceInerte(), _contratosContext, _transaccion);

    private CrearAjusteRequisitoContratoCommand Modificacion(ContratoAcceso contrato, Guid requisitoId, DateOnly desde) =>
        new(contrato.Id, requisitoId, NoBloquea, null, null, "Exigencia del contrato", desde, null);

    // ── Serialización con el cierre del contrato (E05b) ─────────────────────────────

    public enum EscritorQueExigeAbierto { CrearAjuste, EditarAjusteFuturo, SustituirAjusteEnVigor, AlargarAjuste, AnadirActividad }

    /// <summary>
    /// El cierre confirma mientras el escritor espera el bloqueo del contrato: el escritor lo lee cerrado, lo rechaza y no
    /// guarda. Leer el contrato sin el bloqueo (antes del cierre) lo vería abierto y guardaría.
    /// </summary>
    [Theory]
    [InlineData(EscritorQueExigeAbierto.CrearAjuste)]
    [InlineData(EscritorQueExigeAbierto.EditarAjusteFuturo)]
    [InlineData(EscritorQueExigeAbierto.SustituirAjusteEnVigor)]
    [InlineData(EscritorQueExigeAbierto.AlargarAjuste)]
    [InlineData(EscritorQueExigeAbierto.AnadirActividad)]
    public async Task Un_cierre_que_confirma_durante_la_espera_del_bloqueo_impide_la_escritura(EscritorQueExigeAbierto escritor)
    {
        var contrato = Empezado(fin: new DateOnly(2026, 12, 31));
        var (requisito, _) = Requisito();
        var futuro = Ajuste(contrato, Hoy.AddDays(5), Hoy.AddDays(10));
        var enVigor = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy.AddDays(10));
        var antes = _ajustes.Lista.Select(a => (a.Id, a.VigenteDesde, a.VigenteHasta, a.Version)).ToList();
        _contratos.CierreMientrasEspera = c => c.Finalizar(Hoy, Hoy);

        Result resultado = escritor switch
        {
            EscritorQueExigeAbierto.CrearAjuste =>
                await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None),
            EscritorQueExigeAbierto.EditarAjusteFuturo => await Cambiar(Acotado()).Handle(
                new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Otro motivo", Hoy.AddDays(6), Hoy.AddDays(20),
                    futuro.Version), CancellationToken.None),
            EscritorQueExigeAbierto.SustituirAjusteEnVigor => await Cambiar(Acotado()).Handle(
                new CambiarAjusteRequisitoContratoCommand(enVigor.Id, NoBloquea, null, "Otro motivo", null, Hoy.AddDays(20),
                    enVigor.Version), CancellationToken.None),
            EscritorQueExigeAbierto.AlargarAjuste => await Acabar(Acotado()).Handle(
                new AcabarAjusteRequisitoContratoCommand(enVigor.Id, Hoy.AddDays(20), enVigor.Version), CancellationToken.None),
            _ => await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None),
        };

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida",
            "el contrato que el escritor lee después del bloqueo ya está cerrado");
        _contratos.Bloqueados.Should().Equal([contrato.Id], "el contrato se lee una vez y bloqueado frente al cierre");
        _unitOfWork.VecesGuardado.Should().Be(0);
        _ajustes.Lista.Select(a => (a.Id, a.VigenteDesde, a.VigenteHasta, a.Version)).Should().Equal(antes);
        _actividades.Lista.Should().BeEmpty();
    }

    /// <summary>Acortar un ajuste sigue permitido con el contrato cerrado, también si el cierre confirma durante la espera.</summary>
    [Fact]
    public async Task Acortar_un_ajuste_sigue_permitido_aunque_el_cierre_confirme_durante_la_espera()
    {
        var contrato = Empezado(fin: new DateOnly(2026, 12, 31));
        var enVigor = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy.AddDays(10));
        _contratos.CierreMientrasEspera = c => c.Finalizar(Hoy, Hoy);

        var resultado = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(enVigor.Id, Hoy, enVigor.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _contratos.Contratos.Single(c => c.Id == contrato.Id).EstaAbierto.Should().BeFalse();
        enVigor.VigenteHasta.Should().Be(Hoy);
        _contratos.Bloqueados.Should().Equal([contrato.Id]);
    }

    // ── Crear ajuste ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Crear_una_modificacion_desde_manana_la_guarda()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        var ajuste = _ajustes.Lista.Should().ContainSingle().Subject;
        ajuste.Id.Should().Be(resultado.Valor);
        (ajuste.ContratoAccesoId, ajuste.RequisitoId, ajuste.VigenteDesde, ajuste.AutorUsuarioId)
            .Should().Be((contrato.Id, (Guid?)requisito.Id, Manana, _usuario));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Solo_el_N1_de_una_plantilla_que_alcanza_al_contrato_impide_la_rebaja()
    {
        var contrato = Empezado();
        var tipo = Tipo();
        var consulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        var aviso = Inclusion with { BloqueaAcceso = false };
        foreach (var centro in new[] { _centroAjeno, _centro })
        {
            var plantilla = PlantillaRequisitos.ParaCentro(centro);
            _plantillas.Agregar(plantilla);
            plantilla.AnadirRequisito(tipo, new RequisitoBase("base-legal", "Base legal", "Fundamento", NivelExigencia.N1),
                Basicos with { Origen = OrigenRequisito.Actividad });

            var rebaja = await RequisitosN1DelContrato.RebajaAlIncluirAsync(consulta, _contratosContext, contrato, tipo.Id, aviso, default);
            rebaja.Should().Be(centro == contrato.CentroId);
        }
    }

    [Fact]
    public async Task Una_inclusion_que_bloquea_respeta_la_vigencia_N1_de_este_contrato()
    {
        var contrato = Empezado();
        var tipo = Tipo();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _plantillas.Agregar(plantilla);
        var fila = plantilla.AnadirRequisito(tipo, new RequisitoBase("base-legal", "Base legal", "Fundamento", NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.Actividad, ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 12 });
        var anterior = RevisionRequisito.AntesDeEditar(fila, contrato.OrdenAltaRequisitos, false) with { VigenciaMeses = 3 };
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.HistorialEdiciones))!
            .SetValue(fila, new HistorialRequisito([anterior]));
        var seis = Inclusion with { ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 6 };
        var alta = new CrearAjusteRequisitoContratoCommand(contrato.Id, null, null, tipo.Id, seis, "Motivo", Manana, null);

        var rechazo = await Crear(Acotado()).Handle(alta, default);
        rechazo.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        _unitOfWork.VecesGuardado.Should().Be(0);
        _ajustes.Lista.Should().BeEmpty();

        var masEstricto = alta with { Atributos = seis with { VigenciaMeses = 2 } };
        (await Crear(Acotado()).Handle(masEstricto, default)).EsExitoso.Should().BeTrue();
        var ajuste = _ajustes.Lista.Single();
        var cambio = new CambiarAjusteRequisitoContratoCommand(ajuste.Id, null, seis, "Motivo", null, null, ajuste.Version);
        (await Cambiar(Acotado()).Handle(cambio, default)).Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        ajuste.VigenciaMeses.Should().Be(2);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_ajuste_anterior_que_rebaja_un_N1_se_puede_acortar_pero_no_prorrogar(bool incluir)
    {
        var contrato = Empezado();
        var tipo = Tipo();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _plantillas.Agregar(plantilla);
        var fila = plantilla.AnadirRequisito(tipo, new RequisitoBase("base-legal", "Base legal", "Fundamento", NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.Actividad });
        var ajuste = incluir
            ? AjusteRequisitoContrato.Incluir(contrato.Id, tipo, Inclusion with { BloqueaAcceso = false }, "Motivo", _usuario, Hoy, Manana, Hoy)
            : AjusteRequisitoContrato.Modificar(contrato.Id, fila, tipo, NoBloquea with { BloqueaAcceso = true }, "Motivo", _usuario, Hoy, Manana, Hoy);
        if (!incluir)
            typeof(AjusteRequisitoContrato).GetProperty(nameof(AjusteRequisitoContrato.BloqueaAcceso))!.SetValue(ajuste, false);
        _ajustes.Agregar(ajuste);
        var prorroga = new AcabarAjusteRequisitoContratoCommand(ajuste.Id, null, ajuste.Version);

        (await Acabar(Acotado()).Handle(prorroga, default)).Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        ajuste.VigenteHasta.Should().Be(Manana);
        _unitOfWork.VecesGuardado.Should().Be(0);
        (await Acabar(Acotado()).Handle(prorroga with { UltimoDia = Hoy }, default)).EsExitoso.Should().BeTrue();
        ajuste.VigenteHasta.Should().Be(Hoy);
    }

    [Fact]
    public async Task Modificar_un_N1_antiguo_en_aviso_solo_permite_endurecer_el_bloqueo()
    {
        var contrato = Empezado();
        var tipo = Tipo();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _plantillas.Agregar(plantilla);
        var fila = plantilla.AnadirRequisito(tipo, new RequisitoBase("base-legal", "Base legal", "Fundamento", NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.Actividad });
        typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.BloqueaAcceso))!.SetValue(fila, false);
        var aviso = new CrearAjusteRequisitoContratoCommand(contrato.Id, fila.Id, NoBloquea, null, null, "Motivo", Manana, null);

        var rechazo = await Crear(Acotado()).Handle(aviso, default);
        rechazo.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        _unitOfWork.VecesGuardado.Should().Be(0);
        _ajustes.Lista.Should().BeEmpty();

        var obligatorio = aviso with { Valores = NoBloquea with { BloqueaAcceso = true } };
        (await Crear(Acotado()).Handle(obligatorio, default)).EsExitoso.Should().BeTrue();
        _ajustes.Lista.Should().ContainSingle().Which.BloqueaAcceso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Una_inclusion_no_duplica_en_aviso_un_N1_del_contrato(bool cambiar, bool enVigor)
    {
        var contrato = Empezado();
        var tipo = Tipo();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        _plantillas.Agregar(plantilla);
        plantilla.AnadirRequisito(tipo, new RequisitoBase("base-legal", "Base legal", "Fundamento", NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.Actividad });
        var aviso = Inclusion with { BloqueaAcceso = false };
        if (cambiar)
        {
            var anterior = AjusteRequisitoContrato.Incluir(contrato.Id, tipo, Inclusion, "Motivo", _usuario,
                enVigor ? Hoy : Manana, null, Hoy);
            _ajustes.Agregar(anterior);
            var cambio = await Cambiar(Acotado()).Handle(new CambiarAjusteRequisitoContratoCommand(
                anterior.Id, null, aviso, "Otro motivo", null, null, anterior.Version), default);
            cambio.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
            anterior.BloqueaAcceso.Should().BeTrue();
            anterior.VigenteHasta.Should().BeNull();
            _ajustes.Lista.Should().ContainSingle();
        }
        else
        {
            var alta = await Crear(Acotado()).Handle(new CrearAjusteRequisitoContratoCommand(
                contrato.Id, null, null, tipo.Id, aviso, "Motivo", Manana, null), default);
            alta.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
            _ajustes.Lista.Should().BeEmpty();
        }
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_una_inclusion_desde_manana_la_guarda()
    {
        var contrato = Empezado();
        var tipo = Tipo();

        var resultado = await Crear(Acotado()).Handle(
            new CrearAjusteRequisitoContratoCommand(contrato.Id, null, null, tipo.Id, Inclusion, "Exigencia del contrato", Manana, null),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _ajustes.Lista.Should().ContainSingle(a => a.Clase == ClaseAjusteRequisito.Incluir && a.TipoDocumentoId == tipo.Id);
    }

    /// <summary>P-12 (2026-12-08): un ajuste nuevo puede empezar hoy.</summary>
    [Fact]
    public async Task Crear_un_ajuste_que_empieza_hoy_lo_guarda()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Hoy), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _ajustes.Lista.Should().ContainSingle(a => a.VigenteDesde == Hoy);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    /// <summary>P-12 (2026-12-08): un ajuste nuevo no empieza en el pasado, ni siquiera ayer.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(-30)]
    public async Task Crear_un_ajuste_que_empieza_antes_de_hoy_falla_sin_guardar(int dias)
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Hoy.AddDays(dias)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        resultado.Error.Mensaje.Should().Contain("hoy como pronto");
        _ajustes.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Decisión del 2026-12-08: un ajuste nuevo puede empezar el mismo día que su contrato de acceso.</summary>
    [Fact]
    public async Task Crear_un_ajuste_que_empieza_con_el_contrato_lo_guarda()
    {
        var contrato = SinEmpezar();
        var (requisito, _) = Requisito();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, contrato.FechaInicio), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _ajustes.Lista.Should().ContainSingle(a => a.VigenteDesde == contrato.FechaInicio);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    /// <summary>Decisión del 2026-12-08: un ajuste nuevo no empieza antes que su contrato de acceso, aunque sea hoy o después.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Crear_un_ajuste_que_empieza_antes_que_su_contrato_falla_sin_guardar(int diasDesdeHoy)
    {
        var contrato = Contrato(Hoy.AddDays(2));
        var (requisito, _) = Requisito();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Hoy.AddDays(diasDesdeHoy)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        resultado.Error.Mensaje.Should().StartWith("Un ajuste no empieza antes que su contrato de acceso.");
        _ajustes.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Un día antes del inicio del contrato se rechaza; el mismo día, no.</summary>
    [Fact]
    public async Task Crear_un_ajuste_un_dia_antes_del_contrato_falla_y_el_mismo_dia_se_guarda()
    {
        var contrato = SinEmpezar();
        var (requisito, _) = Requisito();

        var antes = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, contrato.FechaInicio.AddDays(-1)), CancellationToken.None);
        antes.Error.Mensaje.Should().StartWith("Un ajuste no empieza antes que su contrato de acceso.");
        _ajustes.Lista.Should().BeEmpty();

        var mismoDia = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, contrato.FechaInicio), CancellationToken.None);
        mismoDia.EsExitoso.Should().BeTrue(mismoDia.Error.Mensaje);
    }

    /// <summary>En un contrato ya empezado, hoy no es anterior a su inicio: el ajuste se guarda.</summary>
    [Fact]
    public async Task Crear_un_ajuste_desde_hoy_en_un_contrato_ya_empezado_lo_guarda()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Hoy), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        contrato.FechaInicio.Should().BeBefore(Hoy);
    }

    /// <summary>Editar uno que aún no ha empezado no lleva su inicio antes del de su contrato de acceso.</summary>
    [Fact]
    public async Task Cambiar_uno_que_aun_no_ha_empezado_a_un_inicio_anterior_al_contrato_falla_sin_guardar()
    {
        var contrato = SinEmpezar();
        var futuro = Ajuste(contrato, contrato.FechaInicio.AddDays(3));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Otro motivo",
                contrato.FechaInicio.AddDays(-1), null, futuro.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        resultado.Error.Mensaje.Should().StartWith("Un ajuste no empieza antes que su contrato de acceso.");
        futuro.VigenteDesde.Should().Be(contrato.FechaInicio.AddDays(3));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// La sustitución desde mañana de uno en vigor no cambia: no elige primer día y no mira el inicio del contrato, aunque
    /// mañana sea anterior a él (un ajuste en vigor en un contrato sin empezar solo existe si se dio de alta antes de esta guarda).
    /// </summary>
    [Fact]
    public async Task Cambiar_uno_en_vigor_de_un_contrato_sin_empezar_sigue_abriendo_el_sustituto_desde_manana()
    {
        var contrato = SinEmpezar();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _ajustes.Lista.Single(a => a.Id == resultado.Valor).VigenteDesde.Should().Be(Manana);
    }

    /// <summary>
    /// Editar solo los valores de uno sin empezar dado de alta antes de la guarda, con inicio anterior al del contrato, se
    /// permite: la guarda mira el inicio que se mueve, no obliga a corregir el que se conserva.
    /// </summary>
    [Fact]
    public async Task Cambiar_los_valores_de_uno_sin_empezar_anterior_al_contrato_sin_mover_su_inicio_lo_edita()
    {
        var contrato = SinEmpezar();
        var antiguo = Ajuste(contrato, contrato.FechaInicio.AddDays(-3));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(antiguo.Id, new ValoresModificadosRequisito(null, null, 0, null), null, "Otro motivo",
                null, null, antiguo.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        (antiguo.VigenteDesde, antiguo.ToleranciaDias).Should().Be((contrato.FechaInicio.AddDays(-3), (int?)0));
    }

    /// <summary>
    /// Lo aceptado cuenta desde el alta del ajuste que pide el documento específico (CA-16): cambiar el ámbito de una inclusión sin
    /// empezar da de alta otra y anula la anterior; cambiar lo demás la edita y conserva su alta.
    /// </summary>
    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, false)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, true)]
    public async Task Cambiar_el_ambito_de_una_inclusion_sin_empezar_da_de_alta_otra(AmbitoDocumentoRequisito nuevo, bool seSustituye)
    {
        var futura = AjusteRequisitoContrato.Incluir(
            Empezado().Id, Tipo(), Inclusion, "Motivo", _usuario, Hoy.AddDays(5), Hoy.AddDays(30), Hoy);
        _ajustes.Agregar(futura);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futura.Id, null, Inclusion with { AmbitoDocumento = nuevo, Criterio = "Con firma" },
                "Otro motivo", null, null, futura.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        (resultado.Valor != futura.Id, futura.AnuladoEnUtc is not null).Should().Be((seSustituye, seSustituye));
        var queda = _ajustes.Lista.Should().ContainSingle(a => a.AnuladoEnUtc == null).Subject;
        (queda.Id, queda.AmbitoDocumento, queda.Criterio, queda.Motivo, queda.VigenteDesde, queda.VigenteHasta).Should().Be(
            (resultado.Valor, (AmbitoDocumentoRequisito?)nuevo, "Con firma", "Otro motivo", Hoy.AddDays(5), (DateOnly?)Hoy.AddDays(30)));
    }

    [Theory]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, -1)]
    [InlineData(AmbitoDocumentoRequisito.GeneralTec, 0)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, -1)]
    [InlineData(AmbitoDocumentoRequisito.EspecificoCentro, 0)]
    public async Task Una_inclusion_sin_empezar_no_se_lleva_a_hoy_ni_antes_aunque_cambie_el_ambito(AmbitoDocumentoRequisito nuevo, int dias)
    {
        var futura = AjusteRequisitoContrato.Incluir(
            Empezado().Id, Tipo(), Inclusion, "Motivo", _usuario, Hoy.AddDays(5), Hoy.AddDays(30), Hoy);
        _ajustes.Agregar(futura);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futura.Id, null, Inclusion with { AmbitoDocumento = nuevo },
                "Otro motivo", Hoy.AddDays(dias), null, futura.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AjusteRequisitoContratoErrores.Invalido("").Codigo);
        futura.AnuladoEnUtc.Should().BeNull();
        futura.VigenteDesde.Should().Be(Hoy.AddDays(5));
        _ajustes.Lista.Should().ContainSingle();
    }

    /// <summary>Editar uno que aún no ha empezado hasta el mismo día que el inicio del contrato se permite.</summary>
    [Fact]
    public async Task Cambiar_uno_que_aun_no_ha_empezado_al_inicio_del_contrato_lo_edita()
    {
        var contrato = SinEmpezar();
        var futuro = Ajuste(contrato, contrato.FechaInicio.AddDays(3));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Otro motivo",
                contrato.FechaInicio, null, futuro.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        futuro.VigenteDesde.Should().Be(contrato.FechaInicio);
    }

    /// <summary>P-12 no toca D-1 / B15b-5: cambiar uno en vigor, aunque haya nacido hoy, lo acaba hoy y abre el nuevo desde mañana.</summary>
    [Fact]
    public async Task Cambiar_un_ajuste_dado_de_alta_hoy_lo_acaba_hoy_y_abre_el_nuevo_desde_manana()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();
        var alta = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Hoy), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue(alta.Error.Mensaje);
        var vigente = _ajustes.Lista.Single();

        var hoyMismo = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", Hoy, null, vigente.Version), CancellationToken.None);
        hoyMismo.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido", "el sustituto de uno en vigor no empieza hoy");
        vigente.VigenteHasta.Should().BeNull();

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        vigente.VigenteHasta.Should().Be(Hoy);
        _ajustes.Lista.Single(a => a.Id == resultado.Valor).VigenteDesde.Should().Be(Manana);
    }

    [Fact]
    public async Task Crear_en_un_contrato_fuera_de_la_cartera_responde_no_encontrado_sin_guardar()
    {
        var contrato = Empezado(_otroCliente);
        var (requisito, _) = Requisito();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        _ajustes.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_desde_el_portal_responde_no_encontrado_aunque_vea_el_contrato()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();

        var resultado = await Crear(Portal()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Modificar_un_requisito_de_una_plantilla_que_no_ve_responde_requisito_no_encontrado()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();
        var sinSuCentro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centroAjeno]);

        var resultado = await Crear(sinSuCentro).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_un_ajuste_que_se_solapa_con_otro_responde_solapado_y_deshace()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();
        _unitOfWork.ExcepcionAlGuardar = Solape();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Solapado");
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Otro_error_del_guardado_no_se_disfraza_de_solape()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("único", new ExcepcionPostgres("23505"));

        var crear = () => Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        await crear.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public void Crear_pide_modificar_o_incluir_pero_no_las_dos_cosas()
    {
        var validador = new CrearAjusteRequisitoContratoCommandValidator();
        var id = Guid.NewGuid();

        validador.Validate(new CrearAjusteRequisitoContratoCommand(id, id, NoBloquea, id, Inclusion, "Motivo", Manana, null)).IsValid.Should().BeFalse();
        validador.Validate(new CrearAjusteRequisitoContratoCommand(id, null, null, null, null, "Motivo", Manana, null)).IsValid.Should().BeFalse();
        validador.Validate(new CrearAjusteRequisitoContratoCommand(id, id, null, null, null, "Motivo", Manana, null)).IsValid.Should().BeFalse();
        validador.Validate(new CrearAjusteRequisitoContratoCommand(id, id, NoBloquea, null, null, "Motivo", Manana, null)).IsValid.Should().BeTrue();
    }

    /// <summary>Cada capacidad de Inbound que no es la de gestión no basta para escribir.</summary>
    [Theory]
    [InlineData(CapacidadInbound.LeerInbound)]
    [InlineData(CapacidadInbound.ValidarInbound)]
    [InlineData(CapacidadInbound.ControlarAcceso)]
    [InlineData(CapacidadInbound.ParticipanteTec)]
    [InlineData(CapacidadInbound.GobernarInbound)]
    public async Task Una_capacidad_que_no_es_la_de_gestion_no_basta(CapacidadInbound concedida)
    {
        var contrato = SinEmpezar();
        var (requisito, _) = Requisito();
        var puerta = new PuertaConUna(concedida);

        var ajuste = await Crear(Acotado(), puerta).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);
        var actividad = await Anadir(Acotado(), puerta).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None);
        var fila = EnContrato(contrato);
        var retirada = await Quitar(Acotado(), puerta).Handle(
            new QuitarActividadContratoCommand(fila.Id, null, "Error de alta", fila.Version), CancellationToken.None);

        ajuste.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        actividad.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        retirada.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        fila.CerradaEnUtc.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Cambiar ajuste ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cambiar_uno_en_vigor_lo_acaba_hoy_y_abre_otro_desde_manana_en_una_transaccion()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        (DateOnly? FinDelOriginal, int Ajustes)? alPrimerGuardado = null;
        _unitOfWork.AlGuardar = () => alPrimerGuardado ??= (vigente.VigenteHasta, _ajustes.Lista.Count);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, new ValoresModificadosRequisito(null, null, 0, null), null, "Sin tolerancia",
                null, null, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        alPrimerGuardado.Should().Be(((DateOnly?)Hoy, 1), "el primer guardado escribe el fin de hoy antes de que entre el sustituto");
        resultado.Valor.Should().NotBe(vigente.Id);
        vigente.VigenteHasta.Should().Be(Hoy);
        vigente.BloqueaAcceso.Should().BeFalse("lo ya vivido no cambia: sus valores siguen");
        var sustituto = _ajustes.Lista.Single(a => a.Id == resultado.Valor);
        (sustituto.RequisitoId, sustituto.VigenteDesde, sustituto.ToleranciaDias, sustituto.Motivo)
            .Should().Be((vigente.RequisitoId, Manana, (int?)0, "Sin tolerancia"));
        _unitOfWork.VecesGuardado.Should().Be(2, "el fin de hoy se escribe antes de que entre el sustituto");
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Cambiar_uno_en_vigor_con_otro_inicio_que_manana_falla_sin_guardar()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", Hoy, null, vigente.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        vigente.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cambiar_uno_en_vigor_que_choca_al_abrir_el_sustituto_responde_solapado_y_deshace_todo()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        _unitOfWork.AlGuardar = () => { if (_unitOfWork.VecesGuardado == 1) throw Solape(); };

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Solapado");
        _transaccion.Deshechas.Should().Be(1, "el fin de hoy ya guardado se deshace con la transacción");
    }

    [Fact]
    public async Task Cambiar_uno_que_aun_no_ha_empezado_lo_edita_sin_abrir_otro()
    {
        var contrato = Empezado();
        var futuro = Ajuste(contrato, Hoy.AddDays(5));
        var nuevoInicio = Hoy.AddDays(7);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futuro.Id, new ValoresModificadosRequisito(null, null, 0, null), null, "Otro motivo",
                nuevoInicio, null, futuro.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        resultado.Valor.Should().Be(futuro.Id);
        _ajustes.Lista.Should().ContainSingle();
        (futuro.VigenteDesde, futuro.ToleranciaDias, futuro.Motivo).Should().Be((nuevoInicio, (int?)0, "Otro motivo"));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Cambiar_con_valores_de_otra_clase_falla_sin_guardar()
    {
        var contrato = Empezado();
        var futuro = Ajuste(contrato, Hoy.AddDays(5));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futuro.Id, null, Inclusion, "Motivo", null, null, futuro.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cambiar_uno_en_vigor_con_fin_sin_decir_fin_lo_conserva_en_el_sustituto()
    {
        var contrato = Empezado();
        var finDeJunio = new DateOnly(2026, 6, 30);
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), finDeJunio);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        var sustituto = _ajustes.Lista.Single(a => a.Id == resultado.Valor);
        (sustituto.VigenteDesde, sustituto.VigenteHasta).Should().Be((Manana, (DateOnly?)finDeJunio));
    }

    [Fact]
    public async Task Cambiar_uno_en_vigor_pidiendo_quitar_el_fin_abre_el_sustituto_sin_fin()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), new DateOnly(2026, 6, 30));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version, QuitarFin: true),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _ajustes.Lista.Single(a => a.Id == resultado.Valor).VigenteHasta.Should().BeNull();
    }

    [Fact]
    public async Task Cambiar_uno_que_acaba_hoy_no_lo_reabre_y_falla_sin_guardar()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        _ajustes.Lista.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cambiar_uno_que_acaba_hoy_no_lo_reabre_aunque_pida_un_fin_posterior()
    {
        var vigente = Ajuste(Empezado(), new DateOnly(2026, 5, 1), Hoy);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, Hoy.AddDays(20), vigente.Version),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        vigente.VigenteHasta.Should().Be(Hoy);
        _ajustes.Lista.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cambiar_uno_que_aun_no_ha_empezado_sin_decir_fin_lo_conserva()
    {
        var contrato = Empezado();
        var finDeJunio = new DateOnly(2026, 6, 30);
        var futuro = Ajuste(contrato, Hoy.AddDays(5), finDeJunio);

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Motivo", null, null, futuro.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        futuro.VigenteHasta.Should().Be(finDeJunio);
    }

    [Fact]
    public void Cambiar_no_admite_quitar_el_fin_y_poner_otro_a_la_vez()
    {
        var validador = new CambiarAjusteRequisitoContratoCommandValidator();
        var id = Guid.NewGuid();

        validador.Validate(new CambiarAjusteRequisitoContratoCommand(id, NoBloquea, null, "Motivo", null, Manana, id, QuitarFin: true))
            .IsValid.Should().BeFalse();
        validador.Validate(new CambiarAjusteRequisitoContratoCommand(id, NoBloquea, null, "Motivo", null, null, id, QuitarFin: true))
            .IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Cambiar_uno_en_vigor_de_un_contrato_que_acaba_hoy_falla_sin_guardar()
    {
        var contrato = Empezado(fin: Hoy);
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));

        var resultado = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido", "el sustituto empezaría después del fin del contrato");
        vigente.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cambiar_desde_el_portal_responde_no_encontrado_sin_guardar()
    {
        var futuro = Ajuste(Empezado(), Hoy.AddDays(5));

        var resultado = await Cambiar(Portal()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Motivo", null, null, futuro.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.NoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>22:30 UTC del 10/6 ya es el 11 en Madrid: hoy es el 11 y el cambio vale desde el 12.</summary>
    [Fact]
    public async Task Cambiar_uno_en_vigor_a_las_22_30_UTC_cuenta_el_dia_de_Madrid()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));

        var resultado = await Cambiar(Acotado(), NocheUtc).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        vigente.VigenteHasta.Should().Be(new DateOnly(2026, 6, 11));
        _ajustes.Lista.Single(a => a.Id == resultado.Valor).VigenteDesde.Should().Be(new DateOnly(2026, 6, 12));
    }

    /// <summary>
    /// En la primera hora de Madrid en invierno (23:00 a 00:00 UTC, UTC+1) el día es ya el siguiente, también la noche en que
    /// cambia la hora: hoy es el día de Madrid, el ajuste acaba ese día y el sustituto empieza al siguiente. El disparador de la
    /// base calcula su día igual, con <c>now()</c> en Europe/Madrid.
    /// </summary>
    [Theory]
    [InlineData("2026-12-05T23:00:05Z", "2026-12-06")]
    [InlineData("2026-12-05T23:59:59Z", "2026-12-06")]
    [InlineData("2026-10-25T23:30:00Z", "2026-10-26")]
    [InlineData("2026-10-24T22:30:00Z", "2026-10-25")]
    [InlineData("2026-03-28T23:30:00Z", "2026-03-29")]
    [InlineData("2026-12-05T22:59:59Z", "2026-12-05")]
    public async Task Cambiar_uno_en_vigor_en_la_frontera_del_dia_cuenta_el_dia_de_Madrid(string instanteUtc, string hoyEnMadrid)
    {
        var instante = DateTimeOffset.Parse(instanteUtc, System.Globalization.CultureInfo.InvariantCulture);
        var hoy = DateOnly.Parse(hoyEnMadrid, System.Globalization.CultureInfo.InvariantCulture);
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 3, 1));

        var resultado = await Cambiar(Acotado(), new RelojFijo(instante)).Handle(
            new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Motivo", null, null, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        vigente.VigenteHasta.Should().Be(hoy);
        _ajustes.Lista.Single(a => a.Id == resultado.Valor).VigenteDesde.Should().Be(hoy.AddDays(1));
    }

    // ── Estado y fin del contrato ────────────────────────────────────────────────────

    private ContratoAcceso Cancelado()
    {
        var contrato = SinEmpezar();
        contrato.Cancelar(Hoy, tieneActividad: false);
        return contrato;
    }

    private ContratoAcceso Rechazado()
    {
        var contrato = Contrato(new DateOnly(2026, 7, 1), pendienteDeConfirmar: true);
        contrato.RechazarPorTenantContratista();
        return contrato;
    }

    private ContratoAcceso Finalizado()
    {
        var contrato = Empezado();
        contrato.Finalizar(Hoy);
        return contrato;
    }

    public static TheoryData<string> Cerrados => new() { "Cancelado", "Rechazado", "Finalizado" };

    private ContratoAcceso Cerrado(string estado) => estado switch
    {
        "Cancelado" => Cancelado(),
        "Rechazado" => Rechazado(),
        _ => Finalizado(),
    };

    [Theory]
    [MemberData(nameof(Cerrados))]
    public async Task Crear_cambiar_y_anadir_en_un_contrato_cerrado_fallan_sin_guardar(string estado)
    {
        var contrato = Cerrado(estado);
        var (requisito, _) = Requisito();
        var futuro = Ajuste(contrato, Hoy.AddDays(25));
        _ajustes.Lista.Should().ContainSingle();

        var crear = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Hoy.AddDays(25)), CancellationToken.None);
        var cambiar = await Cambiar(Acotado()).Handle(
            new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Motivo", null, null, futuro.Version), CancellationToken.None);
        var anadir = await Anadir(Acotado()).Handle(
            new AnadirActividadContratoCommand(contrato.Id, _actividad.Id, Hoy.AddDays(25)), CancellationToken.None);

        new[] { crear.Error.Codigo, cambiar.Error.Codigo, anadir.Error.Codigo }
            .Should().AllSatisfy(c => c.Should().Be("ContratoAcceso.TransicionNoPermitida"));
        _ajustes.Lista.Should().ContainSingle();
        _actividades.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Acabar_anular_y_quitar_en_un_contrato_finalizado_siguen_permitidos()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        var futuro = Ajuste(contrato, Hoy.AddDays(5));
        var enContrato = EnContrato(contrato);
        contrato.Finalizar(Hoy);

        var acabar = await Acabar(Acotado()).Handle(new AcabarAjusteRequisitoContratoCommand(vigente.Id, Hoy, vigente.Version), CancellationToken.None);
        var anular = await Anular(Acotado()).Handle(new AnularAjusteRequisitoContratoCommand(futuro.Id, "Motivo", futuro.Version), CancellationToken.None);
        var quitar = await Quitar(Acotado()).Handle(
            new QuitarActividadContratoCommand(enContrato.Id, Hoy, "Motivo", enContrato.Version), CancellationToken.None);

        new[] { acabar, anular, quitar }.Should().AllSatisfy(r => r.EsExitoso.Should().BeTrue(r.Error.Mensaje));
    }

    [Fact]
    public async Task Crear_con_fechas_que_pasan_del_fin_del_contrato_falla_sin_guardar()
    {
        var fin = Hoy.AddDays(20);
        var contrato = Empezado(fin: fin);
        var (requisito, _) = Requisito();

        var empiezaDespues = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, fin.AddDays(1)), CancellationToken.None);
        var acabaDespues = await Crear(Acotado()).Handle(
            new CrearAjusteRequisitoContratoCommand(contrato.Id, requisito.Id, NoBloquea, null, null, "Motivo", Manana, fin.AddDays(1)),
            CancellationToken.None);
        var dentro = await Crear(Acotado()).Handle(
            new CrearAjusteRequisitoContratoCommand(contrato.Id, requisito.Id, NoBloquea, null, null, "Motivo", Manana, fin),
            CancellationToken.None);

        empiezaDespues.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        acabaDespues.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        dentro.EsExitoso.Should().BeTrue(dentro.Error.Mensaje);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Anadir_desde_despues_del_fin_del_contrato_falla_sin_guardar()
    {
        var fin = Hoy.AddDays(20);
        var contrato = Empezado(fin: fin);

        var resultado = await Anadir(Acotado()).Handle(
            new AnadirActividadContratoCommand(contrato.Id, _actividad.Id, fin.AddDays(1)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ActividadContrato.Invalida");
        _actividades.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Alcance de la plantilla sobre el contrato ────────────────────────────────────

    [Fact]
    public async Task Modificar_un_requisito_de_las_exigencias_de_otro_Cliente_empresarial_de_la_cartera_responde_requisito_no_encontrado()
    {
        var dosClientes = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente, _otroCliente], centroIdsVisibles: [_centro]);
        var contrato = Empezado();
        var (deOtro, _) = Requisito(PlantillaRequisitos.ParaExigenciasDe(_otroCliente));
        var (delSuyo, _) = Requisito(PlantillaRequisitos.ParaExigenciasDe(_cliente));

        var ajeno = await Crear(dosClientes).Handle(Modificacion(contrato, deOtro.Id, Manana), CancellationToken.None);
        var propio = await Crear(dosClientes).Handle(Modificacion(contrato, delSuyo.Id, Manana), CancellationToken.None);

        ajeno.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        propio.EsExitoso.Should().BeTrue(propio.Error.Mensaje);
        _ajustes.Lista.Should().ContainSingle(a => a.RequisitoId == delSuyo.Id);
    }

    [Fact]
    public async Task Modificar_un_requisito_de_una_Actividad_solo_vale_si_el_contrato_la_tiene()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito(PlantillaRequisitos.ParaActividad(_actividad));

        var sinActividad = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);
        sinActividad.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");

        _contratosContext.ListaActividades.Add(ActividadContrato.Anadir(contrato.Id, _actividad, _usuario));
        var conActividad = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);
        conActividad.EsExitoso.Should().BeTrue(conActividad.Error.Mensaje);
    }

    [Fact]
    public async Task Modificar_un_requisito_de_una_Actividad_anulada_en_el_contrato_responde_requisito_no_encontrado()
    {
        var contrato = SinEmpezar();
        var (requisito, _) = Requisito(PlantillaRequisitos.ParaActividad(_actividad));
        var anulada = ActividadContrato.Anadir(contrato.Id, _actividad, _usuario);
        anulada.Anular(contrato, "Error de alta", _usuario, new DateTime(2026, 6, 10, 8, 0, 0, DateTimeKind.Utc));
        _contratosContext.ListaActividades.Add(anulada);

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, contrato.FechaInicio), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Modificar_un_requisito_de_un_riesgo_solo_vale_si_el_riesgo_del_contrato_esta_validado()
    {
        var contrato = Empezado();
        var validado = RiesgoCatalogo.Nuevo("riesgo-validado", "Riesgo validado");
        var propuesto = RiesgoCatalogo.Nuevo("riesgo-propuesto", "Riesgo propuesto");
        var enContratoValidado = RiesgoContrato.Proponer(contrato.Id, validado, _usuario);
        enContratoValidado.Validar(_usuario, new DateTime(2026, 6, 10, 8, 0, 0, DateTimeKind.Utc));
        _contratosContext.ListaRiesgos.Add(enContratoValidado);
        _contratosContext.ListaRiesgos.Add(RiesgoContrato.Proponer(contrato.Id, propuesto, _usuario));
        var (delValidado, _) = Requisito(PlantillaRequisitos.ParaRiesgo(validado));
        var (delPropuesto, _) = Requisito(PlantillaRequisitos.ParaRiesgo(propuesto));

        var sinValidar = await Crear(Acotado()).Handle(Modificacion(contrato, delPropuesto.Id, Manana), CancellationToken.None);
        var conValidar = await Crear(Acotado()).Handle(Modificacion(contrato, delValidado.Id, Manana), CancellationToken.None);

        sinValidar.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        conValidar.EsExitoso.Should().BeTrue(conValidar.Error.Mensaje);
    }

    [Fact]
    public async Task Modificar_un_requisito_de_otro_Centro_que_ve_responde_requisito_no_encontrado()
    {
        var dosCentros = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro, _centroAjeno]);
        var contrato = Empezado();
        var (deOtroCentro, _) = Requisito(PlantillaRequisitos.ParaCentro(_centroAjeno));

        var resultado = await Crear(dosCentros).Handle(Modificacion(contrato, deOtroCentro.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Modificar_un_requisito_de_una_plantilla_retirada_responde_requisito_no_encontrado()
    {
        var contrato = Empezado();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var (requisito, _) = Requisito(plantilla);
        plantilla.Retirar();

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Modificar_un_requisito_retirado_de_su_plantilla_responde_requisito_no_encontrado()
    {
        var contrato = Empezado();
        var plantilla = PlantillaRequisitos.ParaCentro(_centro);
        var (requisito, _) = Requisito(plantilla);
        plantilla.RetirarRequisito(requisito.Id);

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Modificar_un_requisito_de_vehiculo_o_maquinaria_responde_requisito_no_encontrado()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito(ambito: AmbitoAplicacion.Vehiculo);

        var resultado = await Crear(Acotado()).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.RequisitoNoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Acabar: alargar pide un contrato abierto ─────────────────────────────────────

    [Fact]
    public async Task Acabar_alargando_el_fin_en_un_contrato_finalizado_falla_sin_guardar()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy.AddDays(10));
        contrato.Finalizar(Hoy);

        var resultado = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(vigente.Id, Hoy.AddDays(20), vigente.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        vigente.VigenteHasta.Should().Be(Hoy.AddDays(10));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Acabar_acortando_el_fin_en_un_contrato_finalizado_se_permite()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy.AddDays(10));
        contrato.Finalizar(Hoy);

        var resultado = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(vigente.Id, Hoy, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        vigente.VigenteHasta.Should().Be(Hoy);
    }

    [Fact]
    public async Task Acabar_alargando_mas_alla_del_fin_del_contrato_falla_y_hasta_su_fin_se_permite()
    {
        var fin = Hoy.AddDays(20);
        var contrato = Empezado(fin: fin);
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy.AddDays(10));

        var despues = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(vigente.Id, fin.AddDays(1), vigente.Version), CancellationToken.None);
        despues.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        _unitOfWork.VecesGuardado.Should().Be(0);

        var hastaSuFin = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(vigente.Id, fin, vigente.Version), CancellationToken.None);
        hastaSuFin.EsExitoso.Should().BeTrue(hastaSuFin.Error.Mensaje);
        vigente.VigenteHasta.Should().Be(fin);
    }

    /// <summary>Sin fin es «hasta el fin del contrato»: en un contrato con fin no pasa de él.</summary>
    [Fact]
    public async Task Acabar_dejando_sin_fin_en_un_contrato_con_fin_se_permite()
    {
        var contrato = Empezado(fin: Hoy.AddDays(20));
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy.AddDays(10));

        var resultado = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(vigente.Id, null, vigente.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        vigente.VigenteHasta.Should().BeNull();
    }

    /// <summary>Uno sin fin acaba de hecho con el contrato: ponerle un día posterior al fin del contrato lo alarga.</summary>
    [Fact]
    public async Task Acabar_uno_sin_fin_en_un_dia_posterior_al_fin_del_contrato_falla_sin_guardar()
    {
        var fin = Hoy.AddDays(20);
        var contrato = Empezado(fin: fin);
        var sinFin = Ajuste(contrato, new DateOnly(2026, 5, 1));

        var resultado = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(sinFin.Id, Hoy.AddDays(365), sinFin.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        sinFin.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public async Task Acabar_uno_sin_fin_en_un_dia_hasta_el_fin_del_contrato_se_permite(int dias)
    {
        var contrato = Empezado(fin: Hoy.AddDays(20));
        var sinFin = Ajuste(contrato, new DateOnly(2026, 5, 1));

        var resultado = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(sinFin.Id, Hoy.AddDays(dias), sinFin.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        sinFin.VigenteHasta.Should().Be(Hoy.AddDays(dias));
    }

    // ── Acabar y anular ajuste ───────────────────────────────────────────────────────

    [Fact]
    public async Task Acabar_mueve_el_fin_a_hoy_o_despues_y_nunca_a_antes()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));

        var antes = await Acabar(Acotado()).Handle(new AcabarAjusteRequisitoContratoCommand(vigente.Id, Hoy.AddDays(-1), vigente.Version), CancellationToken.None);
        antes.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        _unitOfWork.VecesGuardado.Should().Be(0);

        var luego = await Acabar(Acotado()).Handle(new AcabarAjusteRequisitoContratoCommand(vigente.Id, Hoy.AddDays(30), vigente.Version), CancellationToken.None);
        luego.EsExitoso.Should().BeTrue(luego.Error.Mensaje);
        vigente.VigenteHasta.Should().Be(Hoy.AddDays(30));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Acabar_en_el_dia_que_ya_tiene_responde_sin_cambios()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy.AddDays(30));

        var resultado = await Acabar(Acotado()).Handle(
            new AcabarAjusteRequisitoContratoCommand(vigente.Id, Hoy.AddDays(30), vigente.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.SinCambios");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Alargar_sobre_otro_ajuste_responde_solapado()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1), Hoy);
        _unitOfWork.ExcepcionAlGuardar = Solape();

        var resultado = await Acabar(Acotado()).Handle(new AcabarAjusteRequisitoContratoCommand(vigente.Id, null, vigente.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.Solapado");
        _transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Anular_solo_vale_para_uno_que_aun_no_ha_empezado()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        var futuro = Ajuste(contrato, Manana);

        var enVigor = await Anular(Acotado()).Handle(new AnularAjusteRequisitoContratoCommand(vigente.Id, "Error", vigente.Version), CancellationToken.None);
        enVigor.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        vigente.AnuladoEnUtc.Should().BeNull();

        var aunNo = await Anular(Acotado()).Handle(new AnularAjusteRequisitoContratoCommand(futuro.Id, "Error de alta", futuro.Version), CancellationToken.None);
        aunNo.EsExitoso.Should().BeTrue(aunNo.Error.Mensaje);
        (futuro.AnuladoPorUsuarioId, futuro.MotivoAnulacion).Should().Be(((Guid?)_usuario, "Error de alta"));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Cambiar_acabar_y_anular_un_ajuste_de_un_contrato_fuera_de_la_cartera_responden_no_encontrado_sin_guardar()
    {
        var contrato = Empezado(_otroCliente);
        var futuro = Ajuste(contrato, Hoy.AddDays(5));

        var resultados = new Result[]
        {
            await Cambiar(Acotado()).Handle(
                new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Motivo", null, null, futuro.Version), CancellationToken.None),
            await Acabar(Acotado()).Handle(new AcabarAjusteRequisitoContratoCommand(futuro.Id, Hoy.AddDays(9), futuro.Version), CancellationToken.None),
            await Anular(Acotado()).Handle(new AnularAjusteRequisitoContratoCommand(futuro.Id, "Motivo", futuro.Version), CancellationToken.None),
        };

        resultados.Should().AllSatisfy(r => r.Error.Codigo.Should().Be("AjusteRequisitoContrato.NoEncontrado"));
        futuro.VigenteHasta.Should().BeNull();
        futuro.AnuladoEnUtc.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Añadir Actividad ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Anadir_sin_primer_dia_a_un_contrato_que_aun_no_ha_empezado_vale_desde_su_inicio()
    {
        var contrato = SinEmpezar();

        var resultado = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        var enContrato = _actividades.Lista.Should().ContainSingle().Subject;
        (enContrato.Id, enContrato.ContratoAccesoId, enContrato.VigenteDesde, enContrato.AnadidaPorUsuarioId)
            .Should().Be((resultado.Valor, contrato.Id, (DateOnly?)null, _usuario));
    }

    /// <summary>P-11 (2026-12-08): en un contrato ya empezado, sin primer día la Actividad vale desde hoy, no desde su inicio.</summary>
    [Fact]
    public async Task Anadir_sin_primer_dia_a_un_contrato_ya_empezado_vale_desde_hoy()
    {
        var contrato = Empezado();

        var resultado = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        var enContrato = _actividades.Lista.Should().ContainSingle().Subject;
        (enContrato.ContratoAccesoId, enContrato.VigenteDesde).Should().Be((contrato.Id, (DateOnly?)Hoy));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    /// <summary>P-11: un contrato que empieza hoy ya ha empezado; sin primer día vale desde hoy.</summary>
    [Fact]
    public async Task Anadir_sin_primer_dia_a_un_contrato_que_empieza_hoy_vale_desde_hoy()
    {
        var contrato = Contrato(Hoy);

        var resultado = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        _actividades.Lista.Should().ContainSingle(a => a.VigenteDesde == Hoy);
    }

    /// <summary>P-11 no abre el contrato cerrado por fecha: sin primer día, hoy pasaría de su fin contratado.</summary>
    [Fact]
    public async Task Anadir_sin_primer_dia_a_un_contrato_cuyo_fin_ya_paso_falla_sin_guardar()
    {
        var contrato = Empezado(fin: Hoy.AddDays(-1));

        var resultado = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ActividadContrato.Invalida");
        _actividades.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Anadir_a_un_contrato_ya_empezado_vale_desde_hoy_pero_no_desde_ayer()
    {
        var contrato = Empezado();

        var ayer = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id, Hoy.AddDays(-1)), CancellationToken.None);
        ayer.Error.Codigo.Should().Be("ActividadContrato.Invalida");

        var hoy = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id, Hoy), CancellationToken.None);
        hoy.EsExitoso.Should().BeTrue(hoy.Error.Mensaje);
        _actividades.Lista.Should().ContainSingle(a => a.VigenteDesde == Hoy);
    }

    [Fact]
    public async Task Anadir_a_un_contrato_fuera_de_la_cartera_responde_no_encontrado_sin_guardar()
    {
        var contrato = Contrato(new DateOnly(2026, 7, 1), _otroCliente);

        var resultado = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        _actividades.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Anadir_una_Actividad_que_ya_esta_en_esas_fechas_responde_solapada_y_deshace()
    {
        var contrato = SinEmpezar();
        _unitOfWork.ExcepcionAlGuardar = Solape();

        var resultado = await Anadir(Acotado()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ActividadContrato.Solapada");
        _transaccion.Deshechas.Should().Be(1);
    }

    // ── Quitar Actividad ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Editar_actividades_exige_un_Centro_visible_y_vigente_tras_esperar(bool alta, bool baja)
    {
        var contrato = Empezado();
        var actividad = EnContrato(contrato);
        var cartera = baja ? Acotado() : new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centroAjeno]);
        _contratos.CierreMientrasEspera = _ => _contratosContext.CentrosDeBaja.Add(_centro);

        if (alta)
        {
            var resultado = await Anadir(cartera).Handle(new(contrato.Id, _actividad.Id), CancellationToken.None);
            resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        }
        else
        {
            var resultado = await Quitar(cartera).Handle(new(actividad.Id, Hoy, "Fin", actividad.Version), CancellationToken.None);
            resultado.Error.Should().Be(ActividadContratoErrores.NoEncontrada);
            actividad.VigenteHasta.Should().BeNull();
        }
        _contratos.Bloqueados.Should().HaveCount(baja ? 1 : 0);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private ActividadContrato EnContrato(ContratoAcceso contrato)
    {
        var enContrato = ActividadContrato.Anadir(contrato.Id, _actividad, _usuario);
        _actividades.Agregar(enContrato);
        return enContrato;
    }

    [Fact]
    public void Quitar_deja_la_version_vacia_al_manejador_y_sigue_exigiendo_la_actividad_y_el_motivo()
    {
        var validador = new QuitarActividadContratoCommandValidator();
        var comando = new QuitarActividadContratoCommand(Guid.NewGuid(), Hoy, "Ya no se hace", Guid.Empty);

        validador.Validate(comando).IsValid.Should().BeTrue();
        validador.Validate(comando with { ActividadContratoId = Guid.Empty }).IsValid.Should().BeFalse();
        validador.Validate(comando with { Motivo = "" }).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Quitar_con_una_version_antigua_no_cierra_la_Actividad_ni_guarda()
    {
        var actividad = EnContrato(Empezado());
        var resultado = await Quitar(Acotado()).Handle(
            new QuitarActividadContratoCommand(actividad.Id, Hoy, "Ya no se hace", Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        actividad.CerradaEnUtc.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Quitar_sin_version_vista_comprueba_la_cartera_y_no_cierra_la_actividad()
    {
        var actividad = EnContrato(Empezado());
        var comando = new QuitarActividadContratoCommand(actividad.Id, Hoy, "Ya no se hace", Guid.Empty);
        var fuera = await Quitar(new AlcanceDatosServiceFalso(tieneAccesoTotal: false)).Handle(comando, CancellationToken.None);
        var visible = await Quitar(Acotado()).Handle(comando, CancellationToken.None);

        fuera.Error.Codigo.Should().Be("ActividadContrato.NoEncontrada");
        visible.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        actividad.CerradaEnUtc.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Quitar_una_empezada_la_cierra_con_ultimo_dia_de_hoy_o_futuro_y_nunca_pasado()
    {
        var contrato = Empezado();
        var enContrato = EnContrato(contrato);

        var ayer = await Quitar(Acotado()).Handle(
            new QuitarActividadContratoCommand(enContrato.Id, Hoy.AddDays(-1), "Ya no se hace", enContrato.Version), CancellationToken.None);
        ayer.Error.Codigo.Should().Be("ActividadContrato.Invalida");
        var sinDia = await Quitar(Acotado()).Handle(
            new QuitarActividadContratoCommand(enContrato.Id, null, "Ya no se hace", enContrato.Version), CancellationToken.None);
        sinDia.Error.Codigo.Should().Be("ActividadContrato.Invalida", "una empezada no se anula: borraría días vividos");
        _unitOfWork.VecesGuardado.Should().Be(0);

        var hoy = await Quitar(Acotado()).Handle(
            new QuitarActividadContratoCommand(enContrato.Id, Hoy, "Ya no se hace", enContrato.Version), CancellationToken.None);
        hoy.EsExitoso.Should().BeTrue(hoy.Error.Mensaje);
        (enContrato.VigenteHasta, enContrato.CerradaPorUsuarioId, enContrato.MotivoCierre).Should().Be(((DateOnly?)Hoy, (Guid?)_usuario, "Ya no se hace"));
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Quitar_sin_ultimo_dia_una_que_aun_no_ha_empezado_la_anula()
    {
        var contrato = SinEmpezar();
        var enContrato = EnContrato(contrato);

        var resultado = await Quitar(Acotado()).Handle(
            new QuitarActividadContratoCommand(enContrato.Id, null, "Error de alta", enContrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        enContrato.EstaAnulada.Should().BeTrue();
    }

    [Fact]
    public async Task Quitar_una_Actividad_de_un_contrato_fuera_de_la_cartera_o_desde_el_portal_responde_no_encontrada()
    {
        var ajeno = EnContrato(Empezado(_otroCliente));
        var propio = EnContrato(Empezado());

        var fuera = await Quitar(Acotado()).Handle(new QuitarActividadContratoCommand(ajeno.Id, Hoy, "Motivo", ajeno.Version), CancellationToken.None);
        var portal = await Quitar(Portal()).Handle(new QuitarActividadContratoCommand(propio.Id, Hoy, "Motivo", propio.Version), CancellationToken.None);

        fuera.Error.Codigo.Should().Be("ActividadContrato.NoEncontrada");
        portal.Error.Codigo.Should().Be("ActividadContrato.NoEncontrada");
        ajeno.CerradaEnUtc.Should().BeNull();
        propio.CerradaEnUtc.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // ── Portal y frontera de medianoche ──────────────────────────────────────────────

    [Fact]
    public async Task Acabar_anular_y_anadir_desde_el_portal_responden_no_encontrado_sin_guardar()
    {
        var contrato = Empezado();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        var futuro = Ajuste(contrato, Hoy.AddDays(5));

        var acabar = await Acabar(Portal()).Handle(new AcabarAjusteRequisitoContratoCommand(vigente.Id, Hoy, vigente.Version), CancellationToken.None);
        var anular = await Anular(Portal()).Handle(new AnularAjusteRequisitoContratoCommand(futuro.Id, "Motivo", futuro.Version), CancellationToken.None);
        var anadir = await Anadir(Portal()).Handle(new AnadirActividadContratoCommand(contrato.Id, _actividad.Id, Hoy), CancellationToken.None);

        acabar.Error.Codigo.Should().Be("AjusteRequisitoContrato.NoEncontrado");
        anular.Error.Codigo.Should().Be("AjusteRequisitoContrato.NoEncontrado");
        anadir.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        (vigente.VigenteHasta, futuro.AnuladoEnUtc).Should().Be(((DateOnly?)null, (DateTime?)null));
        _actividades.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>A las 22:30 UTC del 10/6 hoy es el 11 en Madrid: el 11 es hoy y vale como inicio de un ajuste nuevo (P-12) y el 10 ya es pasado.</summary>
    [Fact]
    public async Task Crear_acabar_y_anadir_a_las_22_30_UTC_cuentan_el_dia_de_Madrid()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        var diez = new DateOnly(2026, 6, 10);
        var once = new DateOnly(2026, 6, 11);

        var crear = await Crear(Acotado(), reloj: NocheUtc).Handle(Modificacion(contrato, requisito.Id, diez), CancellationToken.None);
        var acabar = await Acabar(Acotado(), NocheUtc).Handle(new AcabarAjusteRequisitoContratoCommand(vigente.Id, diez, vigente.Version), CancellationToken.None);
        var anadir = await Anadir(Acotado(), reloj: NocheUtc).Handle(
            new AnadirActividadContratoCommand(contrato.Id, _actividad.Id, diez), CancellationToken.None);

        crear.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        acabar.Error.Codigo.Should().Be("AjusteRequisitoContrato.Invalido");
        anadir.Error.Codigo.Should().Be("ActividadContrato.Invalida");
        _unitOfWork.VecesGuardado.Should().Be(0);

        var hoyDeMadrid = await Crear(Acotado(), reloj: NocheUtc).Handle(Modificacion(contrato, requisito.Id, once), CancellationToken.None);
        hoyDeMadrid.EsExitoso.Should().BeTrue(hoyDeMadrid.Error.Mensaje);
        _ajustes.Lista.Should().Contain(a => a.VigenteDesde == once && a.RequisitoId == requisito.Id);
    }

    // ── El día de la base y el del dominio ───────────────────────────────────────────

    /// <summary>21:59:59 UTC del 10/6: en Madrid aún es el 10, a un segundo de la medianoche.</summary>
    private static readonly TimeProvider UnSegundoAntesDeLaMedianoche =
        new RelojFijo(new DateTimeOffset(2026, 6, 10, 21, 59, 59, TimeSpan.Zero));

    /// <summary>Lo que lanza la persistencia cuando el disparador de «retirar con fecha» rechaza el guardado con su día.</summary>
    private static AjusteRechazadoPorElDiaDeLaBaseException RechazoDelDia() =>
        new(new DbUpdateException("check_violation", new ExcepcionPostgres("23514")));

    /// <summary>
    /// El residual que declaraba Anular: pedida a un segundo de la medianoche de Madrid, el dominio la acepta (el ajuste
    /// empieza mañana) y la base, ya en el día siguiente, la rechaza. Responde DiaCambiado, no un 500, y deshace.
    /// </summary>
    [Fact]
    public async Task Anular_junto_a_la_medianoche_rechazado_por_el_dia_de_la_base_responde_dia_cambiado_y_deshace()
    {
        var contrato = Empezado();
        var futuro = Ajuste(contrato, Manana);
        _unitOfWork.ExcepcionAlGuardar = RechazoDelDia();

        var resultado = await Anular(Acotado(), UnSegundoAntesDeLaMedianoche).Handle(
            new AnularAjusteRequisitoContratoCommand(futuro.Id, "Error de alta", futuro.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.DiaCambiado");
        resultado.Error.Mensaje.Should().Contain("vuelve a intentarlo");
        _transaccion.Deshechas.Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Anular_guarda_dentro_de_su_transaccion()
    {
        var futuro = Ajuste(Empezado(), Manana);

        var resultado = await Anular(Acotado()).Handle(
            new AnularAjusteRequisitoContratoCommand(futuro.Id, "Error de alta", futuro.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        (_transaccion.Ejecutadas, _transaccion.Confirmadas, _unitOfWork.VecesGuardado).Should().Be((1, 1, 1));
    }

    /// <summary>Control: otro 23514 (una restricción CHECK, o cualquier otro) no es el rechazo del día y sigue siendo un error.</summary>
    [Fact]
    public async Task Otro_23514_al_anular_no_se_traduce_y_deshace()
    {
        var futuro = Ajuste(Empezado(), Manana);
        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("check_violation", new ExcepcionPostgres("23514"));

        var accion = () => Anular(Acotado(), UnSegundoAntesDeLaMedianoche).Handle(
            new AnularAjusteRequisitoContratoCommand(futuro.Id, "Error de alta", futuro.Version), CancellationToken.None);

        await accion.Should().ThrowAsync<DbUpdateException>();
        _transaccion.Deshechas.Should().Be(1);
    }

    /// <summary>
    /// Crear, cambiar (lo futuro y lo en vigor) y acabar guardan con la misma traducción: el rechazo del disparador con su día
    /// responde DiaCambiado y deshace; otro 23514 sigue siendo un error.
    /// </summary>
    [Fact]
    public async Task Crear_cambiar_y_acabar_rechazados_por_el_dia_de_la_base_responden_dia_cambiado_y_deshacen()
    {
        var contrato = Empezado();
        var (requisito, _) = Requisito();
        var futuro = Ajuste(contrato, Hoy.AddDays(5));
        var vigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        var otroVigente = Ajuste(contrato, new DateOnly(2026, 5, 1));
        _unitOfWork.ExcepcionAlGuardar = RechazoDelDia();
        var reloj = UnSegundoAntesDeLaMedianoche;

        var resultados = new Result[]
        {
            await Crear(Acotado(), reloj: reloj).Handle(Modificacion(contrato, requisito.Id, Manana), CancellationToken.None),
            await Cambiar(Acotado(), reloj).Handle(
                new CambiarAjusteRequisitoContratoCommand(futuro.Id, NoBloquea, null, "Otro motivo", null, null, futuro.Version), CancellationToken.None),
            await Cambiar(Acotado(), reloj).Handle(
                new CambiarAjusteRequisitoContratoCommand(vigente.Id, NoBloquea, null, "Otro motivo", null, null, vigente.Version), CancellationToken.None),
            await Acabar(Acotado(), reloj).Handle(new AcabarAjusteRequisitoContratoCommand(otroVigente.Id, Hoy, otroVigente.Version), CancellationToken.None),
        };

        resultados.Should().AllSatisfy(r => r.Error.Codigo.Should().Be("AjusteRequisitoContrato.DiaCambiado"));
        _transaccion.Deshechas.Should().Be(4);
        _unitOfWork.VecesGuardado.Should().Be(0);

        _unitOfWork.ExcepcionAlGuardar = new DbUpdateException("check_violation", new ExcepcionPostgres("23514"));
        // Otro último día: el intento anterior ya dejó Hoy en el ajuste en memoria, y repetirlo respondería SinCambios.
        var acabar = () => Acabar(Acotado(), reloj).Handle(
            new AcabarAjusteRequisitoContratoCommand(otroVigente.Id, Hoy.AddDays(3), otroVigente.Version), CancellationToken.None);
        await acabar.Should().ThrowAsync<DbUpdateException>();
    }

    // ── Dobles ───────────────────────────────────────────────────────────────────────

    private sealed class AjustesFalsos(PlantillasRequisitosQueryContextFalso plantillas, ContratosAccesoQueryContextFalso contratos)
        : IAjusteRequisitoContratoRepository
    {
        public List<AjusteRequisitoContrato> Lista { get; } = [];
        public Task<bool> RebajaAlProrrogarAsync(ContratoAcceso contrato, AjusteRequisitoContrato ajuste, CancellationToken ct) =>
            RequisitosN1DelContrato.RebajaAlProrrogarAsync(plantillas, contratos, contrato, ajuste, ct);
        public Task<AjusteRequisitoContrato?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Lista.FirstOrDefault(a => a.Id == id));
        public void Agregar(AjusteRequisitoContrato ajuste) => Lista.Add(ajuste);
    }

    internal sealed class ActividadesFalsas : IActividadContratoRepository
    {
        public List<ActividadContrato> Lista { get; } = [];
        public Task<ActividadContrato?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Lista.FirstOrDefault(a => a.Id == id));
        public Task<ActividadContrato?> ReleerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            ObtenerPorIdAsync(id, cancellationToken);
        public void Agregar(ActividadContrato actividad) => Lista.Add(actividad);
    }

    /// <summary>Concede una sola capacidad de Inbound.</summary>
    private sealed class PuertaConUna(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == concedida);
    }

    private sealed class ExcepcionPostgres(string sqlState) : DbException
    {
        public override string? SqlState { get; } = sqlState;
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
