using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Documentos.Commands.FirmarDocumentoEnCampo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.DocumentosIa;
using CaeManager.Web.Documentos;
using CaeManager.Web.Reportes;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Fonts;
using Xunit;

namespace CaeManager.IntegrationTests.Firmas;

/// <summary>
/// Firmar en campo y unir una subida con un PDF firmado de verdad (certificado autofirmado que se crea en el test), con la
/// base de datos, el proceso aparte de los PDF y el verificador de firmas reales.
/// </summary>
public sealed class FirmaEnCampoSobrePdfFirmadoTests : IAsyncLifetime
{
    private const string TrazoPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly AlmacenEnMemoria _almacen = new();
    private Func<Task>? _trasPreparar;
    private readonly LimitadorProcesosAislados _turnos = new(1);
    private readonly LanzadorProcesoAislado _lanzador = new(NullLogger<LanzadorProcesoAislado>.Instance);

    // Aquí el ensamblado de entrada es el de pruebas. El modo de proceso aparte vive en la web.
    private readonly OpcionesProcesoHerramientasPdf _opciones = new() { RutaEnsamblado = typeof(ConversorArchivosPdf).Assembly.Location };

    static FirmaEnCampoSobrePdfFirmadoTests()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
    }

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadenaConexion);

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Un_PDF_con_firma_digital_no_se_firma_en_campo_y_su_firma_sigue_validando()
    {
        using var certificado = VerificadorFirmaPdfServiceTests.CrearCertificadoAutofirmado("CN=Firmante de prueba");
        var firmado = VerificadorFirmaPdfServiceTests.CrearPdfFirmado(certificado);
        var documentoId = await CrearDocumentoAsync(firmado);
        var url = await ArchivoVigenteAsync(documentoId);

        var resultado = await FirmarEnCampoAsync(documentoId);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.FirmaEnCampoBloqueadaPorFirmaDigital");
        (await ArchivoVigenteAsync(documentoId)).Should().Be(url);
        _almacen.Archivos.Should().ContainSingle().Which.Value.Should().Equal(firmado);
        var verificacion = await VerificadorFirmaPdfServiceTests.CrearServicio([certificado]).VerificarAsync(_almacen.Archivos[url]);
        var firma = verificacion.Valor.Firmas.Should().ContainSingle().Subject;
        firma.Estado.Should().Be(EstadoFirmaPdf.Valida);
        firma.CubreDocumentoCompleto.Should().BeTrue();
        await using var contexto = CrearContexto();
        (await contexto.FirmasEnCampoDocumento.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Un_PDF_sin_firma_digital_se_firma_en_campo_y_se_puede_volver_a_firmar()
    {
        var documentoId = await CrearDocumentoAsync(VerificadorFirmaPdfServiceTests.CrearPdfSinFirmar());
        var original = await ArchivoVigenteAsync(documentoId);

        (await FirmarEnCampoAsync(documentoId)).EsExitoso.Should().BeTrue();
        var primera = await ArchivoVigenteAsync(documentoId);
        primera.Should().NotBe(original);

        (await FirmarEnCampoAsync(documentoId)).EsExitoso.Should().BeTrue("la firma en campo es un dibujo, no una firma digital");
        (await ArchivoVigenteAsync(documentoId)).Should().NotBe(primera);
        await using var contexto = CrearContexto();
        (await contexto.FirmasEnCampoDocumento.CountAsync(f => f.DocumentoId == documentoId)).Should().Be(2);
    }

    [Fact]
    public async Task Al_firmar_se_conserva_el_archivo_anterior_y_otro_Documento_que_lo_use_lo_sigue_abriendo()
    {
        var documentoId = await CrearDocumentoAsync(VerificadorFirmaPdfServiceTests.CrearPdfSinFirmar());
        var original = await ArchivoVigenteAsync(documentoId);
        var contenido = _almacen.Archivos[original];
        await using (var contexto = CrearContexto())
        {
            var firmado = await contexto.Documentos.SingleAsync(d => d.Id == documentoId);
            var tipo = new TipoDocumento("Otra acta de prueba", 12, true, 2, AmbitoAplicacion.Empresa);
            contexto.TiposDocumento.Add(tipo);
            contexto.Documentos.Add(Documento.DeEmpresa(
                firmado.EmpresaId!.Value, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, original));
            await contexto.SaveChangesAsync();
        }

        (await FirmarEnCampoAsync(documentoId)).EsExitoso.Should().BeTrue();

        (await ArchivoVigenteAsync(documentoId)).Should().NotBe(original);
        _almacen.Archivos.Should().ContainKey(original).WhoseValue.Should().Equal(contenido);
    }

    [Fact]
    public async Task Al_firmar_la_Auditoria_cita_el_archivo_original_y_ese_archivo_se_puede_abrir()
    {
        var pdf = VerificadorFirmaPdfServiceTests.CrearPdfSinFirmar();
        var documentoId = await CrearDocumentoAsync(pdf);
        var original = await ArchivoVigenteAsync(documentoId);

        await using (var auditado = CrearContexto(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(Guid.NewGuid())))))
            (await FirmarEnCampoAsync(documentoId, auditado)).EsExitoso.Should().BeTrue();

        await using var contexto = CrearContexto();
        var registro = await contexto.RegistrosAuditoria.SingleAsync(r => r.EntidadTipo == nameof(Documento) && r.EntidadId == documentoId);
        using var antes = System.Text.Json.JsonDocument.Parse(registro.DatosAntes!);
        var citado = antes.RootElement.GetProperty(nameof(Documento.ArchivoUrl)).GetString();
        citado.Should().Be(original);
        _almacen.Archivos.Should().ContainKey(citado!).WhoseValue.Should().Equal(pdf);
    }

    [Fact]
    public async Task Firmar_devuelve_a_pendiente_lo_que_otra_persona_marco_como_subido_despues_de_abrirlo()
    {
        var documentoId = await CrearDocumentoAsync(VerificadorFirmaPdfServiceTests.CrearPdfSinFirmar());
        await AcreditarComoNoRequeridaAsync(documentoId);
        await using var abierto = CrearContexto();
        (await abierto.AcreditacionesDocumentoPlataforma.SingleAsync()).Estado.Should().Be(EstadoAcreditacion.NoRequerida);
        await MarcarSubidaAsync();

        (await FirmarEnCampoAsync(documentoId, abierto)).EsExitoso.Should().BeTrue();

        await using var final = CrearContexto();
        (await final.AcreditacionesDocumentoPlataforma.SingleAsync()).Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
    }

    [Fact]
    public async Task Si_otra_persona_marca_como_subido_lo_que_no_se_pedia_mientras_se_firma_la_firma_no_se_guarda()
    {
        var documentoId = await CrearDocumentoAsync(VerificadorFirmaPdfServiceTests.CrearPdfSinFirmar());
        var original = await ArchivoVigenteAsync(documentoId);
        await AcreditarComoNoRequeridaAsync(documentoId);
        _trasPreparar = MarcarSubidaAsync;

        var firmar = () => FirmarEnCampoAsync(documentoId);

        await firmar.Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await ArchivoVigenteAsync(documentoId)).Should().Be(original);
        _almacen.Archivos.Keys.Should().Equal(original);
        await using var final = CrearContexto();
        (await final.AcreditacionesDocumentoPlataforma.SingleAsync()).Estado.Should().Be(EstadoAcreditacion.Subida);
        (await final.FirmasEnCampoDocumento.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Firmar_renueva_la_version_y_conserva_el_estado_de_la_acreditacion_que_la_plataforma_no_pide()
    {
        var documentoId = await CrearDocumentoAsync(VerificadorFirmaPdfServiceTests.CrearPdfSinFirmar());
        var version = await AcreditarComoNoRequeridaAsync(documentoId);

        (await FirmarEnCampoAsync(documentoId)).EsExitoso.Should().BeTrue();

        await using var final = CrearContexto();
        var acreditacion = await final.AcreditacionesDocumentoPlataforma.SingleAsync();
        acreditacion.Estado.Should().Be(EstadoAcreditacion.NoRequerida);
        acreditacion.Version.Should().NotBeEmpty().And.NotBe(version,
            "una anotación preparada con el archivo sin firmar debe quedar obsoleta");
    }

    private async Task<Guid> AcreditarComoNoRequeridaAsync(Guid documentoId)
    {
        await using var contexto = CrearContexto();
        var cliente = Empresa.CrearComoCliente("Cliente de prueba S.L.", "B10380186", false, null, null);
        contexto.Empresas.Add(cliente);
        await contexto.SaveChangesAsync();
        var centro = new Centro(cliente.Id, (await contexto.Documentos.SingleAsync(d => d.Id == documentoId)).EmpresaId!.Value, "Centro de prueba");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var proveedor = await contexto.ProveedoresPlataformaCae.FirstAsync();
        var canal = CanalGestionDocumental.DePlataforma(centro.Id, "Gestión general", proveedor.Id, null, null, null);
        contexto.CanalesGestionDocumental.Add(canal);
        await contexto.SaveChangesAsync();
        var acreditacion = new AcreditacionDocumentoPlataforma(documentoId, canal.Id);
        acreditacion.MarcarNoRequerida();
        contexto.AcreditacionesDocumentoPlataforma.Add(acreditacion);
        await contexto.SaveChangesAsync();
        return acreditacion.Version;
    }

    private async Task MarcarSubidaAsync()
    {
        await using var contexto = CrearContexto();
        (await contexto.AcreditacionesDocumentoPlataforma.SingleAsync()).MarcarSubida();
        await contexto.SaveChangesAsync();
    }

    [Fact]
    public async Task Al_unir_una_subida_se_sabe_que_archivo_lleva_la_firma_que_el_PDF_unido_no_conserva()
    {
        using var certificado = VerificadorFirmaPdfServiceTests.CrearCertificadoAutofirmado("CN=Firmante de prueba");
        byte[][] archivos = [VerificadorFirmaPdfServiceTests.CrearPdfSinFirmar(), VerificadorFirmaPdfServiceTests.CrearPdfFirmado(certificado)];
        var combinador = new CombinadorPdfSubida(_opciones, _turnos, _lanzador, NullLogger<CombinadorPdfSubida>.Instance);

        var unido = await combinador.CombinarAsync(archivos.Length, archivos.Sum(a => a.Length),
            (i, _) => Task.FromResult(archivos[i]), exigirPaginas: true, null, CancellationToken.None);

        unido.Firmas.Should().Equal(FirmaEnArchivoSubido.SinFirma, FirmaEnArchivoSubido.ConFirma);
        var verificacion = await VerificadorFirmaPdfServiceTests.CrearServicio([certificado]).VerificarAsync(unido.Contenido);
        verificacion.Valor.Firmas.Should().BeEmpty();
        System.Text.Encoding.Latin1.GetString(unido.Contenido).Should().NotContain("/ByteRange");
    }

    [Fact]
    public async Task Un_unico_PDF_firmado_sigue_validando_despues_de_subirlo_y_guardarlo()
    {
        using var certificado = VerificadorFirmaPdfServiceTests.CrearCertificadoAutofirmado("CN=Firmante de prueba");
        var firmado = VerificadorFirmaPdfServiceTests.CrearPdfFirmado(certificado);
        var combinador = new CombinadorPdfSubida(_opciones, _turnos, _lanzador, NullLogger<CombinadorPdfSubida>.Instance);

        var subido = await ConversorArchivosPdf.UnificarAsync([(firmado, "certificado.pdf")], conversorWord: null!, combinador, exigirPaginas: true);
        var url = await ArchivoVigenteAsync(await CrearDocumentoAsync(subido.Contenido));

        _almacen.Archivos[url].Should().Equal(firmado);
        var verificacion = await VerificadorFirmaPdfServiceTests.CrearServicio([certificado]).VerificarAsync(_almacen.Archivos[url]);
        var firma = verificacion.Valor.Firmas.Should().ContainSingle().Subject;
        firma.Estado.Should().Be(EstadoFirmaPdf.Valida);
        firma.CubreDocumentoCompleto.Should().BeTrue();
    }

    private async Task<Guid> CrearDocumentoAsync(byte[] pdf)
    {
        await using var contexto = CrearContexto();
        var empresa = new Empresa("Empresa de prueba S.L.", "B10380194");
        var tipo = new TipoDocumento("Acta de prueba", 12, true, 1, AmbitoAplicacion.Empresa);
        contexto.Empresas.Add(empresa);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var url = await _almacen.GuardarAsync(new MemoryStream(pdf), "acta.pdf");
        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, url);
        contexto.Documentos.Add(documento);
        await contexto.SaveChangesAsync();
        return documento.Id;
    }

    private async Task<string> ArchivoVigenteAsync(Guid documentoId)
    {
        await using var contexto = CrearContexto();
        return (await contexto.Documentos.SingleAsync(d => d.Id == documentoId)).ArchivoUrl!;
    }

    private async Task<Result> FirmarEnCampoAsync(Guid documentoId)
    {
        await using var contexto = CrearContexto();
        return await FirmarEnCampoAsync(documentoId, contexto);
    }

    private async Task<Result> FirmarEnCampoAsync(Guid documentoId, CaeManagerDbContext contexto)
    {
        var handler = new FirmarDocumentoEnCampoCommandHandler(
            new DocumentoRepository(contexto), contexto, new AlcanceDatosServiceFalso(), contexto,
            new FirmaDigitalDocumentoRepository(contexto), new FirmaEnCampoDocumentoRepository(contexto),
            new FirmaGuardadaUsuarioRepository(contexto), new SelloEmpresaRepository(contexto),
            new ReinicioConOtraPersona(contexto, _trasPreparar), _almacen,
            new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System),
            new UnidorPdfEnProcesoAparte(_opciones, _turnos, _lanzador, NullLogger<UnidorPdfEnProcesoAparte>.Instance),
            new EstampadoFirmaEnCampoEnProcesoAparte(LectorPdfDePruebas.Crear()), new CurrentUserServiceMutable { UsuarioId = Guid.NewGuid(), Rol = "GestorCae" },
            new DirectorioDePrueba(), mediator: null!, new PublisherFalso(), contexto,
            NullLogger<FirmarDocumentoEnCampoCommandHandler>.Instance);
        return await handler.Handle(new FirmarDocumentoEnCampoCommand(documentoId, TrazoPng, "Madrid"), CancellationToken.None);
    }

    private CaeManagerDbContext CrearContexto(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] delante)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(delante)
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor())
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    /// <summary>El reinicio real y, entre él y el guardado de la firma, lo que hace otra persona.</summary>
    private sealed class ReinicioConOtraPersona(CaeManagerDbContext contexto, Func<Task>? otraPersona) : IReinicioTrasFirmaEnCampo
    {
        public async Task PrepararAsync(Guid documentoId, CancellationToken cancellationToken)
        {
            await new ReinicioAcreditacionesTrasFirmaEnCampo(new AcreditacionDocumentoPlataformaRepository(contexto))
                .PrepararAsync(documentoId, cancellationToken);
            if (otraPersona is not null)
                await otraPersona();
        }
    }

    private sealed class AlmacenEnMemoria : IFileStorageService
    {
        public Dictionary<string, byte[]> Archivos { get; } = [];

        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            using var memoria = new MemoryStream();
            await contenido.CopyToAsync(memoria, cancellationToken);
            var clave = $"{Guid.NewGuid():N}.pdf";
            Archivos[clave] = memoria.ToArray();
            return clave;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(Archivos[identificador]));

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Archivos.Remove(identificador);
            return Task.CompletedTask;
        }
    }

    private sealed class DirectorioDePrueba : IDirectorioUsuariosService
    {
        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(usuarioIds.ToDictionary(id => id, _ => "Firmante de prueba"));

        public Task<bool> EsCuentaActivaConRolAsync(
            Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
            Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);
    }
}
