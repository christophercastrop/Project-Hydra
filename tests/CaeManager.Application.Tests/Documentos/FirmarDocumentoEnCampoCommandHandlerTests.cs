using System.Text;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Documentos.Commands.FirmarDocumentoEnCampo;
using CaeManager.Application.Documentos.Commands.GuardarFirmaGuardadaUsuario;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

public class FirmarDocumentoEnCampoCommandHandlerTests
{
    private const string TrazoPngBase64 = "aVZCT1J3MEtHZ289";
    private static readonly Guid UsuarioActualId = Guid.NewGuid();

    /// <summary>Por defecto, un PDF de una página sin firma digital. Que se detecte en un PDF de verdad lo prueba <c>UnionSobrePdfRealTests</c>.</summary>
    private sealed class InspectorFalso(PresupuestoMemoriaDocumentos presupuesto) : IUnidorPdf
    {
        public Func<Result<InfoPdfParaUnir>> Respuesta { get; set; } = () => Result.Exito(new InfoPdfParaUnir(1, EstaFirmado: false));
        public int Inspecciones { get; private set; }
        public long ReservadoAlInspeccionar { get; private set; }

        /// <summary>La de una unión tiene un tope de páginas menor: firmar en campo no la usa.</summary>
        public Task<Result<InfoPdfParaUnir>> InspeccionarAsync(byte[] contenidoPdf, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<InfoPdfParaUnir>> InspeccionarParaFirmarAsync(byte[] contenidoPdf, CancellationToken cancellationToken)
        {
            Inspecciones++;
            ReservadoAlInspeccionar = presupuesto.Reservado;
            return Task.FromResult(Respuesta());
        }

        public Task<Result<PdfUnido>> UnirAsync(IReadOnlyList<byte[]> pdfs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class Contexto
    {
        public Contexto() => Inspector = new InspectorFalso(Presupuesto);

        public PresupuestoMemoriaDocumentos Presupuesto { get; } =
            new(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        public InspectorFalso Inspector { get; }
        public DocumentoRepositorioFalso Documentos { get; } = new();
        public TiposDocumentoQueryContextFalso TiposDocumento { get; } = new();
        public FirmaDigitalDocumentoRepositorioFalso FirmasDigitales { get; } = new();
        public FirmaEnCampoDocumentoRepositorioFalso FirmasEnCampo { get; } = new();
        public FirmaGuardadaUsuarioRepositorioFalso FirmaGuardada { get; } = new();
        public SelloEmpresaRepositorioFalso SelloEmpresa { get; } = new();
        public AcreditacionDocumentoPlataformaRepositorioFalso Acreditaciones { get; } = new();
        public FileStorageServiceFalso Almacenamiento { get; } = new();
        public EstampadoFirmaEnCampoPdfServiceFalso Estampador { get; } = new();
        public MediatorFalso Mediator { get; } = new() { Respuesta = Result.Exito() };
        public PublisherFalso Publisher { get; } = new();
        public UnitOfWorkFalso UnitOfWork { get; } = new();
        public RegistroDeAvisos<FirmarDocumentoEnCampoCommandHandler> Registro { get; } = new();

        public FirmarDocumentoEnCampoCommandHandler CrearHandler(
            bool sinUsuario = false, string? rol = "GestorCae", AlcanceDatosServiceFalso? alcanceDatos = null) =>
            new(Documentos, TiposDocumento, alcanceDatos ?? new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
                FirmasDigitales, FirmasEnCampo, FirmaGuardada, SelloEmpresa,
                new ReinicioAcreditacionesTrasFirmaEnCampo(Acreditaciones), Almacenamiento, Presupuesto, Inspector, Estampador,
                new CurrentUserServiceFalso(sinUsuario ? null : UsuarioActualId, rol), new DirectorioUsuariosServiceFalso(),
                Mediator, Publisher, UnitOfWork, Registro);

        public async Task<Documento> CrearDocumentoConArchivoAsync(CaeManager.Domain.Documentos.TipoDocumento tipoDocumento)
        {
            TiposDocumento.ListaTiposDocumento.Add(tipoDocumento);
            var url = await Almacenamiento.GuardarAsync(
                new MemoryStream(Encoding.UTF8.GetBytes("contenido-original")), "original.pdf");
            var documento = Documento.DeTrabajador(Guid.NewGuid(), tipoDocumento.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca, url);
            Documentos.Agregar(documento);
            return documento;
        }
    }

    private static CaeManager.Domain.Documentos.TipoDocumento CrearTipoDocumento(
        PerfilDocumentoOficial perfil = PerfilDocumentoOficial.Ninguno)
    {
        var tipo = new CaeManager.Domain.Documentos.TipoDocumento(
            "Certificado", 12, aplicaVencimientoAutomatico: true, 1, AmbitoAplicacion.Trabajador,
            CaeManager.Domain.Documentos.RequisitoDocumental.Si,
            CaeManager.Domain.Documentos.NaturalezaJuridica.PracticaSector);
        tipo.EstablecerPerfilDocumentoOficial(perfil);
        return tipo;
    }

    [Fact]
    public async Task Falla_cuando_el_documento_no_existe()
    {
        var contexto = new Contexto();
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(Guid.NewGuid(), TrazoPngBase64, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
    }

    [Fact]
    public async Task Falla_cuando_el_documento_no_tiene_archivo()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        contexto.TiposDocumento.ListaTiposDocumento.Add(tipo);
        var documento = Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        contexto.Documentos.Agregar(documento);
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.SinArchivo");
    }

    [Fact]
    public async Task Falla_cuando_el_tipo_de_documento_tiene_perfil_oficial()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento(PerfilDocumentoOficial.CorrienteTgss);
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.FirmaEnCampoBloqueadaPorPerfilOficial");
        contexto.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Falla_cuando_el_archivo_ya_tiene_una_firma_digital_valida()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        contexto.FirmasDigitales.Agregar(new FirmaDigitalDocumento(
            documento.Id, 0, EstadoFirmaPdf.Valida, cadenaConfiable: true, ComprobacionRevocacion.ComprobadaEnLinea,
            "Emisor de prueba", "1234", esSelloDeOrgano: true, null, null, DateTime.UtcNow, true, true, null));
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.FirmaEnCampoBloqueadaPorFirmaExistente");
    }

    /// <summary>El archivo vigente sigue siendo el mismo, y ni se estampa, ni se guarda, ni se avisa de un cambio.</summary>
    private static async Task DebeQuedarIntactoAsync(Contexto contexto, Documento documento, string urlAnterior)
    {
        documento.ArchivoUrl.Should().Be(urlAnterior);
        contexto.Almacenamiento.ArchivosGuardados.Should().Be(1);
        await using var conservado = await contexto.Almacenamiento.AbrirAsync(urlAnterior);
        using var lector = new StreamReader(conservado);
        (await lector.ReadToEndAsync()).Should().Be("contenido-original");
        contexto.Estampador.UltimoFirmaPng.Should().BeNull();
        contexto.UnitOfWork.VecesGuardado.Should().Be(0);
        contexto.Publisher.Publicados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "Documento.FirmaEnCampoBloqueadaPorFirmaDigital")]
    [InlineData(false, "Documento.FirmaEnCampoSinComprobarFirmaDigital")]
    public async Task Un_archivo_con_firma_digital_o_que_no_se_puede_comprobar_no_se_firma_y_queda_intacto(bool firmado, string codigo)
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var urlAnterior = documento.ArchivoUrl!;
        contexto.Inspector.Respuesta = () => firmado
            ? Result.Exito(new InfoPdfParaUnir(1, EstaFirmado: true))
            : Result.Fallo<InfoPdfParaUnir>(Error.Crear(ErroresUnirPdf.ConContrasena, "con contraseña"));

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        await DebeQuedarIntactoAsync(contexto, documento, urlAnterior);
        contexto.Presupuesto.Reservado.Should().Be(0);
    }

    [Theory]
    [InlineData(ErroresUnirPdf.ConContrasena, "contraseña")]
    [InlineData(ErroresUnirPdf.DemasiadasPaginas, "2000 páginas")]
    [InlineData(ErroresUnirPdf.DemasiadoGrande, "50 MB")]
    [InlineData(ErroresUnirPdf.DemasiadoComplejo, "demasiado complejo")]
    [InlineData(ErroresUnirPdf.TiempoAgotado, "Inténtalo de nuevo más tarde")]
    [InlineData(ErroresUnirPdf.FaltanPaginas, "le faltan páginas")]
    [InlineData(ErroresUnirPdf.Ilegible, "No hemos podido leer")]
    public async Task Si_no_se_puede_comprobar_la_firma_digital_se_dice_por_que(string motivo, string texto)
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var urlAnterior = documento.ArchivoUrl!;
        contexto.Inspector.Respuesta = () => Result.Fallo<InfoPdfParaUnir>(Error.Crear(motivo, "interno"));

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.FirmaEnCampoSinComprobarFirmaDigital");
        resultado.Error.Mensaje.Should().Contain(texto).And.NotContain("interno");
        await DebeQuedarIntactoAsync(contexto, documento, urlAnterior);
    }

    [Fact]
    public async Task La_inspeccion_y_el_estampado_reservan_memoria_y_la_devuelven()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contexto.Inspector.Inspecciones.Should().Be(1);
        contexto.Inspector.ReservadoAlInspeccionar.Should().BePositive();
        contexto.Presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Si_no_consta_que_terminara_la_inspeccion_no_se_firma_y_su_memoria_sigue_reservada()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var urlAnterior = documento.ArchivoUrl!;
        contexto.Inspector.Respuesta = () => throw new EntradaPdfRetenidaException();

        var firmar = () => contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        await firmar.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        contexto.Presupuesto.Reservado.Should().Be(contexto.Inspector.ReservadoAlInspeccionar).And.BePositive();
        await DebeQuedarIntactoAsync(contexto, documento, urlAnterior);
    }

    [Fact]
    public async Task Si_no_se_puede_estampar_se_dice_y_el_Documento_queda_intacto()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var urlAnterior = documento.ArchivoUrl!;
        contexto.Estampador.Responder = () => Result.Fallo<byte[]>(Error.Crear("X", "interno"));

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.FirmaEnCampoSinEstampar");
        resultado.Error.Mensaje.Should().NotContain("interno");
        contexto.Presupuesto.Reservado.Should().Be(0);
        await DebeQuedarIntactoAsync(contexto, documento, urlAnterior);
    }

    [Fact]
    public async Task Si_estampar_pasa_de_tiempo_se_pide_reintentar_y_no_se_culpa_al_archivo()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var urlAnterior = documento.ArchivoUrl!;
        contexto.Estampador.Responder = () => Result.Fallo<byte[]>(Error.Crear(ErroresPlantillaPdf.TiempoAgotado, "interno"));

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.FirmaEnCampoSinEstampar");
        resultado.Error.Mensaje.Should().Contain("Inténtalo de nuevo").And.NotContain("no se pueden abrir");
        await DebeQuedarIntactoAsync(contexto, documento, urlAnterior);
    }

    [Fact]
    public async Task Si_no_consta_que_terminara_el_estampado_no_se_firma_y_su_memoria_sigue_reservada()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var urlAnterior = documento.ArchivoUrl!;
        contexto.Estampador.Responder = () => throw new EntradaPdfRetenidaException();

        var firmar = () => contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        await firmar.Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();
        contexto.Presupuesto.Reservado.Should().BePositive();
        await DebeQuedarIntactoAsync(contexto, documento, urlAnterior);
    }

    [Fact]
    public async Task Un_Documento_fuera_del_alcance_ni_se_lee_ni_se_inspecciona()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        contexto.Almacenamiento.ExcepcionAlAbrir = new InvalidOperationException("no debe abrirse");

        var resultado = await contexto.CrearHandler(alcanceDatos: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [])).Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        contexto.Inspector.Inspecciones.Should().Be(0);
    }

    [Fact]
    public async Task Falla_con_un_trazo_que_no_es_base64_valido()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, "no-es-base64!!", null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("FirmaEnCampo.TrazoInvalido");
    }

    [Fact]
    public async Task La_firma_rechazada_por_validacion_conserva_solo_el_archivo_original()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var anterior = documento.ArchivoUrl!;
        contexto.UnitOfWork.ExcepcionAlGuardar = new DocumentoValidadoException(new InvalidOperationException());

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, "Madrid"), default);

        resultado.Error.Codigo.Should().Be("Documento.EnUso");
        contexto.Publisher.Publicados.Should().BeEmpty();
        contexto.Almacenamiento.ArchivosGuardados.Should().Be(1);
        await using var conservado = await contexto.Almacenamiento.AbrirAsync(anterior);
        conservado.Length.Should().BePositive();
    }

    private static AcreditacionDocumentoPlataforma Acreditar(Contexto contexto, Guid documentoId, EstadoAcreditacion estado)
    {
        var acreditacion = new AcreditacionDocumentoPlataforma(documentoId, Guid.NewGuid());
        switch (estado)
        {
            case EstadoAcreditacion.Subida: acreditacion.MarcarSubida(); break;
            case EstadoAcreditacion.Aceptada: acreditacion.MarcarAceptada(VigenciaEnPlataforma.VenceEl(new DateOnly(2027, 1, 1))); break;
            case EstadoAcreditacion.Rechazada: acreditacion.Rechazar(CausaRechazoAcreditacion.Ilegible, "Borroso.", DateTime.UtcNow); break;
            case EstadoAcreditacion.NoRequerida: acreditacion.MarcarNoRequerida(); break;
        }
        acreditacion.Estado.Should().Be(estado, "precondición");
        contexto.Acreditaciones.Agregar(acreditacion);
        return acreditacion;
    }

    [Theory]
    [InlineData(EstadoAcreditacion.PendienteDeSubir)]
    [InlineData(EstadoAcreditacion.Subida)]
    [InlineData(EstadoAcreditacion.Aceptada)]
    [InlineData(EstadoAcreditacion.Rechazada)]
    public async Task Firmar_un_documento_ya_llevado_a_una_plataforma_lo_devuelve_a_pendiente_de_subir(EstadoAcreditacion estado)
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var acreditacion = Acreditar(contexto, documento.Id, estado);
        var versionAbierta = acreditacion.Version;
        var deOtroDocumento = Acreditar(contexto, Guid.NewGuid(), EstadoAcreditacion.Subida);
        EstadoAcreditacion? alGuardar = null;
        contexto.UnitOfWork.AlGuardar = () => alGuardar = acreditacion.Estado;

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, "Madrid"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        alGuardar.Should().Be(EstadoAcreditacion.PendienteDeSubir, "el archivo y las acreditaciones se confirman juntos");
        acreditacion.Vigencia.EstaSinConfirmar.Should().BeTrue("la vigencia anotada era la del archivo anterior");
        acreditacion.Version.Should().NotBe(versionAbierta, "quien la tenía abierta antes de la firma recibe un conflicto");
        acreditacion.HistorialRechazos.Should().HaveCount(estado == EstadoAcreditacion.Rechazada ? 1 : 0);
        deOtroDocumento.Estado.Should().Be(EstadoAcreditacion.Subida);
        contexto.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Firmar_no_reabre_la_acreditacion_que_la_plataforma_no_pide()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var acreditacion = Acreditar(contexto, documento.Id, EstadoAcreditacion.NoRequerida);

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        acreditacion.Estado.Should().Be(EstadoAcreditacion.NoRequerida);
        contexto.Acreditaciones.SoloComparadas.Should().Equal([acreditacion], "si otra persona la cambia mientras se firma, el guardado falla");
    }

    [Fact]
    public async Task Firmar_decide_con_el_estado_que_hay_en_la_base_y_no_con_la_copia_abierta()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var acreditacion = Acreditar(contexto, documento.Id, EstadoAcreditacion.NoRequerida);
        contexto.Acreditaciones.CambioEnLaBase = a => a.MarcarSubida();

        (await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None)).EsExitoso.Should().BeTrue();

        acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_guardado_falla_pero_la_firma_puede_estar_guardada_su_PDF_se_conserva(bool consta)
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        contexto.UnitOfWork.ExcepcionAlGuardar = new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException();
        contexto.FirmasEnCampo.ExisteEnLaBase = () => consta ? true : throw new TimeoutException();

        var firmar = () => contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        await firmar.Should().ThrowAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>();
        contexto.Almacenamiento.ArchivosGuardados.Should().Be(2);
    }

    [Fact]
    public async Task Una_firma_que_no_se_hace_no_toca_las_acreditaciones()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var acreditacion = Acreditar(contexto, documento.Id, EstadoAcreditacion.Aceptada);
        contexto.Inspector.Respuesta = () => Result.Exito(new InfoPdfParaUnir(1, EstaFirmado: true));

        var resultado = await contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        acreditacion.Estado.Should().Be(EstadoAcreditacion.Aceptada);
    }

    [Fact]
    public async Task Si_otra_persona_cambia_el_documento_mientras_se_firma_se_borra_el_PDF_recien_firmado_y_sale_el_conflicto()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var anterior = documento.ArchivoUrl!;
        contexto.UnitOfWork.ExcepcionAlGuardar = new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException();

        var firmar = () => contexto.CrearHandler().Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        await firmar.Should().ThrowAsync<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>();
        contexto.Publisher.Publicados.Should().BeEmpty();
        contexto.Almacenamiento.ArchivosGuardados.Should().Be(1);
        await using var conservado = await contexto.Almacenamiento.AbrirAsync(anterior);
        conservado.Length.Should().BePositive();
    }

    [Fact]
    public async Task Caso_feliz_reemplaza_el_archivo_registra_la_firma_y_publica_el_evento()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var urlAnterior = documento.ArchivoUrl!;
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, "Madrid"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        documento.ArchivoUrl.Should().NotBe(urlAnterior);
        contexto.FirmasEnCampo.Firmas.Should().ContainSingle();
        var firma = contexto.FirmasEnCampo.Firmas[0];
        firma.DocumentoId.Should().Be(documento.Id);
        firma.FirmanteUsuarioId.Should().Be(UsuarioActualId);
        firma.Ubicacion.Should().Be("Madrid");
        firma.HashSha256Pdf.Should().HaveLength(64);
        contexto.UnitOfWork.VecesGuardado.Should().Be(1);
        contexto.Publisher.Publicados.OfType<CaeManager.Application.Documentos.Eventos.DocumentacionCambiadaEvent>()
            .Should().ContainSingle(evento => evento.DocumentoId == documento.Id);
    }

    [Fact]
    public async Task El_aviso_del_archivo_anterior_que_no_se_pudo_borrar_identifica_el_documento_sin_revelar_la_clave()
    {
        var contexto = new Contexto();
        var documento = await contexto.CrearDocumentoConArchivoAsync(CrearTipoDocumento());
        var claveAnterior = documento.ArchivoUrl!;
        contexto.Almacenamiento.ExcepcionAlEliminar = new IOException($"Acceso denegado a {claveAnterior}");
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, "Madrid"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("la firma ya está confirmada: no se aborta por no poder limpiar el archivo anterior");
        var aviso = contexto.Registro.Entradas.Should().ContainSingle().Subject;
        aviso.Nivel.Should().Be(LogLevel.Error);
        aviso.Texto.Should().Contain(documento.Id.ToString()).And.Contain(nameof(IOException))
            .And.NotContain(claveAnterior).And.NotContain("Acceso denegado");
    }

    [Fact]
    public async Task Falla_cuando_no_se_puede_identificar_al_usuario_actual()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var handler = contexto.CrearHandler(sinUsuario: true);

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("FirmaEnCampo.SinUsuario");
    }

    [Fact]
    public async Task Falla_cuando_UsarFirmaGuardada_y_el_usuario_no_tiene_firma_guardada()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, null, null, UsarFirmaGuardada: true), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("FirmaEnCampo.SinFirmaGuardada");
    }

    [Fact]
    public async Task UsarFirmaGuardada_estampa_con_la_imagen_guardada_en_vez_del_trazo()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var urlFirmaGuardada = await contexto.Almacenamiento.GuardarAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("imagen-firma-guardada")), "firma.png");
        contexto.FirmaGuardada.Agregar(new FirmaGuardadaUsuario(UsuarioActualId, urlFirmaGuardada, DateTime.UtcNow));
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, null, null, UsarFirmaGuardada: true), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        Encoding.UTF8.GetString(contexto.Estampador.UltimoFirmaPng!).Should().Be("imagen-firma-guardada");
    }

    [Fact]
    public async Task SelloEmpresaId_informado_pasa_el_sello_al_estampador()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var empresaId = Guid.NewGuid();
        var urlSello = await contexto.Almacenamiento.GuardarAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("imagen-sello")), "sello.png");
        contexto.SelloEmpresa.Agregar(new SelloEmpresa(empresaId, urlSello, DateTime.UtcNow));
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null, SelloEmpresaId: empresaId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        Encoding.UTF8.GetString(contexto.Estampador.UltimoSelloPng!).Should().Be("imagen-sello");
    }

    [Fact]
    public async Task SelloEmpresaId_informado_sin_sello_guardado_firma_igualmente_sin_sello()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null, SelloEmpresaId: Guid.NewGuid()), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contexto.Estampador.UltimoSelloPng.Should().BeNull();
    }

    /// <summary>
    /// Cierre de IDOR (auditoría de seguridad del módulo, 2026-08-30): antes
    /// de este fix, SelloEmpresaId no se comprobaba contra la cartera del
    /// usuario — un operador podía estampar el sello de cualquier Empresa
    /// del tenant sobre un documento visible.
    /// </summary>
    [Fact]
    public async Task SelloEmpresaId_fuera_de_la_cartera_del_usuario_falla_explicitamente()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var empresaId = Guid.NewGuid();
        var urlSello = await contexto.Almacenamiento.GuardarAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("imagen-sello")), "sello.png");
        contexto.SelloEmpresa.Agregar(new SelloEmpresa(empresaId, urlSello, DateTime.UtcNow));
        var handler = contexto.CrearHandler(alcanceDatos: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: []));

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null, SelloEmpresaId: empresaId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("FirmaEnCampo.SelloNoAutorizado");
        contexto.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task GuardarComoFirmaHabitual_envia_el_command_de_guardar_firma_guardada()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, TrazoPngBase64, null, GuardarComoFirmaHabitual: true), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contexto.Mediator.Enviados.OfType<GuardarFirmaGuardadaUsuarioCommand>().Should().ContainSingle(
            c => c.EsImagenDibujada);
    }

    [Fact]
    public async Task GuardarComoFirmaHabitual_no_reenvia_nada_cuando_se_reutiliza_la_firma_guardada()
    {
        var contexto = new Contexto();
        var tipo = CrearTipoDocumento();
        var documento = await contexto.CrearDocumentoConArchivoAsync(tipo);
        var urlFirmaGuardada = await contexto.Almacenamiento.GuardarAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("imagen-firma-guardada")), "firma.png");
        contexto.FirmaGuardada.Agregar(new FirmaGuardadaUsuario(UsuarioActualId, urlFirmaGuardada, DateTime.UtcNow));
        var handler = contexto.CrearHandler();

        var resultado = await handler.Handle(
            new FirmarDocumentoEnCampoCommand(documento.Id, null, null, UsarFirmaGuardada: true, GuardarComoFirmaHabitual: true),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contexto.Mediator.Enviados.OfType<GuardarFirmaGuardadaUsuarioCommand>().Should().BeEmpty();
    }
}
