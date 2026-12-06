using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.AceptarDeteccionesIaEnBloque;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.Commands.ResolverRevisionIaDocumento;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.DocumentosIa;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using FluentAssertions;
using MediatR;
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
    ];

    private sealed class Escenario
    {
        private readonly TiposDocumentoQueryContextFalso _tipos = new();
        private readonly TipoDocumento _tipo = new("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);

        public DocumentoRepositorioFalso Documentos { get; } = new();
        public RevisionesFalsas Revisiones { get; } = new();
        public AprobacionesFalsas Aprobaciones { get; } = new();
        public UnitOfWorkFalso UnitOfWork { get; } = new();

        /// <summary>El almacén del Tenant: cada Documento sembrado guarda aquí su archivo, salvo que se pida lo contrario.</summary>
        public FileStorageServiceFalso Almacen { get; } = new();

        public Escenario() => _tipos.ListaTiposDocumento.Add(_tipo);

        /// <summary>
        /// Por defecto un Documento de Empresa: un Documento de Trabajador no se acepta en bloque mientras no haya cotejo del
        /// titular del documento con el Trabajador (<see cref="CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente"/>),
        /// así que las pruebas de las alertas necesitan uno que sí pueda entrar.
        /// </summary>
        /// <param name="archivo">
        /// <see cref="ArchivoSembrado.EnAlmacen"/> por defecto; <see cref="ArchivoSembrado.FueraDelAlmacen"/> deja una clave que
        /// el almacén no tiene (el visor responde 404) y <see cref="ArchivoSembrado.SinClave"/>, un Documento sin archivo.
        /// </param>
        public (Documento Documento, RevisionIaDocumento Revision) Sembrar(
            string motivo, bool deTrabajador = false, bool deVehiculo = false, bool sinFechaLeida = false,
            ArchivoSembrado archivo = ArchivoSembrado.EnAlmacen)
        {
            var archivoUrl = archivo switch
            {
                ArchivoSembrado.EnAlmacen => Almacen.GuardarAsync(new MemoryStream("%PDF-1.4\n%%EOF"u8.ToArray()), "lectura.pdf").Result,
                ArchivoSembrado.FueraDelAlmacen => "no-esta-en-el-almacen.pdf",
                _ => null
            };
            var documento = deTrabajador
                ? Documento.DeTrabajador(Guid.NewGuid(), _tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca, archivoUrl)
                : deVehiculo
                    ? Documento.DeVehiculo(Guid.NewGuid(), _tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca, archivoUrl)
                    : Documento.DeEmpresa(Guid.NewGuid(), _tipo.Id, new DateOnly(2025, 1, 1), VigenciaDocumento.NoCaduca, archivoUrl);
            Documentos.Agregar(documento);
            var revision = RevisionIaDocumento.Crear(documento.Id, 99, "Formación", sinFechaLeida ? null : FechaLeida, null, true, motivo);
            Revisiones.Agregar(revision);
            return (documento, revision);
        }

        public AplicarDeteccionIaDocumentoCommandHandler Individual(IAlcanceDatosService? alcance = null) => new(
            Revisiones, Documentos, Aprobaciones, new AuditoriaExtraccionIaRepositorioFalso(), _tipos,
            alcance ?? new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(), new CurrentUserServiceFalso(Guid.NewGuid()),
            Almacen, new PublisherFalso(), UnitOfWork);

        public AceptarDeteccionesIaEnBloqueCommandHandler Bloque() => new(
            new MediadorDirecto(Individual()), new DescarteFalso(), NullLogger<AceptarDeteccionesIaEnBloqueCommandHandler>.Instance);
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
    /// Ningún Documento de Trabajador se confirma en bloque mientras no exista un cotejo del titular del documento con el
    /// Trabajador (decisión de Chris, 2026-12-06): ni con confianza alta y sin alerta, ni enviado a mano. El de Empresa que
    /// va detrás sí se acepta, y el del Trabajador queda intacto.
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

    [Fact]
    public async Task De_uno_en_uno_un_documento_de_trabajador_se_sigue_aceptando()
    {
        var escenario = new Escenario();
        var (documento, revision) = escenario.Sembrar("Confianza baja (62%)", deTrabajador: true);

        var resultado = await escenario.Individual().Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        revision.Resuelta.Should().BeTrue();
        documento.FechaEmision.Should().Be(FechaLeida);
        escenario.Aprobaciones.Aprobaciones.Should().ContainSingle();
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

    private static (ResolverRevisionIaDocumentoCommandHandler Handler, AuditoriaExtraccionIa Auditoria) ResolverConAuditoria(
        Escenario escenario, Documento documento, RevisionIaDocumento revision, IAlcanceDatosService alcance)
    {
        var auditorias = new AuditoriaExtraccionIaRepositorioFalso();
        var auditoria = AuditoriaExtraccionIa.Crear(
            new string('a', AuditoriaExtraccionIa.LongitudHash), "Formación", "prueba", 1, null, null, 2, 65, null, documento.Id);
        auditorias.Agregar(auditoria);
        revision.VincularAuditoriaExtraccionIa(auditoria.Id);
        var documentos = new DocumentosQueryContextFalso();
        documentos.ListaDocumentos.Add(documento);
        var handler = new ResolverRevisionIaDocumentoCommandHandler(
            escenario.Revisiones, escenario.Aprobaciones, auditorias, documentos, alcance,
            new CurrentUserServiceFalso(Guid.NewGuid()), escenario.UnitOfWork);
        return (handler, auditoria);
    }

    [Fact]
    public void La_lectura_parcial_se_persiste_como_motivo_con_las_paginas_sin_leer_y_cuenta_como_alerta()
    {
        var motivos = VerificacionIaDocumentoService.ComputarMotivos(
            DocumentoLeido(), TipoEsperado(), Lectura(new ContrasteTextoDocumentoDto(false, false, [FechaLeida])) with { PaginasSinLeer = 26 });

        motivos[0].Should().Be(MotivosRevisionIa.LecturaParcial(26)).And.Contain("26 página(s) sin leer");
        RevisionPara(motivos).TieneAlertaDeterminista.Should().BeTrue();
    }

    [Fact]
    public void Una_lectura_completa_y_contrastada_no_tiene_alerta_aunque_tenga_otros_motivos()
    {
        var limpia = Lectura(new ContrasteTextoDocumentoDto(false, false, [FechaLeida]));

        var motivos = VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), limpia with { ConfianzaGeneral = 50 });

        motivos.Should().ContainSingle("control positivo: la baja confianza sí es un motivo").Which.Should().Contain("Confianza baja");
        RevisionPara(motivos).TieneAlertaDeterminista.Should().BeFalse();
    }

    [Fact]
    public void Ninguna_alerta_se_pierde_al_recortar_el_motivo_cuando_coinciden_todos()
    {
        var peorCaso = new MetadatosDocumentoExtraidosDto(
            "Otro tipo", new DateOnly(2026, 3, 1), null, null, 1, null, new ContrasteTextoDocumentoDto(true, true, []), PaginasSinLeer: 99_999);

        var motivos = VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), peorCaso);

        string.Join("; ", motivos).Length.Should().BeGreaterThan(RevisionIaDocumento.LongitudMaximaMotivo, "control positivo: este motivo se recorta");
        RevisionPara(motivos).Motivo.Should()
            .Contain(MotivosRevisionIa.LecturaParcial(99_999))
            .And.Contain(MotivosRevisionIa.TextoDirigidoAlLector)
            .And.Contain(MotivosRevisionIa.NoAptoORestriccion)
            .And.Contain(MotivosRevisionIa.FechaEmisionNoEscrita);
    }

    /// <summary>
    /// Las alertas caben enteras para que la persona las vea todas, no solo para que quede alguna. El peor caso se mide por
    /// quien escribe el motivo, porque la suma del catálogo entero no es alcanzable: cada revisión la crea una sola
    /// verificación (y nada reescribe su motivo), <see cref="MotivosRevisionIa.SinContraste"/> excluye las alertas del
    /// contraste, y en la validación oficial la firma alterada sale antes del cotejo.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void El_peor_caso_de_la_lectura_ia_cabe_entero_en_el_motivo(bool conContraste)
    {
        var contraste = conContraste ? new ContrasteTextoDocumentoDto(true, true, []) : null;
        var peorCaso = new MetadatosDocumentoExtraidosDto(
            "Formación", FechaLeida, null, true, 96, null, contraste, PaginasSinLeer: int.MaxValue);

        var alertas = VerificacionIaDocumentoService.ComputarMotivos(DocumentoLeido(), TipoEsperado(), peorCaso)
            .Where(MotivosRevisionIa.ContieneAlerta)
            .ToList();

        alertas.Should().HaveCount(conContraste ? 4 : 2, "control positivo: están todas las que pueden coincidir");
        string.Join("; ", alertas).Length.Should().BeLessThanOrEqualTo(RevisionIaDocumento.LongitudMaximaMotivo);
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
        new("Formación", FechaLeida, null, true, 96, null, contraste);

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
