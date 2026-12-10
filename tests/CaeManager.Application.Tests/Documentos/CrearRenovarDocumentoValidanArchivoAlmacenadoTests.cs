using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// OWASP ASVS 4.0.3 V12.1/V12.2: «hasta que haya antivirus, todo fichero que entre como Documento se valida por firma».
/// Crear y Renovar reciben una clave de archivo ya almacenado y no pueden fiarse de quien la mandó: comprueban la firma
/// del contenido referenciado con el mismo validador que la subida directa. Cada rechazo lleva su control positivo (el
/// mismo escenario con un PDF real pasa) para que el rojo no se deba a otra cosa. Contextos falsos, sin Postgres.
/// </summary>
public class CrearRenovarDocumentoValidanArchivoAlmacenadoTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    internal static readonly byte[] PdfValido = "%PDF-1.4\n%%EOF"u8.ToArray();
    private static readonly byte[] Ejecutable = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];

    [Fact]
    public async Task Crear_con_un_archivo_cuyo_contenido_es_un_PDF_real_se_acepta()
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("control: un PDF con firma %PDF- pasa");
        documentos.Documentos.Should().ContainSingle().Which.ArchivoUrl.Should().Be(clave);
    }

    [Theory]
    [InlineData("documento.pdf")] // ejecutable disfrazado de PDF
    [InlineData("documento.png")] // ejecutable disfrazado de imagen
    [InlineData("documento.docx")] // ejecutable disfrazado de Word
    public async Task Crear_con_una_firma_falsa_se_rechaza_con_el_error_localizado_y_no_deja_Documento(string nombre)
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(Ejecutable), nombre);

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        resultado.Error.Mensaje.Should().Be(ValidadorFirmaArchivo.MensajeDocumentoNoValido);
        documentos.Documentos.Should().BeEmpty("un archivo cuyo contenido no es lo que dice su extensión no entra como Documento");
    }

    [Theory]
    [InlineData("programa.exe")]
    [InlineData("paquete.zip")]
    [InlineData("pagina.html")]
    public async Task Crear_con_una_extension_que_no_es_de_documento_se_rechaza_aunque_la_firma_sea_valida(string nombre)
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), nombre);

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_con_una_clave_que_no_existe_en_el_almacenamiento_se_rechaza_sin_lanzar()
    {
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear();

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, "falso-99-inexistente.pdf"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Renovar_con_un_archivo_nuevo_cuyo_contenido_es_un_PDF_real_se_acepta_y_sustituye_al_vigente()
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("control: un PDF con firma %PDF- pasa");
        documentos.Documentos.Should().HaveCount(2, "el vigente pasa al historial y nace el nuevo");
    }

    [Fact]
    public async Task Renovar_con_una_firma_falsa_se_rechaza_con_el_error_localizado_y_no_toca_el_Documento()
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var versionAntes = documento.Version;
        var clave = await almacen.GuardarAsync(new MemoryStream(Ejecutable), "documento.pdf");

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        resultado.Error.Mensaje.Should().Be(ValidadorFirmaArchivo.MensajeDocumentoNoValido);
        documentos.Documentos.Should().ContainSingle("no nace ningún Documento nuevo");
        documento.Version.Should().Be(versionAntes, "el vigente no se toca");
    }

    [Fact]
    public async Task Renovar_con_una_clave_inexistente_se_rechaza_sin_lanzar()
    {
        var (handler, documentos, _, documento) = PrepararRenovar();

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, "falso-99-inexistente.pdf"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        documentos.Documentos.Should().ContainSingle();
    }

    [Fact]
    public async Task Renovar_sin_archivo_nuevo_corrige_fechas_sin_leer_el_almacenamiento()
    {
        var (handler, _, _, documento) = PrepararRenovar();

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("sin archivo nuevo no hay contenido que validar");
        resultado.Valor.Should().Be(documento.Id, "corregir fechas no cambia el Id");
    }

    // U+00A0, U+2007, U+202F y U+3000 son espacios para string.IsNullOrWhiteSpace de .NET pero no para el btrim de
    // Npgsql (solo ASCII): una clave así no puede guardarse como Documento «con archivo».
    [Theory]
    [InlineData(" ")]
    [InlineData(" ")]
    [InlineData(" ")]
    [InlineData("　")]
    [InlineData("   　\t ")]
    [InlineData("   ")]
    public async Task Crear_con_una_clave_de_solo_espacios_deja_el_Documento_sin_archivo_y_no_lo_verifica(string claveSoloEspacios)
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, claveSoloEspacios), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("sin archivo no hay contenido que verificar: el Documento nace sin archivo");
        documentos.Documentos.Should().ContainSingle().Which.ArchivoUrl.Should().BeNull(
            "una clave de solo espacios no se guarda como archivo, tampoco los Unicode que btrim no recorta");
        almacen.ArchivosGuardados.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_una_clave_normal_y_otra_de_solo_espacios_distingue_cual_es_archivo()
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var conArchivo = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);
        var sinArchivo = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, "   "), CancellationToken.None);

        conArchivo.EsExitoso.Should().BeTrue();
        sinArchivo.EsExitoso.Should().BeTrue();
        documentos.Documentos.Should().HaveCount(2);
        documentos.Documentos.Single(d => d.Id == conArchivo.Valor).ArchivoUrl.Should().Be(clave);
        documentos.Documentos.Single(d => d.Id == sinArchivo.Valor).ArchivoUrl.Should().BeNull();
    }

    [Fact]
    public async Task Renovar_con_una_clave_de_solo_espacios_no_cuenta_como_archivo_nuevo_y_conserva_el_archivo_vigente()
    {
        var (handler, documentos, _, documento) = PrepararRenovar();
        var archivoAntes = documento.ArchivoUrl;

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, " 　"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("sin archivo nuevo se corrigen las fechas del vigente");
        documentos.Documentos.Should().ContainSingle("no nace ninguna versión nueva");
        documento.ArchivoUrl.Should().Be(archivoAntes, "una clave de solo espacios no pisa el archivo vigente");
    }

    [Fact]
    public async Task Crear_no_lee_el_archivo_de_quien_no_ve_al_propietario()
    {
        var mundo = new MundoAcreditaciones();
        var trabajador = mundo.Trabajador();
        var tipo = mundo.Tipo(RequisitoDocumental.No);
        var almacen = new AlmacenQueCuentaAperturas();
        var handler = new CrearDocumentoCommandHandler(
            new DocumentoRepositorioFalso(), mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, new VehiculosVacios(),
            new ProyectosQueryContextFalso(), new EmpresasQueryContextFalso(), new UnitOfWorkFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), mundo.Servicio(),
            new PublisherFalso(), new AlcanceDatosServiceFalso(trabajadorIdsVisibles: []), new VerificadorArchivoAlmacenado(almacen), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(),
            mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso());

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, "tenant/ajeno.pdf"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.PropietarioNoEncontrado", "fuera de la cartera se responde como si no existiera");
        almacen.Aperturas.Should().Be(0, "no se lee ningún archivo antes de comprobar el alcance de cartera");
    }

    [Fact]
    public async Task Renovar_no_lee_el_archivo_de_quien_no_ve_al_Documento()
    {
        var mundo = new MundoAcreditaciones();
        var tipo = mundo.Tipo(RequisitoDocumental.No, AmbitoAplicacion.Empresa, "Certificado");
        var documento = mundo.DocumentoDeEmpresa(tipo);
        var documentos = new DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var almacen = new AlmacenQueCuentaAperturas();
        var handler = new RenovarDocumentoCommandHandler(
            documentos, mundo.TiposDocumentoContexto, new AlcanceDatosServiceFalso(empresaIdsParaGestion: []),
            new ProyectosQueryContextFalso(), new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(),
            mundo.Acreditaciones, mundo.Servicio(), new SerializacionAltasAcreditacionEmpresaFalsa(), new PublisherFalso(), new UnitOfWorkFalso(),
            new VerificadorArchivoAlmacenado(almacen), mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso());

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, "tenant/ajeno.pdf"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        almacen.Aperturas.Should().Be(0, "no se lee ningún archivo antes de comprobar el alcance de cartera");
    }

    [Fact]
    public async Task Crear_con_un_Id_reservado_hace_nacer_el_Documento_con_ese_Id()
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");
        var reservado = IdentificadorEntidad.Nuevo();

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave) with { DocumentoIdReservado = reservado }, CancellationToken.None);

        resultado.Valor.Should().Be(reservado);
        documentos.Documentos.Should().ContainSingle().Which.Id.Should().Be(reservado);
    }

    [Fact]
    public async Task Renovar_con_un_Id_reservado_lo_da_al_que_nace_y_no_toca_el_del_anterior()
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var idAnterior = documento.Id;
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");
        var reservado = IdentificadorEntidad.Nuevo();

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave) with { DocumentoIdReservado = reservado }, CancellationToken.None);

        resultado.Valor.Should().Be(reservado);
        documento.Id.Should().Be(idAnterior);
        documentos.Documentos.Select(d => d.Id).Should().BeEquivalentTo([idAnterior, reservado]);
    }

    [Fact]
    public async Task Renovar_sin_archivo_nuevo_no_aplica_el_Id_reservado_al_Documento_existente()
    {
        var (handler, _, _, documento) = PrepararRenovar();
        var idOriginal = documento.Id;

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, null) with { DocumentoIdReservado = IdentificadorEntidad.Nuevo() }, CancellationToken.None);

        resultado.Valor.Should().Be(idOriginal);
        documento.Id.Should().Be(idOriginal);
    }

    internal static CrearDocumentoCommand NuevoCrear(Guid trabajadorId, Guid tipoId, string clave) =>
        new(trabajadorId, null, null, null, null, tipoId, Hoy, null, clave, null);

    internal static RenovarDocumentoCommand NuevoRenovar(Guid documentoId, string? clave) =>
        new(documentoId, Hoy, null, clave, null, NoCaduca: true);

    internal static (CrearDocumentoCommandHandler Handler, DocumentoRepositorioFalso Documentos, FileStorageServiceFalso Almacen,
        Domain.Trabajadores.Trabajador Trabajador, TipoDocumento Tipo) PrepararCrear(ActorAuditoria? actor = null)
    {
        var mundo = new MundoAcreditaciones();
        var trabajador = mundo.Trabajador();
        var tipo = mundo.Tipo(RequisitoDocumental.No);
        var documentos = new DocumentoRepositorioFalso();
        var almacen = new FileStorageServiceFalso();
        var handler = new CrearDocumentoCommandHandler(
            documentos, mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, new VehiculosVacios(),
            new ProyectosQueryContextFalso(), new EmpresasQueryContextFalso(), new UnitOfWorkFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), mundo.Servicio(),
            new PublisherFalso(), new AlcanceDatosServiceFalso(), new VerificadorArchivoAlmacenado(almacen), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(),
            mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(actor));
        return (handler, documentos, almacen, trabajador, tipo);
    }

    internal static (RenovarDocumentoCommandHandler Handler, DocumentoRepositorioFalso Documentos, FileStorageServiceFalso Almacen,
        Documento Documento) PrepararRenovar(ActorAuditoria? actor = null)
    {
        var mundo = new MundoAcreditaciones();
        var tipo = mundo.Tipo(RequisitoDocumental.No, AmbitoAplicacion.Empresa, "Certificado");
        var documento = mundo.DocumentoDeEmpresa(tipo);
        var documentos = new DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var almacen = new FileStorageServiceFalso();
        var handler = new RenovarDocumentoCommandHandler(
            documentos, mundo.TiposDocumentoContexto, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), mundo.Acreditaciones,
            mundo.Servicio(), new SerializacionAltasAcreditacionEmpresaFalsa(), new PublisherFalso(), new UnitOfWorkFalso(),
            new VerificadorArchivoAlmacenado(almacen), mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(actor));
        return (handler, documentos, almacen, documento);
    }

    private sealed class AlmacenQueCuentaAperturas : IFileStorageService
    {
        public int Aperturas { get; private set; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Aperturas++;
            return Task.FromResult<Stream>(new MemoryStream("%PDF-1.4"u8.ToArray()));
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class VehiculosVacios : IVehiculosQueryContext
    {
        public IQueryable<Vehiculo> Vehiculos => new Integraciones.TestAsyncQueryable<Vehiculo>(Array.Empty<Vehiculo>().AsQueryable());
    }
}
