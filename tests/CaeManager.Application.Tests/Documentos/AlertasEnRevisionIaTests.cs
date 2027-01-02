using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Commands.AceptarDeteccionesIaEnBloque;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.Commands.ResolverRevisionIaDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Proyectos;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Una revisión con alerta determinista o lectura parcial no se acepta en bloque, porque en bloque nadie ve su motivo: lo
/// impide el servidor, con el handler real de la aceptación individual detrás del de bloque. De una en una sigue
/// permitida. La misma propiedad contra PostgreSQL está en <c>AceptarDeteccionesIaEnBloqueTests</c> (integración).
/// </summary>
public class AlertasEnRevisionIaTests
{
    private static readonly DateOnly FechaLeida = new(2026, 2, 10);

    public static TheoryData<string> MotivosConAlerta() =>
    [
        MotivosRevisionIa.SinContraste,
        MotivosRevisionIa.TextoDirigidoAlLector,
        MotivosRevisionIa.NoAptoORestriccion,
        MotivosRevisionIa.FechaEmisionNoEscrita,
        MotivosRevisionIa.FirmaNoCuadraConElContenido,
        MotivosRevisionIa.CertificadoEnNegativo,
        MotivosRevisionIa.CifNoCoincideConElPropietario("B99999999", "B12345674"),
        $"{MotivosRevisionIa.CertificadoEnNegativo} La fecha de emisión introducida no coincide con la del documento.",
        MotivosRevisionIa.LecturaParcial(26),
        $"{MotivosRevisionIa.LecturaParcial(26)}; Confianza baja (62%)",
        MotivosRevisionIa.TitularNoCoincide,
        MotivosRevisionIa.TitularNoLeido,
        MotivosRevisionIa.EmpleadorNoCoincide,
        MotivosRevisionIa.TipoNoCoincide,
        MotivosRevisionIa.FechaIntroducidaNoCoincide,
        MotivosRevisionIa.SinEvidenciaDeFirma,
    ];

    /// <summary>Alertas que pueden ir junto a la marca de titular cotejado: también sacan del bloque.</summary>
    public static TheoryData<string> AlertasCompatiblesConTitularCotejado() =>
    [
        MotivosRevisionIa.EmpleadorNoCoincide,
        MotivosRevisionIa.TipoNoCoincide,
        MotivosRevisionIa.FechaIntroducidaNoCoincide,
        MotivosRevisionIa.SinEvidenciaDeFirma,
    ];

    private const string MotivoCotejado = "Propuesta lista para confirmación humana; " + MotivosRevisionIa.TitularCotejado;

    private sealed class Escenario
    {
        private readonly TiposDocumentoQueryContextFalso _tipos = new();
        private readonly TipoDocumento _tipo = new("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        private readonly Guid _trabajadorDelCorpusId = Guid.NewGuid();

        public DocumentoRepositorioFalso Documentos { get; } = new();
        public RevisionesFalsas Revisiones { get; } = new();
        public AprobacionesFalsas Aprobaciones { get; } = new();
        public AuditoriaExtraccionIaRepositorioFalso Auditorias { get; } = new();
        public UnitOfWorkFalso UnitOfWork { get; } = new();

        /// <summary>El almacén del Tenant: cada Documento sembrado guarda aquí su archivo, salvo que se pida lo contrario.</summary>
        public FileStorageServiceFalso Almacen { get; } = new();

        public Escenario() => _tipos.ListaTiposDocumento.Add(_tipo);

        /// <summary>
        /// Por defecto un Documento de Empresa: un Documento de Trabajador solo entra en bloque con la marca de titular
        /// cotejado (<see cref="CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente"/>), así que las pruebas de
        /// las alertas sin esa marca necesitan uno que sí pueda entrar.
        /// </summary>
        /// <param name="archivo">
        /// <see cref="ArchivoSembrado.EnAlmacen"/> por defecto; <see cref="ArchivoSembrado.FueraDelAlmacen"/> deja una clave que
        /// el almacén no tiene (el visor responde 404) y <see cref="ArchivoSembrado.SinClave"/>, un Documento sin archivo.
        /// </param>
        public (Documento Documento, RevisionIaDocumento Revision) Sembrar(
            string motivo, bool deTrabajador = false, bool deVehiculo = false, bool sinFechaLeida = false,
            ArchivoSembrado archivo = ArchivoSembrado.EnAlmacen, Guid? proyectoId = null, Guid? clienteEmpresarialId = null,
            DateOnly? vencimientoLeido = null, DateOnly? vencimientoGuardado = null, DateOnly? emisionLeida = null)
        {
            var archivoUrl = archivo switch
            {
                ArchivoSembrado.EnAlmacen => GuardarArchivo(),
                ArchivoSembrado.FueraDelAlmacen => "no-esta-en-el-almacen.pdf",
                _ => null
            };
            var fechaEmision = new DateOnly(2025, 1, 1);
            var vigencia = vencimientoGuardado is { } guardado ? VigenciaDocumento.VenceEl(guardado) : VigenciaDocumento.NoCaduca;
            var documento = (deTrabajador, deVehiculo, proyectoId, clienteEmpresarialId) switch
            {
                (true, _, _, _) => Documento.DeTrabajador(Guid.NewGuid(), _tipo.Id, fechaEmision, vigencia, archivoUrl),
                (_, true, _, _) => Documento.DeVehiculo(Guid.NewGuid(), _tipo.Id, fechaEmision, vigencia, archivoUrl),
                (_, _, Guid id, _) => Documento.DeProyecto(id, _tipo.Id, fechaEmision, vigencia, archivoUrl),
                (_, _, _, Guid id) => Documento.DeCliente(id, _tipo.Id, fechaEmision, vigencia, archivoUrl),
                _ => Documento.DeEmpresa(Guid.NewGuid(), _tipo.Id, fechaEmision, vigencia, archivoUrl)
            };
            Documentos.Agregar(documento);
            var revision = RevisionIaDocumento.Crear(documento.Id, 99, "Formación", sinFechaLeida ? null : emisionLeida ?? FechaLeida, vencimientoLeido, true, motivo);
            Revisiones.Agregar(revision);
            return (documento, revision);
        }

        public (Documento Documento, RevisionIaDocumento Revision) SembrarLecturaDelCorpus(
            string tipoSolicitado, MetadatosDocumentoExtraidosDto lectura)
        {
            var tipo = _tipos.ListaTiposDocumento.SingleOrDefault(t => t.Nombre == tipoSolicitado);
            if (tipo is null)
            {
                tipo = new TipoDocumento(tipoSolicitado, 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
                _tipos.ListaTiposDocumento.Add(tipo);
            }

            var documento = Documento.DeTrabajador(
                _trabajadorDelCorpusId, tipo.Id, CorpusDocumentalOutbound.Emision, VigenciaDocumento.NoCaduca, GuardarArchivo());
            var titular = new TitularEsperado(CorpusDocumentalOutbound.NombreTrabajador, null);
            var motivos = VerificacionIaDocumentoService.ComputarMotivos(documento, tipo, lectura, titular);
            var revision = RevisionIaDocumento.Crear(
                documento.Id, lectura.ConfianzaGeneral, lectura.TipoDetectado, lectura.FechaEmisionDetectada,
                lectura.FechaVencimientoDetectada, lectura.TieneFirma, VerificacionIaDocumentoService.ComponerMotivo(motivos));

            Documentos.Agregar(documento);
            Revisiones.Agregar(revision);
            return (documento, revision);
        }

        private string GuardarArchivo() =>
            Almacen.GuardarAsync(new MemoryStream("%PDF-1.4\n%%EOF"u8.ToArray()), "lectura.pdf").Result;

        public AplicarDeteccionIaDocumentoCommandHandler Individual(IAlcanceDatosService? alcance = null, IPublisher? publisher = null) => new(
            Revisiones, Documentos, Aprobaciones, Auditorias, _tipos,
            alcance ?? new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(Guid.NewGuid()),
            Almacen, publisher ?? new PublisherFalso(), UnitOfWork);

        public AceptarDeteccionesIaEnBloqueCommandHandler Bloque(IAlcanceDatosService? alcance = null, IPublisher? publisher = null) => new(
            new MediadorDirecto(Individual(alcance, publisher)), new DescarteFalso(), NullLogger<AceptarDeteccionesIaEnBloqueCommandHandler>.Instance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Aceptar_solo_reinicia_las_acreditaciones_si_cambian_los_datos(bool cambiaVigencia)
    {
        var escenario = new Escenario();
        var emision = new DateOnly(2025, 1, 1);
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", emisionLeida: emision,
            vencimientoGuardado: emision.AddMonths(12), vencimientoLeido: emision.AddMonths(cambiaVigencia ? 6 : 12));
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, Guid.NewGuid());
        acreditacion.MarcarSubida();
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        acreditaciones.Acreditaciones.Add(acreditacion);
        await using var proveedor = PublicacionRevisionIa.Crear(acreditaciones);
        var version = acreditacion.Version;
        var esperado = cambiaVigencia ? EstadoAcreditacion.PendienteDeSubir : EstadoAcreditacion.Subida;
        escenario.UnitOfWork.AlGuardar = () => acreditacion.Estado.Should().Be(esperado);

        var resultado = await escenario.Individual(publisher: proveedor.GetRequiredService<IPublisher>())
            .Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), default);

        resultado.EsExitoso.Should().BeTrue();
        escenario.UnitOfWork.VecesGuardado.Should().Be(1);
        acreditacion.Estado.Should().Be(esperado);
        (acreditacion.Version != version).Should().Be(cambiaVigencia);
    }

    [Fact]
    public async Task En_bloque_solo_se_reinicia_la_acreditacion_de_la_lectura_aceptada_antes_de_guardar()
    {
        var escenario = new Escenario();
        var aceptable = escenario.Sembrar("Confianza baja (62%)");
        var sinArchivo = escenario.Sembrar("Confianza baja (62%)", archivo: ArchivoSembrado.SinClave);
        var propia = new AcreditacionDocumentoPlataforma(aceptable.Documento.Id, Guid.NewGuid());
        var ajena = new AcreditacionDocumentoPlataforma(sinArchivo.Documento.Id, Guid.NewGuid());
        propia.MarcarSubida();
        ajena.MarcarSubida();
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        acreditaciones.Acreditaciones.AddRange([propia, ajena]);
        await using var proveedor = PublicacionRevisionIa.Crear(acreditaciones);
        escenario.UnitOfWork.AlGuardar = () => propia.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);

        var resultado = await escenario.Bloque(publisher: proveedor.GetRequiredService<IPublisher>()).Handle(
            new AceptarDeteccionesIaEnBloqueCommand([sinArchivo.Revision.Id, aceptable.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1);
        escenario.UnitOfWork.VecesGuardado.Should().Be(1);
        sinArchivo.Revision.Resuelta.Should().BeFalse();
        ajena.Estado.Should().Be(EstadoAcreditacion.Subida);
        aceptable.Revision.Resuelta.Should().BeTrue();
        propia.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
    }

    [Theory]
    [MemberData(nameof(MotivosConAlerta))]
    public async Task En_bloque_la_revision_con_alerta_falla_con_su_mensaje_sin_tocar_nada_ni_tumbar_las_demas(string motivo)
    {
        var escenario = new Escenario();
        var conAlerta = escenario.Sembrar(motivo);
        var limpia = escenario.Sembrar("Confianza baja (62%)");

        var resultado = await escenario.Bloque().Handle(
            new AceptarDeteccionesIaEnBloqueCommand([conAlerta.Revision.Id, limpia.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: la limpia se acepta, y va detrás de la que falla");
        var fallida = resultado.Valor.Resultados.Single(r => r.RevisionId == conAlerta.Revision.Id);
        fallida.Aceptada.Should().BeFalse();
        fallida.CodigoError.Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);
        fallida.Mensaje.Should().Contain("alerta").And.Contain("de una en una");

        conAlerta.Revision.Resuelta.Should().BeFalse();
        conAlerta.Documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        escenario.Aprobaciones.Aprobaciones.Should().ContainSingle("solo aprueba la limpia")
            .Which.DocumentoId.Should().Be(limpia.Documento.Id);
        limpia.Revision.Resuelta.Should().BeTrue();
    }

    [Theory]
    [InlineData("2026-08-10", null, "2026-08-10")] // la leída llega antes que la calculada
    [InlineData("2029-02-10", null, "2027-02-10")] // la leída llega después: la calculada es el máximo
    [InlineData(null, null, "2027-02-10")]
    [InlineData("2026-08-10", "2025-12-31", null)] // el propio del documento es anterior a la emisión leída
    [InlineData("2026-01-10", null, null)] // la leída es anterior a la emisión leída
    public async Task De_una_en_una_vence_en_la_fecha_que_llegue_antes(string? leido, string? guardado, string? esperado)
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar(
            "Confianza baja (62%)", vencimientoLeido: Fecha(leido), vencimientoGuardado: Fecha(guardado));

        var resultado = await escenario.Individual().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), default);

        if (esperado is null)
        {
            resultado.Error.Codigo.Should().Be("Documento.VencimientoAnteriorALaEmision");
            documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
            revision.Resuelta.Should().BeFalse();
            escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
            return;
        }

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaVencimiento.Should().Be(Fecha(esperado));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_emision_leida_futura_se_rechaza_con_su_mensaje_sin_tocar_nada(bool enLote)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", emisionLeida: DiaDeNegocio.Hoy().AddDays(1));

        var resultado = await escenario.Individual().Handle(
            new AplicarDeteccionIaDocumentoCommand(revision.Id, SoloSinAlertaDeterminista: enLote), default);

        resultado.Error.Codigo.Should().Be("Documento.EmisionFutura");
        resultado.Error.Mensaje.Should().Be("La fecha de emisión no puede ser futura.");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        revision.Resuelta.Should().BeFalse();
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_emision_leida_de_hoy_se_acepta()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", emisionLeida: DiaDeNegocio.Hoy());

        var resultado = await escenario.Individual().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), default);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaEmision.Should().Be(DiaDeNegocio.Hoy());
    }

    [Fact]
    public async Task Aceptar_fuera_de_cartera_una_emision_futura_responde_como_una_revision_inexistente()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", emisionLeida: DiaDeNegocio.Hoy().AddDays(1));

        var resultado = await escenario.Individual(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [])).Handle(
            new AplicarDeteccionIaDocumentoCommand(revision.Id), default);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        revision.Resuelta.Should().BeFalse();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task En_bloque_un_vencimiento_leido_anterior_al_calculado_se_deja_para_verlo_de_uno_en_uno()
    {
        var escenario = new Escenario();
        var venceAntes = escenario.Sembrar("Confianza baja (62%)", vencimientoLeido: FechaLeida.AddMonths(12).AddDays(-1));
        var venceIgual = escenario.Sembrar("Confianza baja (62%)", vencimientoLeido: FechaLeida.AddMonths(12));
        var venceDespues = escenario.Sembrar("Confianza baja (62%)", vencimientoLeido: FechaLeida.AddMonths(18));

        var resultado = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand(
            [venceAntes.Revision.Id, venceIgual.Revision.Id, venceDespues.Revision.Id]), default);

        resultado.Valor.Aceptadas.Should().Be(2);
        resultado.Valor.Resultados.Single(r => !r.Aceptada).Should().Match<ResultadoAceptacionRevisionIa>(r =>
            r.RevisionId == venceAntes.Revision.Id && r.CodigoError == CodigosRevisionIa.CodigoVigenciaARevisarIndividualmente);
        venceAntes.Revision.Resuelta.Should().BeFalse();
        venceAntes.Documento.FechaEmision.Should().Be(new DateOnly(2025, 1, 1));
        venceIgual.Documento.FechaVencimiento.Should().Be(FechaLeida.AddMonths(12));
        venceDespues.Documento.FechaVencimiento.Should().Be(FechaLeida.AddMonths(12));
    }

    [Fact]
    public async Task En_bloque_un_documento_con_vencimiento_propio_se_deja_para_verlo_de_uno_en_uno()
    {
        var escenario = new Escenario();
        var conPropio = escenario.Sembrar("Confianza baja (62%)", vencimientoGuardado: new DateOnly(2025, 12, 31));
        var conCalculado = escenario.Sembrar("Confianza baja (62%)", vencimientoGuardado: new DateOnly(2026, 1, 1));

        var resultado = await escenario.Bloque().Handle(
            new AceptarDeteccionesIaEnBloqueCommand([conPropio.Revision.Id, conCalculado.Revision.Id]), default);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: el que vence en la calculada se acepta");
        resultado.Valor.Resultados.Single(r => !r.Aceptada).Should().Match<ResultadoAceptacionRevisionIa>(r =>
            r.RevisionId == conPropio.Revision.Id && r.CodigoError == CodigosRevisionIa.CodigoVigenciaARevisarIndividualmente);
        conPropio.Documento.FechaVencimiento.Should().Be(new DateOnly(2025, 12, 31));
    }

    [Theory]
    [InlineData("2025-08-01", "2025-10-01")]
    [InlineData("2025-10-01", "2025-08-01")]
    public async Task De_una_en_una_entre_la_leida_y_la_propia_vale_la_que_llegue_antes(string leido, string guardado)
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", vencimientoLeido: Fecha(leido),
            vencimientoGuardado: Fecha(guardado), emisionLeida: new DateOnly(2025, 2, 1));

        var resultado = await escenario.Individual().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), default);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaVencimiento.Should().Be(new DateOnly(2025, 8, 1));
    }

    private static DateOnly? Fecha(string? iso) => iso is null ? null : DateOnly.ParseExact(iso, "yyyy-MM-dd");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_deteccion_individual_o_del_lote_no_cambia_un_original_validado(bool enLote)
    {
        var escenario = new Escenario();
        var (_, revision) = escenario.Sembrar("Confianza baja (62%)");
        escenario.UnitOfWork.ExcepcionAlGuardar = new DocumentoValidadoException(new InvalidOperationException());
        var resultado = await escenario.Individual().Handle(
            new AplicarDeteccionIaDocumentoCommand(revision.Id, SoloSinAlertaDeterminista: enLote), default);
        resultado.Error.Codigo.Should().Be("Documento.EnUso");
    }

    [Theory]
    [MemberData(nameof(MotivosConAlerta))]
    public async Task De_una_en_una_la_revision_con_alerta_se_puede_aceptar(string motivo)
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar(motivo);

        var resultado = await escenario.Individual().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        revision.Resuelta.Should().BeTrue();
        documento.FechaEmision.Should().Be(FechaLeida);
        escenario.Aprobaciones.Aprobaciones.Should().ContainSingle();
    }

    /// <summary>
    /// Una revisión de Documento de Trabajador anterior al cotejo del titular (sin la marca) no se confirma en bloque
    /// (decisión de Chris, 2026-12-06): ni sin alerta, ni enviada a mano. El de Empresa que va detrás sí se acepta, y el del
    /// Trabajador queda intacto.
    /// </summary>
    [Fact]
    public async Task En_bloque_un_documento_de_trabajador_falla_aunque_no_tenga_alerta_sin_tocar_nada_ni_tumbar_los_demas()
    {
        var escenario = new Escenario();
        var deTrabajador = escenario.Sembrar("Confianza baja (62%)", deTrabajador: true);
        var deEmpresa = escenario.Sembrar("Confianza baja (62%)");
        var emision = deTrabajador.Documento.FechaEmision;

        var resultado = await escenario.Bloque().Handle(
            new AceptarDeteccionesIaEnBloqueCommand([deTrabajador.Revision.Id, deEmpresa.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: el de Empresa se acepta, y va detrás del que falla");
        var fallida = resultado.Valor.Resultados.Single(r => r.RevisionId == deTrabajador.Revision.Id);
        fallida.Aceptada.Should().BeFalse();
        fallida.CodigoError.Should().Be(CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente);
        fallida.Mensaje.Should().Contain("Trabajador").And.Contain("uno en uno");

        deTrabajador.Revision.Resuelta.Should().BeFalse();
        deTrabajador.Documento.FechaEmision.Should().Be(emision);
        escenario.Aprobaciones.Aprobaciones.Should().ContainSingle("solo aprueba el de Empresa")
            .Which.DocumentoId.Should().Be(deEmpresa.Documento.Id);
        deEmpresa.Revision.Resuelta.Should().BeTrue();
    }

    /// <summary>Lo que no es de Trabajador sigue entrando en bloque como hoy: la exclusión es por Trabajador, no por «no es de Empresa».</summary>
    [Fact]
    public async Task En_bloque_un_documento_de_vehiculo_se_sigue_aceptando()
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", deVehiculo: true);

        var resultado = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1);
        revision.Resuelta.Should().BeTrue();
        documento.FechaEmision.Should().Be(FechaLeida);
    }

    /// <summary>
    /// Paso 2 de la decisión de Chris (2026-12-06): un Documento de Trabajador cuyo nombre leído es el del Trabajador y sin
    /// ninguna alerta vuelve a entrar en el bloque.
    /// </summary>
    [Fact]
    public async Task En_bloque_un_documento_de_trabajador_con_el_titular_cotejado_y_sin_alertas_se_acepta()
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar(MotivoCotejado, deTrabajador: true);

        var resultado = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1);
        revision.Resuelta.Should().BeTrue();
        documento.FechaEmision.Should().Be(FechaLeida);
    }

    /// <summary>Con la marca de titular cotejado, el tipo, la fecha introducida o la firma siguen sacando la lectura del bloque.</summary>
    [Theory]
    [MemberData(nameof(AlertasCompatiblesConTitularCotejado))]
    public async Task En_bloque_un_documento_de_trabajador_cotejado_con_otra_alerta_falla(string alerta)
    {
        var escenario = new Escenario();
        var conAlerta = escenario.Sembrar($"{alerta}; {MotivosRevisionIa.TitularCotejado}", deTrabajador: true);
        var limpia = escenario.Sembrar(MotivoCotejado, deTrabajador: true);

        var resultado = await escenario.Bloque().Handle(
            new AceptarDeteccionesIaEnBloqueCommand([conAlerta.Revision.Id, limpia.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: la cotejada sin alerta se acepta");
        resultado.Valor.Resultados.Single(r => r.RevisionId == conAlerta.Revision.Id).CodigoError
            .Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);
        conAlerta.Revision.Resuelta.Should().BeFalse();
    }

    /// <summary>
    /// Los casos del piloto de punta a punta, sin base de datos: la lectura simulada pasa por <c>ComputarMotivos</c>, el
    /// motivo compuesto se persiste en la revisión y la revisión se envía al bloque a mano. C1 y C4 a C7 fallan sin tocar
    /// nada; C2 y C3 (el mismo titular escrito de otra forma, el alias) entran.
    /// </summary>
    [Theory]
    [MemberData(nameof(CasosPiloto))]
    public async Task Los_casos_del_piloto_en_el_bloque(string caso, MetadatosDocumentoExtraidosDto lectura, TitularEsperado titular, bool entra)
    {
        var escenario = new Escenario();
        var motivo = VerificacionIaDocumentoService.ComponerMotivo(
            VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), lectura, titular));
        var (documento, revision) = escenario.Sembrar(motivo, deTrabajador: true);
        var emision = documento.FechaEmision;

        var resultado = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(entra ? 1 : 0, caso);
        revision.Resuelta.Should().Be(entra, caso);
        if (!entra)
        {
            resultado.Valor.Resultados.Single().CodigoError.Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente, caso);
            documento.FechaEmision.Should().Be(emision, caso);
            escenario.Aprobaciones.Aprobaciones.Should().BeEmpty(caso);
        }
    }

    public static TheoryData<string, MetadatosDocumentoExtraidosDto, TitularEsperado, bool> CasosPiloto()
    {
        var contraste = new ContrasteTextoDocumentoDto(false, false, [FechaLeida]);
        MetadatosDocumentoExtraidosDto Lectura(string? nombre, int confianza) =>
            new("Formación", FechaLeida, null, true, confianza, null, contraste, NombreTitularDetectado: nombre);

        return new()
        {
            { "C1: A1 de otra persona", Lectura("Hans Beispiel", 99), new TitularEsperado("Petra Muster", null), false },
            { "C2: mismo titular transliterado", Lectura("MUELLER SCHMIDT, JUERGEN", 98), new TitularEsperado("Jürgen Müller-Schmidt", null), true },
            { "C3: alias", Lectura("Pablo Pérez", 97), new TitularEsperado("Pablo Ejemplo Pérez", "Pablo Pérez"), true },
            { "C4: tipo no coincide", Lectura("Juan Prueba", 96) with { TipoDetectado = "Formación PRL básica" }, new TitularEsperado("Juan Prueba", null), false },
            { "C5: fecha introducida no coincide", Lectura("Ana Demo", 97) with { FechaEmisionDetectada = new DateOnly(2025, 2, 10), Contraste = new ContrasteTextoDocumentoDto(false, false, [new DateOnly(2025, 2, 10)]) }, new TitularEsperado("Ana Demo", null), false },
            { "C6: sin firma", Lectura("Luis Muestra", 96) with { TieneFirma = false }, new TitularEsperado("Luis Muestra", null), false },
            { "C7: sin nombre legible", Lectura(null, 95), new TitularEsperado("Petra Muster", null), false },
        };
    }

    /// <summary>
    /// El empleador de punta a punta, con el titular cotejado y sin ninguna otra alerta: solo uno que no es la Empresa del
    /// Trabajador saca el documento del bloque. Si el documento no lo dice, no hay alerta ni se afirma que coincida. En el
    /// motivo no queda nada de lo leído.
    /// </summary>
    [Theory]
    [InlineData("MONTAJES NORTE SL", null, true)]
    [InlineData(null, "B12345674", true)]
    [InlineData(null, null, true)]
    [InlineData(null, "65 170839 J 003", true)]
    [InlineData("Reformas Sur S.L.", null, false)]
    [InlineData("Montajes Norte Servicios, S.L.", null, false)]
    [InlineData(null, "B10380186", false)]
    public async Task El_empleador_leido_en_el_bloque(string? nombre, string? identificador, bool entra)
    {
        var escenario = new Escenario();
        var lectura = Lectura(new ContrasteTextoDocumentoDto(false, false, [FechaLeida])) with
        {
            NombreEmpleadorDetectado = nombre,
            IdentificadorEmpleadorDetectado = identificador
        };
        var motivo = VerificacionIaDocumentoService.ComponerMotivo(VerificacionIaDocumentoService.ComputarMotivos(
            DocumentoLeido(), TipoEsperado(), lectura, Titular(), new EmpleadorEsperado("Montajes Norte, S.L.", "B12345674")));
        var (_, revision) = escenario.Sembrar(motivo, deTrabajador: true);

        var enBloque = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        motivo.Should().Be(entra ? MotivoCotejado : $"{MotivosRevisionIa.EmpleadorNoCoincide}; {MotivosRevisionIa.TitularCotejado}");
        enBloque.Valor.Aceptadas.Should().Be(entra ? 1 : 0);
        if (entra) return;

        enBloque.Valor.Resultados.Single().CodigoError.Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        var individual = await escenario.Individual().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);
        individual.EsExitoso.Should().BeTrue("de una en una decide el Gestor CAE");
    }

    /// <summary>Sin Empresa con la que cotejar, un empleador leído es una alerta (falla cerrado).</summary>
    [Fact]
    public void Un_empleador_leido_sin_empresa_con_la_que_cotejarlo_es_una_alerta() =>
        VerificacionIaDocumentoService.ComputarMotivos(
                DocumentoLeido(), TipoEsperado(),
                Lectura(new ContrasteTextoDocumentoDto(false, false, [FechaLeida])) with { NombreEmpleadorDetectado = "Montajes Norte" }, Titular())
            .Should().Contain(MotivosRevisionIa.EmpleadorNoCoincide);

    /// <summary>Cada caso del piloto deja en el motivo la alerta que le corresponde, o la marca de titular cotejado.</summary>
    [Theory]
    [MemberData(nameof(CasosPiloto))]
    public void Cada_caso_del_piloto_lleva_su_alerta_o_la_marca(string caso, MetadatosDocumentoExtraidosDto lectura, TitularEsperado titular, bool entra)
    {
        var motivos = VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), lectura, titular);

        var esperada = caso[..2] switch
        {
            "C1" => MotivosRevisionIa.TitularNoCoincide,
            "C4" => MotivosRevisionIa.TipoNoCoincide,
            "C5" => MotivosRevisionIa.FechaIntroducidaNoCoincide,
            "C6" => MotivosRevisionIa.SinEvidenciaDeFirma,
            "C7" => MotivosRevisionIa.TitularNoLeido,
            _ => null,
        };
        if (esperada is null)
            motivos.Should().Equal(new[] { MotivosRevisionIa.TitularCotejado }, caso);
        else
            motivos.Where(MotivosRevisionIa.ContieneAlerta).Should().Equal(new[] { esperada }, caso);
        RevisionPara(motivos).TieneTitularCotejado.Should().Be(caso[..2] is not ("C1" or "C7"), caso);
        entra.Should().Be(esperada is null);
    }

    [Fact]
    public async Task En_un_lote_con_documentos_ajenos_solo_se_confirma_el_del_trabajador_cotejado()
    {
        var escenario = new Escenario();
        var carpeta = CorpusDocumentalOutbound.E17CarpetaDeOtraPersona;
        var a1Ajeno = await RevisarDocumentoDelCorpusAsync(
            escenario, carpeta.A1, "A1", CorpusDocumentalOutbound.NombreDeOtraPersona);
        var formacionAjena = await RevisarDocumentoDelCorpusAsync(
            escenario, carpeta.Formacion, "Formación", CorpusDocumentalOutbound.NombreDeOtraPersona);
        var formacionCotejada = await RevisarDocumentoDelCorpusAsync(
            escenario, CorpusDocumentalOutbound.CertificadoFormacion(CorpusDocumentalOutbound.NombreTrabajadorTransliterado),
            "Formación", CorpusDocumentalOutbound.NombreTrabajadorTransliterado);

        var lote = await escenario.Bloque().Handle(
            new AceptarDeteccionesIaEnBloqueCommand([a1Ajeno.Revision.Id, formacionAjena.Revision.Id, formacionCotejada.Revision.Id]),
            CancellationToken.None);

        lote.Valor.Aceptadas.Should().Be(1);
        foreach (var (documento, revision) in new[] { a1Ajeno, formacionAjena })
        {
            revision.Motivo.Should().Be(MotivosRevisionIa.TitularNoCoincide);
            revision.TieneTitularCotejado.Should().BeFalse();
            lote.Valor.Resultados.Single(r => r.RevisionId == revision.Id).CodigoError
                .Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);
            revision.Resuelta.Should().BeFalse();
            documento.Vigencia.Should().Be(VigenciaDocumento.NoCaduca);
        }

        formacionCotejada.Revision.Motivo.Should().Be(MotivoCotejado);
        formacionCotejada.Revision.Resuelta.Should().BeTrue();
        var aprobacion = escenario.Aprobaciones.Aprobaciones.Should().ContainSingle().Which;
        aprobacion.DocumentoId.Should().Be(formacionCotejada.Documento.Id);
        aprobacion.Tipo.Should().Be(TipoAprobacionDocumento.Manual);
        escenario.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(true, true, MotivosRevisionIa.TipoNoCoincide)]
    [InlineData(false, false, MotivosRevisionIa.SinEvidenciaDeFirma)]
    [InlineData(false, null, MotivosRevisionIa.SinEvidenciaDeFirma)]
    public async Task El_nombre_cotejado_no_basta_si_el_tipo_no_coincide_o_falta_evidencia_de_firma(
        bool esPoliza, bool? firmaLeida, string motivoEsperado)
    {
        var escenario = new Escenario();
        var nombre = CorpusDocumentalOutbound.NombreTrabajadorTransliterado;
        // El cotejo de tipo en esta ruta se ejerce sobre un Documento de Trabajador.
        var entrada = esPoliza
            ? CorpusDocumentalOutbound.PolizaEnLugarDeFormacion
            : CorpusDocumentalOutbound.CertificadoFormacion(nombre, conFirma: firmaLeida is true);
        var tipoLeido = esPoliza ? entrada.Texto.Split('\n', 2)[0].TrimEnd('\r') : entrada.TipoSolicitado;
        var (documento, revision) = await RevisarDocumentoDelCorpusAsync(escenario, entrada, tipoLeido, nombre, firmaLeida);

        var lote = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        revision.TieneTitularCotejado.Should().BeTrue();
        revision.Motivo.Should().Be($"{motivoEsperado}; {MotivosRevisionIa.TitularCotejado}");
        revision.FechaEmisionDetectada.Should().Be(CorpusDocumentalOutbound.Emision);
        revision.TieneFirmaDetectada.Should().Be(firmaLeida);
        lote.Valor.Aceptadas.Should().Be(0);
        lote.Valor.Resultados.Single().CodigoError.Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);
        revision.Resuelta.Should().BeFalse();
        documento.Vigencia.Should().Be(VigenciaDocumento.NoCaduca);
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    private static async Task<(Documento Documento, RevisionIaDocumento Revision)> RevisarDocumentoDelCorpusAsync(
        Escenario escenario, DocumentoSinteticoOutbound entrada, string tipoLeido, string nombreLeido,
        bool? firmaLeida = true)
    {
        var campos = new Dictionary<string, string?>
        {
            ["nombreTrabajador"] = nombreLeido,
            ["fechaEmision"] = CorpusDocumentalOutbound.EmisionIso,
            ["tieneFirma"] = firmaLeida?.ToString(),
        };
        var extraccion = new ExtraccionEstructuradaDto(
            tipoLeido, campos, 99, null, Contraste: ContrasteTextoDocumento.Analizar(entrada.Texto));
        var router = new RouterExtraccionMetadatosDocumentoIaService(new DocumentAIRouterServiceFalso(Result.Exito(extraccion)));
        var lectura = await router.ExtraerAsync([1, 2, 3], entrada.TipoSolicitado);
        lectura.EsExitoso.Should().BeTrue();
        return escenario.SembrarLecturaDelCorpus(entrada.TipoSolicitado, lectura.Valor);
    }

    /// <summary>
    /// Ronda 2 de revisión: un Documento de Trabajador sin tipo leído no entra en el bloque aunque la confianza, el nombre,
    /// la fecha y la firma cuadren. El tipo no leído es alerta, igual que el nombre no leído. Control positivo: la misma
    /// lectura con el tipo leído entra.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("Formación", true)]
    public async Task En_bloque_un_documento_de_trabajador_sin_tipo_leido_falla_aunque_lo_demas_cuadre(string? tipoLeido, bool entra)
    {
        var lectura = new MetadatosDocumentoExtraidosDto(
            tipoLeido, FechaLeida, null, true, 96, null, new ContrasteTextoDocumentoDto(false, false, [FechaLeida]),
            NombreTitularDetectado: "Juan Prueba");
        var motivos = VerificacionIaDocumentoService.ComputarMotivos(
            DocumentoLeido(), TipoEsperado(), lectura, new TitularEsperado("Juan Prueba", null));
        motivos.Should().Contain(MotivosRevisionIa.TitularCotejado, "el nombre leído es el del Trabajador");
        motivos.Where(MotivosRevisionIa.ContieneAlerta).Should().Equal(entra ? [] : new[] { MotivosRevisionIa.TipoNoLeido });

        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar(VerificacionIaDocumentoService.ComponerMotivo(motivos), deTrabajador: true);
        var emision = documento.FechaEmision;

        var resultado = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(entra ? 1 : 0);
        revision.Resuelta.Should().Be(entra);
        if (!entra)
        {
            resultado.Valor.Resultados.Single().CodigoError.Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);
            documento.FechaEmision.Should().Be(emision);
            escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        }
    }

    /// <summary>
    /// Ronda 2 de revisión: las mismas palabras en otro orden no son el Trabajador. La lectura lleva la alerta de titular,
    /// sin la marca, y no entra en el bloque.
    /// </summary>
    [Fact]
    public async Task En_bloque_un_nombre_con_las_palabras_permutadas_lleva_la_alerta_de_titular_y_falla()
    {
        var lectura = new MetadatosDocumentoExtraidosDto(
            "Formación", FechaLeida, null, true, 96, null, new ContrasteTextoDocumentoDto(false, false, [FechaLeida]),
            NombreTitularDetectado: "Juan Martín Pérez");
        var motivos = VerificacionIaDocumentoService.ComputarMotivos(
            DocumentoLeido(), TipoEsperado(), lectura, new TitularEsperado("Juan Pérez Martín", null));
        motivos.Should().Equal(MotivosRevisionIa.TitularNoCoincide);

        var escenario = new Escenario();
        var (_, revision) = escenario.Sembrar(VerificacionIaDocumentoService.ComponerMotivo(motivos), deTrabajador: true);

        var resultado = await escenario.Bloque().Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(0);
        resultado.Valor.Resultados.Single().CodigoError.Should().Be(CodigosRevisionIa.CodigoAlertaARevisarIndividualmente);
        revision.Resuelta.Should().BeFalse();
    }

    [Fact]
    public void Sin_trabajador_con_el_que_cotejar_la_lectura_lleva_la_alerta_de_titular()
    {
        var motivos = VerificacionIaDocumentoService.ComputarMotivos(
            DocumentoLeido(), TipoEsperado(), Lectura(new ContrasteTextoDocumentoDto(false, false, [FechaLeida])), titular: null);

        motivos.Should().Equal(MotivosRevisionIa.TitularNoCoincide);
    }

    [Fact]
    public void Sin_ningun_motivo_el_texto_persistido_lleva_la_propuesta_y_la_marca()
    {
        VerificacionIaDocumentoService.ComponerMotivo([MotivosRevisionIa.TitularCotejado])
            .Should().Be($"Propuesta lista para confirmación humana; {MotivosRevisionIa.TitularCotejado}");
        VerificacionIaDocumentoService.ComponerMotivo(["Confianza baja (50%)", MotivosRevisionIa.TitularCotejado])
            .Should().Be($"Confianza baja (50%); {MotivosRevisionIa.TitularCotejado}");
    }

    [Fact]
    public async Task De_uno_en_uno_se_acepta_un_documento_de_trabajador_en_cartera()
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", deTrabajador: true);

        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [documento.TrabajadorId!.Value]);
        var resultado = await escenario.Individual(cartera).Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        revision.Resuelta.Should().BeTrue();
        documento.FechaEmision.Should().Be(FechaLeida);
        escenario.Aprobaciones.Aprobaciones.Should().ContainSingle();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Vehiculo, false)]
    [InlineData(AmbitoAplicacion.Proyecto, false)]
    [InlineData(AmbitoAplicacion.Cliente, false)]
    [InlineData(AmbitoAplicacion.Empresa, false)]
    [InlineData(AmbitoAplicacion.Vehiculo, true)]
    [InlineData(AmbitoAplicacion.Proyecto, true)]
    [InlineData(AmbitoAplicacion.Cliente, true)]
    [InlineData(AmbitoAplicacion.Empresa, true)]
    public async Task Aceptar_una_revision_de_empresa_cliente_empresarial_vehiculo_o_proyecto_requiere_vision_total(
        AmbitoAplicacion ambito, bool enBloque)
    {
        var escenario = new Escenario();
        var clienteEmpresarialId = Guid.NewGuid();
        var proyecto = ambito == AmbitoAplicacion.Proyecto
            ? Proyecto.Crear(clienteEmpresarialId, Guid.NewGuid(), "Reforma", FechaLeida, null, null)
            : null;
        var proyectos = new ProyectosQueryContextFalso();
        if (proyecto is not null) proyectos.ListaProyectos.Add(proyecto);
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)",
            deVehiculo: ambito == AmbitoAplicacion.Vehiculo, proyectoId: proyecto?.Id,
            clienteEmpresarialId: ambito == AmbitoAplicacion.Cliente ? clienteEmpresarialId : null);
        var (_, auditoria) = VincularAuditoria(revision, escenario.Auditorias);
        var fechaEmision = documento.FechaEmision;
        var vigencia = documento.Vigencia;
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            trabajadorIdsVisibles: [Guid.NewGuid()], clienteIdsVisibles: [clienteEmpresarialId],
            empresaIdsParaGestion: documento.EmpresaId is { } empresaId ? [empresaId] : [],
            vehiculoIdsVisibles: documento.VehiculoId is { } vehiculoId ? [vehiculoId] : []);

        (await cartera.DocumentoVisibleAsync(documento, proyectos)).Should().BeTrue("la regla por propietario permitiría aceptarla");

        async Task<string?> CodigoAlAceptarAsync(IAlcanceDatosService alcance)
        {
            if (enBloque)
            {
                var bloque = await escenario.Bloque(alcance).Handle(new AceptarDeteccionesIaEnBloqueCommand([revision.Id]), CancellationToken.None);
                bloque.EsExitoso.Should().BeTrue();
                return bloque.Valor.Resultados.Single().CodigoError;
            }

            var individual = await escenario.Individual(alcance).Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);
            return individual.EsExitoso ? null : individual.Error.Codigo;
        }

        (await CodigoAlAceptarAsync(cartera)).Should().Be("RevisionIa.NoEncontrada");
        documento.FechaEmision.Should().Be(fechaEmision);
        documento.Vigencia.Should().Be(vigencia);
        revision.Resuelta.Should().BeFalse();
        auditoria.DecisionHumana.Should().BeNull();
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);

        (await CodigoAlAceptarAsync(new AlcanceDatosServiceFalso())).Should().BeNull();
        documento.FechaEmision.Should().Be(FechaLeida);
        revision.Resuelta.Should().BeTrue();
        auditoria.DecisionHumana.Should().Be(DecisionHumanaIa.ConfirmadaManual);
        escenario.Aprobaciones.Aprobaciones.Should().ContainSingle();
        escenario.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    public enum ArchivoSembrado { EnAlmacen, FueraDelAlmacen, SinClave }

    /// <summary>
    /// Sin archivo visible no hay «Aceptar» (decisión de Chris, 2026-12-06): si el almacén no tiene el archivo del Documento
    /// (o el Documento no tiene archivo), la aceptación falla sin tocar el Documento, la revisión ni las aprobaciones. Con el
    /// archivo en el almacén, la misma revisión se acepta (control positivo: la diferencia la pone solo el archivo).
    /// </summary>
    [Theory]
    [InlineData(ArchivoSembrado.FueraDelAlmacen, false)]
    [InlineData(ArchivoSembrado.SinClave, false)]
    [InlineData(ArchivoSembrado.EnAlmacen, true)]
    public async Task De_una_en_una_solo_se_acepta_si_el_archivo_esta_en_el_almacen(ArchivoSembrado archivo, bool aceptada)
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", deTrabajador: true, archivo: archivo);
        var emision = documento.FechaEmision;

        var resultado = await escenario.Individual().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsExitoso.Should().Be(aceptada);
        revision.Resuelta.Should().Be(aceptada);
        documento.FechaEmision.Should().Be(aceptada ? FechaLeida : emision);
        escenario.Aprobaciones.Aprobaciones.Should().HaveCount(aceptada ? 1 : 0);
        if (!aceptada)
        {
            resultado.Error.Codigo.Should().Be(CodigosRevisionIa.CodigoArchivoNoDisponible);
            escenario.UnitOfWork.VecesGuardado.Should().Be(0, "no se guarda nada");
        }
    }

    /// <summary>En bloque, la revisión sin archivo falla con su motivo y no tumba la que va detrás.</summary>
    [Fact]
    public async Task En_bloque_la_revision_sin_archivo_falla_sin_tumbar_las_demas()
    {
        var escenario = new Escenario();
        var sinArchivo = escenario.Sembrar("Confianza baja (62%)", archivo: ArchivoSembrado.FueraDelAlmacen);
        var conArchivo = escenario.Sembrar("Confianza baja (62%)");

        var resultado = await escenario.Bloque().Handle(
            new AceptarDeteccionesIaEnBloqueCommand([sinArchivo.Revision.Id, conArchivo.Revision.Id]), CancellationToken.None);

        resultado.Valor.Aceptadas.Should().Be(1, "control positivo: la que tiene archivo se acepta");
        resultado.Valor.Resultados.Single(r => r.RevisionId == sinArchivo.Revision.Id).CodigoError
            .Should().Be(CodigosRevisionIa.CodigoArchivoNoDisponible);
        sinArchivo.Revision.Resuelta.Should().BeFalse();
        conArchivo.Revision.Resuelta.Should().BeTrue();
    }

    /// <summary>
    /// Un Command de escritura con cartera: fuera de la Asignación de Cartera del Gestor CAE responde «no encontrada» aunque
    /// el archivo falte, sin decir si falta (el alcance va antes que el almacén).
    /// </summary>
    [Fact]
    public async Task Fuera_de_cartera_no_revela_si_el_archivo_falta()
    {
        var escenario = new Escenario();
        var (_, revision) = escenario.Sembrar("Confianza baja (62%)", deTrabajador: true, archivo: ArchivoSembrado.FueraDelAlmacen);

        var resultado = await escenario.Individual(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [])).Handle(
            new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        revision.Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Fuera_de_alcance_no_revela_que_la_revision_tiene_alerta()
    {
        var escenario = new Escenario();
        var (_, revision) = escenario.Sembrar(MotivosRevisionIa.NoAptoORestriccion, deTrabajador: true);

        var resultado = await escenario.Individual(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [])).Handle(
            new AplicarDeteccionIaDocumentoCommand(revision.Id, SoloSinAlertaDeterminista: true), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
    }

    /// <summary>
    /// El alcance se comprueba antes que el estado de la revisión: fuera de la cartera del Gestor CAE, una revisión ya
    /// gestionada o sin fecha leída responde «no encontrada», igual que una pendiente. Con acceso, la misma revisión
    /// responde con su estado (control positivo: la diferencia la pone solo el alcance).
    /// </summary>
    [Theory]
    [InlineData(false, true, "RevisionIa.NoEncontrada")]
    [InlineData(true, true, "RevisionIa.YaResuelta")]
    [InlineData(false, false, "RevisionIa.NoEncontrada")]
    [InlineData(true, false, "RevisionIa.SinFechaDetectada")]
    public async Task El_estado_de_una_revision_solo_se_dice_a_quien_tiene_alcance(bool conAlcance, bool yaGestionada, string codigoEsperado)
    {
        var escenario = new Escenario();
        var (_, revision) = escenario.Sembrar("Confianza baja (62%)", deTrabajador: true, sinFechaLeida: !yaGestionada);
        if (yaGestionada) revision.Resolver();

        // Sin alcance, ningún Trabajador visible; con alcance, sin restricción (null), como un rol de visión total.
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: conAlcance, trabajadorIdsVisibles: conAlcance ? null : Array.Empty<Guid>());
        var resultado = await escenario.Individual(alcance).Handle(
            new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigoEsperado);
    }

    /// <summary>
    /// Fuera de la Asignación de Cartera (o sin visión total, para un Documento de Empresa), una revisión inexistente, una
    /// abierta y una ya resuelta responden lo mismo: «ya resuelta» confirmaría que existe y revelaría su estado.
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Descartar_fuera_de_cartera_no_revela_el_estado_ni_guarda_cambios(bool? resuelta, bool deTrabajador)
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", deTrabajador: deTrabajador);
        if (resuelta is true) revision.Resolver();

        var (handler, auditoria) = ResolverConAuditoria(escenario, documento, revision,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: []));

        var revisionId = resuelta.HasValue ? revision.Id : Guid.NewGuid();
        var resultado = await handler.Handle(new ResolverRevisionIaDocumentoCommand(revisionId), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        resultado.Error.Mensaje.Should().Be("No encontramos esta revisión.");
        revision.Resuelta.Should().Be(resuelta is true);
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        auditoria.DecisionHumana.Should().BeNull();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Control positivo: quien sí ve el Documento recibe el estado real y tampoco se guarda nada.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Descartar_dentro_de_alcance_una_revision_ya_resuelta_responde_ya_resuelta(bool deTrabajador)
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", deTrabajador: deTrabajador);
        revision.Resolver();
        var alcance = deTrabajador
            ? new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [documento.TrabajadorId!.Value])
            : new AlcanceDatosServiceFalso();

        var (handler, auditoria) = ResolverConAuditoria(escenario, documento, revision, alcance);
        var resultado = await handler.Handle(new ResolverRevisionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.YaResuelta");
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        auditoria.DecisionHumana.Should().BeNull();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Descartar_un_documento_de_vehiculo_o_proyecto_requiere_la_vision_total_de_la_cola(bool deVehiculo)
    {
        var escenario = new Escenario();
        var propietarioId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        var documento = deVehiculo
            ? Documento.DeVehiculo(propietarioId, tipoId, FechaLeida, VigenciaDocumento.NoCaduca)
            : Documento.DeProyecto(propietarioId, tipoId, FechaLeida, VigenciaDocumento.NoCaduca);
        var revision = RevisionIaDocumento.Crear(documento.Id, 62, "Formación", FechaLeida, null, true, "Confianza baja (62%)");
        escenario.Revisiones.Agregar(revision);
        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.Add(documento);
        documentos.ListaRevisionesIaDocumento.Add(revision);
        var (auditorias, auditoria) = VincularAuditoria(revision);

        Task<Result> DescartarCon(IAlcanceDatosService alcance) => new ResolverRevisionIaDocumentoCommandHandler(
            escenario.Revisiones, escenario.Aprobaciones, auditorias, documentos, alcance,
            new CurrentUserServiceFalso(Guid.NewGuid()), escenario.UnitOfWork)
            .Handle(new ResolverRevisionIaDocumentoCommand(revision.Id), CancellationToken.None);

        var carteraAcotada = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            trabajadorIdsVisibles: [Guid.NewGuid()], vehiculoIdsVisibles: [propietarioId]);
        ColaRevisionIa.Pendientes(documentos, await carteraAcotada.ObtenerTrabajadorIdsVisiblesAsync()).Count().Should().Be(0);
        var fueraDeCola = await DescartarCon(carteraAcotada);
        fueraDeCola.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        revision.Resuelta.Should().BeFalse();
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        auditoria.DecisionHumana.Should().BeNull();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);

        var visionTotal = new AlcanceDatosServiceFalso();
        ColaRevisionIa.Pendientes(documentos, await visionTotal.ObtenerTrabajadorIdsVisiblesAsync()).Count().Should().Be(1);
        var enCola = await DescartarCon(visionTotal);
        enCola.EsExitoso.Should().BeTrue();
        revision.Resuelta.Should().BeTrue();
        escenario.Aprobaciones.Aprobaciones.Should().ContainSingle(a => a.DocumentoId == documento.Id);
        auditoria.DecisionHumana.Should().Be(DecisionHumanaIa.DescartadaManual);
        escenario.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Descartar_una_revision_ya_resuelta_sin_documento_responde_no_encontrada()
    {
        var escenario = new Escenario();
        var revision = RevisionIaDocumento.Crear(Guid.NewGuid(), 62, "Formación", FechaLeida, null, true, "Confianza baja (62%)");
        revision.Resolver();
        escenario.Revisiones.Agregar(revision);
        var (handler, auditoria) = ResolverConAuditoria(escenario, null, revision, new AlcanceDatosServiceFalso());

        var resultado = await handler.Handle(new ResolverRevisionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RevisionIa.NoEncontrada");
        escenario.Aprobaciones.Aprobaciones.Should().BeEmpty();
        auditoria.DecisionHumana.Should().BeNull();
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    private static (ResolverRevisionIaDocumentoCommandHandler Handler, AuditoriaExtraccionIa Auditoria) ResolverConAuditoria(
        Escenario escenario, Documento? documento, RevisionIaDocumento revision, IAlcanceDatosService alcance)
    {
        var (auditorias, auditoria) = VincularAuditoria(revision);
        var documentos = new DocumentosQueryContextFalso();
        if (documento is not null) documentos.ListaDocumentos.Add(documento);
        var handler = new ResolverRevisionIaDocumentoCommandHandler(
            escenario.Revisiones, escenario.Aprobaciones, auditorias, documentos, alcance,
            new CurrentUserServiceFalso(Guid.NewGuid()), escenario.UnitOfWork);
        return (handler, auditoria);
    }

    private static (AuditoriaExtraccionIaRepositorioFalso Repositorio, AuditoriaExtraccionIa Auditoria) VincularAuditoria(
        RevisionIaDocumento revision, AuditoriaExtraccionIaRepositorioFalso? repositorio = null)
    {
        var auditorias = repositorio ?? new AuditoriaExtraccionIaRepositorioFalso();
        var auditoria = AuditoriaExtraccionIa.Crear(
            new string('a', AuditoriaExtraccionIa.LongitudHash), "Formación", "prueba", 1, null, null, 2, 65, null, revision.DocumentoId);
        auditorias.Agregar(auditoria);
        revision.VincularAuditoriaExtraccionIa(auditoria.Id);
        return (auditorias, auditoria);
    }

    [Fact]
    public void La_lectura_parcial_se_persiste_como_motivo_con_las_paginas_sin_leer_y_cuenta_como_alerta()
    {
        var motivos = VerificacionIaDocumentoService.ComputarMotivos(
            DocumentoLeido(), TipoEsperado(), Lectura(new ContrasteTextoDocumentoDto(false, false, [FechaLeida])) with { PaginasSinLeer = 26 }, Titular());

        motivos[0].Should().Be(MotivosRevisionIa.LecturaParcial(26)).And.Contain("26 página(s) sin leer");
        RevisionPara(motivos).TieneAlertaDeterminista.Should().BeTrue();
    }

    [Fact]
    public void Una_lectura_completa_y_contrastada_no_tiene_alerta_aunque_tenga_otros_motivos()
    {
        var limpia = Lectura(new ContrasteTextoDocumentoDto(false, false, [FechaLeida]));

        var motivos = VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), limpia with { ConfianzaGeneral = 50 }, Titular());

        motivos.Should().Equal(new[] { "Confianza baja (50%)", MotivosRevisionIa.TitularCotejado }, "control positivo: la baja confianza sí es un motivo");
        RevisionPara(motivos).TieneAlertaDeterminista.Should().BeFalse();
    }

    [Fact]
    public void Al_recortar_el_motivo_se_conservan_las_alertas_que_la_pantalla_no_ensena_en_otro_sitio()
    {
        var peorCaso = new MetadatosDocumentoExtraidosDto(
            "Otro tipo", new DateOnly(2026, 3, 1), null, null, 1, null, new ContrasteTextoDocumentoDto(true, true, []), PaginasSinLeer: 99_999);

        var motivos = VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), peorCaso, Titular());

        string.Join("; ", motivos).Length.Should().BeGreaterThan(RevisionIaDocumento.LongitudMaximaMotivo, "control positivo: este motivo se recorta");
        RevisionPara(motivos).Motivo.Should()
            .Contain(MotivosRevisionIa.LecturaParcial(99_999))
            .And.Contain(MotivosRevisionIa.TextoDirigidoAlLector)
            .And.Contain(MotivosRevisionIa.NoAptoORestriccion)
            .And.Contain(MotivosRevisionIa.FechaEmisionNoEscrita)
            .And.Contain(MotivosRevisionIa.TitularNoLeido);
        RevisionPara(motivos).TieneAlertaDeterminista.Should().BeTrue();
    }

    /// <summary>
    /// Con todas las alertas que pueden coincidir en una lectura, el motivo cabe en el máximo y se reconocen todas, enteras
    /// o en su forma breve. El peor caso se mide por quien escribe el motivo, porque la suma del catálogo entero no es
    /// alcanzable: cada revisión la crea una sola verificación, <see cref="MotivosRevisionIa.SinContraste"/> excluye las
    /// alertas del contraste, y el nombre y el tipo no pueden a la vez faltar y no coincidir.
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public void El_peor_caso_de_la_lectura_ia_cabe_en_el_motivo_y_conserva_todas_sus_alertas(
        bool conContraste, bool nombreLeido, bool tipoLeido)
    {
        var contraste = conContraste ? new ContrasteTextoDocumentoDto(true, true, []) : null;
        var peorCaso = new MetadatosDocumentoExtraidosDto(
            tipoLeido ? "Otro tipo" : null, FechaLeida.AddDays(1), null, false, 1, null, contraste, PaginasSinLeer: int.MaxValue,
            NombreTitularDetectado: nombreLeido ? "Otra Persona" : null, NombreEmpleadorDetectado: "Otra Empresa");
        List<(string Entera, string Breve)> esperadas =
        [
            (MotivosRevisionIa.LecturaParcial(int.MaxValue), "[Lectura parcial]"),
            nombreLeido ? (MotivosRevisionIa.TitularNoCoincide, "[Nombre discrepante]") : (MotivosRevisionIa.TitularNoLeido, "[Nombre no leído]"),
            (MotivosRevisionIa.EmpleadorNoCoincide, "[Empleador no coincide]"),
            tipoLeido ? (MotivosRevisionIa.TipoNoCoincide, "[Otro tipo]") : (MotivosRevisionIa.TipoNoLeido, "[Sin tipo]"),
            (MotivosRevisionIa.FechaIntroducidaNoCoincide, "[Otra fecha]"),
            (MotivosRevisionIa.SinEvidenciaDeFirma, "[Sin firma]"),
        ];
        if (conContraste)
            esperadas.AddRange([
                (MotivosRevisionIa.TextoDirigidoAlLector, "[Texto dirigido al lector]"),
                (MotivosRevisionIa.NoAptoORestriccion, "[No apto o restricción]"),
                (MotivosRevisionIa.FechaEmisionNoEscrita, "[Fecha no escrita]")]);
        else
            esperadas.Add((MotivosRevisionIa.SinContraste, "[Sin contraste]"));

        var motivos = VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), peorCaso, Titular());
        var revision = RevisionPara(motivos);

        motivos.Where(MotivosRevisionIa.ContieneAlerta).Should().BeEquivalentTo(
            esperadas.Select(e => e.Entera), "control positivo: están todas las que pueden coincidir");
        revision.Motivo.Length.Should().BeLessThanOrEqualTo(RevisionIaDocumento.LongitudMaximaMotivo);
        esperadas.Should().OnlyContain(e => revision.Motivo.Contains(e.Entera) || revision.Motivo.Contains(e.Breve));
        revision.TieneAlertaDeterminista.Should().BeTrue();
    }
    [Fact]
    public void El_peor_caso_de_la_validacion_oficial_cabe_entero_en_el_motivo()
    {
        var cifMaximo = new string('X', VerificacionDocumentoOficial.LongitudMaximaCif);

        var alertas = $"{MotivosRevisionIa.CertificadoEnNegativo} {MotivosRevisionIa.CifNoCoincideConElPropietario(cifMaximo, cifMaximo)}";

        alertas.Length.Should().BeLessThanOrEqualTo(RevisionIaDocumento.LongitudMaximaMotivo);
        MotivosRevisionIa.FirmaNoCuadraConElContenido.Length.Should().BeLessThanOrEqualTo(RevisionIaDocumento.LongitudMaximaMotivo);
    }

    private static Documento DocumentoLeido() =>
        Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), FechaLeida, VigenciaDocumento.NoCaduca);

    private static TipoDocumento TipoEsperado() =>
        new("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);

    private static MetadatosDocumentoExtraidosDto Lectura(ContrasteTextoDocumentoDto contraste) =>
        new("Formación", FechaLeida, null, true, 96, null, contraste, NombreTitularDetectado: "Petra Muster");

    private static TitularEsperado Titular() => new("Petra Muster", null);

    private static RevisionIaDocumento RevisionPara(IReadOnlyList<string> motivos) =>
        RevisionIaDocumento.Crear(Guid.NewGuid(), 96, "Formación", FechaLeida, null, true, string.Join("; ", motivos));

    private sealed class RevisionesFalsas : IRevisionIaDocumentoRepository
    {
        private readonly List<RevisionIaDocumento> _revisiones = [];
        public Task<RevisionIaDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(_revisiones.SingleOrDefault(r => r.Id == id));
        public void Agregar(RevisionIaDocumento revision) => _revisiones.Add(revision);
    }

    private sealed class AprobacionesFalsas : IAprobacionDocumentoRepository
    {
        public List<AprobacionDocumento> Aprobaciones { get; } = [];
        public void Agregar(AprobacionDocumento aprobacion) => Aprobaciones.Add(aprobacion);
    }

    private sealed class DescarteFalso : IDescarteCambiosPendientes
    {
        public void DescartarCambiosPendientes()
        {
        }
    }

    /// <summary>Despacha al handler real: lo que se prueba es que el bloque activa la regla, no que un doble la imite.</summary>
    private sealed class MediadorDirecto(AplicarDeteccionIaDocumentoCommandHandler individual) : IMediator
    {
        public async Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default) =>
            request is AplicarDeteccionIaDocumentoCommand c
                ? (T)(object)await individual.Handle(c, cancellationToken)
                : throw new NotSupportedException(request.GetType().Name);

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<T>(T notification, CancellationToken cancellationToken = default) where T : INotification => throw new NotSupportedException();
    }
}
