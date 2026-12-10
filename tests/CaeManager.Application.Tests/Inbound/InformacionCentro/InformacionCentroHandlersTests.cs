using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.InformacionCentro;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.InformacionCentro;

/// <summary>
/// B-29, PR 2, sin base de datos: la publicación del Tenant TCE (capacidad Gestionar, cartera, PDF de la carpeta del Tenant
/// propietario del Centro, huella calculada del contenido almacenado, concurrencia optimista), su listado con los acuses de cada
/// Empresa contratista y los tres casos de uso del Tenant TEC (ParticipanteTec y Administrador antes de llamar al lector; la
/// descarga solo sirve el contenido cuya huella es la publicada). El alcance entre Tenants de las funciones definer y el
/// almacén real los prueba <c>InformacionCentroBajoRuntimeTests</c> en CI.
/// </summary>
public class InformacionCentroHandlersTests
{
    private const string Administrador = "Administrador";

    private readonly Guid _tce = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly FileStorageServiceFalso _almacen = new();
    private readonly RepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly Centro _centro;

    public InformacionCentroHandlersTests()
    {
        _almacen.TenantId = _tce;
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        _centro = TenantDeEntidad.Fijar(new Centro(cliente.Id, cliente.Id, "Nave norte"), _tce);
        _centros.ListaCentros.Add(_centro);
    }

    private static byte[] Pdf => "%PDF-1.4 contenido"u8.ToArray();

    private async Task<string> GuardarAsync(string nombre = "normas.pdf")
    {
        await using var flujo = new MemoryStream(Pdf);
        return await _almacen.GuardarAsync(flujo, nombre);
    }

    private static string Huella(byte[] contenido) => Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();

    private PublicarInformacionCentroCommandHandler Publicar(
        IAutorizacionInbound? puerta = null, IAlcanceDatosService? alcance = null, IVerificadorArchivoAlmacenado? verificador = null) =>
        new(puerta ?? new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuario, Administrador, _tce), _centros,
            alcance ?? new AlcanceDatosServiceFalso(), verificador ?? new VerificadorArchivoAlmacenadoPermisivo(), _almacen, _repositorio,
            _unidad, TimeProvider.System);

    private PublicarVersionInformacionCentroCommandHandler PublicarVersion(IAlcanceDatosService? alcance = null) =>
        new(new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuario, Administrador, _tce), _centros,
            alcance ?? new AlcanceDatosServiceFalso(), new VerificadorArchivoAlmacenadoPermisivo(), _almacen, _repositorio, _unidad,
            TimeProvider.System);

    private PublicarInformacionCentroCommand Comando(string archivoUrl, string nombreArchivo = "Normas de seguridad.pdf") =>
        new(_centro.Id, "Normas de seguridad", TipoInformacionCentro.InformacionRiesgos, ModalidadAcuseInformacion.Firmado,
            archivoUrl, nombreArchivo);

    [Fact]
    public async Task Publica_con_la_huella_del_contenido_almacenado_y_el_plazo_de_siete_dias()
    {
        var clave = await GuardarAsync();

        var resultado = await Publicar().Handle(Comando(clave), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var documento = _repositorio.Documentos.Single();
        documento.Id.Should().Be(resultado.Valor);
        documento.CentroId.Should().Be(_centro.Id);
        var vigente = documento.VersionVigente;
        vigente.ArchivoUrl.Should().Be(clave);
        vigente.HuellaSha256.Should().Be(Huella(Pdf), "la huella se calcula del contenido, nunca se recibe");
        vigente.PlazoAcuseHasta.Should().Be(DiaDeNegocio.Hoy().AddDays(DocumentoInformacionCentro.PlazoAcuseDias));
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Sin_la_capacidad_Gestionar_no_publica_ni_lee_el_archivo()
    {
        var clave = await GuardarAsync();

        var resultado = await Publicar(new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound)).Handle(Comando(clave), CancellationToken.None);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Documentos.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_Centro_fuera_de_la_cartera_se_trata_como_inexistente()
    {
        var clave = await GuardarAsync();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [], centroIdsParaGestion: []);

        var resultado = await Publicar(alcance: alcance).Handle(Comando(clave), CancellationToken.None);

        resultado.Error.Should().Be(InformacionCentroErrores.CentroNoEncontrado);
        _repositorio.Documentos.Should().BeEmpty();
    }

    [Theory]
    [InlineData("otro-tenant")]
    [InlineData("no-pdf")]
    [InlineData("nombre-no-pdf")]
    [InlineData("inexistente")]
    [InlineData("firma-no-valida")]
    public async Task Rechaza_un_archivo_que_no_es_un_PDF_valido_de_la_carpeta_del_Tenant_del_Centro(string caso)
    {
        var clave = await GuardarAsync();
        var verificador = (IVerificadorArchivoAlmacenado)new VerificadorArchivoAlmacenadoPermisivo();
        var comando = Comando(clave);
        switch (caso)
        {
            case "otro-tenant":
                _almacen.TenantId = Guid.NewGuid();
                comando = Comando(await GuardarAsync());
                break;
            case "no-pdf":
                comando = Comando(await GuardarAsync("normas.docx"));
                break;
            case "nombre-no-pdf":
                comando = Comando(clave, "Normas.exe");
                break;
            case "inexistente":
                comando = Comando($"{_tce:N}/no-existe.pdf");
                break;
            case "firma-no-valida":
                verificador = new VerificadorQueRechaza();
                break;
        }

        var resultado = await Publicar(verificador: verificador).Handle(comando, CancellationToken.None);

        resultado.Error.Should().Be(InformacionCentroErrores.ArchivoNoValido, caso);
        _repositorio.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_version_nueva_sustituye_la_vigente_y_exige_la_version_vista()
    {
        var documento = DocumentoInformacionCentro.Publicar(_centro.Id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v1.pdf", "v1.pdf", new string('a', 64)),
            _usuario, DateTime.UtcNow, DiaDeNegocio.Hoy());
        _repositorio.Documentos.Add(documento);
        var clave = await GuardarAsync();

        var conflicto = await PublicarVersion().Handle(
            new PublicarVersionInformacionCentroCommand(documento.Id, clave, "v2.pdf", "Cambia el punto de reunión", Guid.NewGuid()),
            CancellationToken.None);
        conflicto.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        var resultado = await PublicarVersion().Handle(
            new PublicarVersionInformacionCentroCommand(documento.Id, clave, "v2.pdf", "Cambia el punto de reunión", documento.Version),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        documento.VersionVigente.Id.Should().Be(resultado.Valor);
        documento.VersionVigente.Numero.Should().Be(2);
        documento.VersionVigente.HuellaSha256.Should().Be(Huella(Pdf));
        documento.Versiones.Single(v => v.Numero == 1).Estado.Should().Be(EstadoVersionInformacionCentro.Sustituida);
    }

    [Fact]
    public async Task Una_version_nueva_de_un_Centro_fuera_de_la_cartera_es_un_documento_inexistente()
    {
        var documento = DocumentoInformacionCentro.Publicar(_centro.Id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v1.pdf", "v1.pdf", new string('a', 64)),
            _usuario, DateTime.UtcNow, DiaDeNegocio.Hoy());
        _repositorio.Documentos.Add(documento);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [], centroIdsParaGestion: []);

        var resultado = await PublicarVersion(alcance).Handle(
            new PublicarVersionInformacionCentroCommand(documento.Id, await GuardarAsync(), "v2.pdf", "Cambio", documento.Version),
            CancellationToken.None);

        resultado.Error.Should().Be(InformacionCentroErrores.DocumentoNoEncontrado);
        documento.Versiones.Should().ContainSingle();
    }

    [Fact]
    public async Task El_listado_del_Tenant_TCE_espera_el_acuse_de_las_Empresas_contratistas_con_Participacion_vigente()
    {
        var hoy = DiaDeNegocio.Hoy();
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var tec = Guid.NewGuid();
        var contrato = TenantDeEntidad.Fijar(ContratoAcceso.Crear(cliente.Id, _centro.Id, contratista.Id, hoy.AddDays(-10), null, null), _tce);
        contrato.VincularTenantContratista(tec);
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(contratista);

        var documento = DocumentoInformacionCentro.Publicar(_centro.Id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Firmado, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v1.pdf", "v1.pdf", new string('a', 64)),
            _usuario, DateTime.UtcNow, hoy);
        var informacion = new InformacionCentroQueryContextFalso();
        informacion.Documentos.Add(documento);
        informacion.Versiones.AddRange(documento.Versiones);

        var resultado = await new ObtenerInformacionCentroQueryHandler(new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound),
                new AlcanceDatosServiceFalso(), informacion, _centros, contratos, empresas)
            .Handle(new ObtenerInformacionCentroQuery(_centro.Id), CancellationToken.None);

        var dto = resultado.Should().ContainSingle().Subject;
        dto.Centro.Should().Be("Nave norte");
        dto.Vigente.Numero.Should().Be(1);
        dto.Empresas.Should().ContainSingle().Which.Should().Be(
            new AcuseEmpresaContratistaDto(tec, "Montajes Moncayo S.L.", true, null, null, null, false));

        // Con el Centro de baja la función definer cierra el listado y el acuse del Tenant TEC: ya no se espera su acuse.
        _centro.MarcarComoEliminado(_usuario);
        (await new ObtenerInformacionCentroQueryHandler(new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound),
                new AlcanceDatosServiceFalso(), informacion, _centros, contratos, empresas)
            .Handle(new ObtenerInformacionCentroQuery(_centro.Id), CancellationToken.None))
            .Should().ContainSingle().Which.Empresas.Should().BeEmpty("un Centro de baja no espera el acuse de nadie");
    }

    [Fact]
    public async Task El_listado_del_Tenant_TCE_sin_capacidad_o_fuera_de_la_cartera_esta_vacio()
    {
        var documento = DocumentoInformacionCentro.Publicar(_centro.Id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Firmado, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v1.pdf", "v1.pdf", new string('a', 64)),
            _usuario, DateTime.UtcNow, DiaDeNegocio.Hoy());
        var informacion = new InformacionCentroQueryContextFalso();
        informacion.Documentos.Add(documento);
        informacion.Versiones.AddRange(documento.Versiones);

        ObtenerInformacionCentroQueryHandler Handler(IAutorizacionInbound puerta, IAlcanceDatosService alcance) =>
            new(puerta, alcance, informacion, _centros, new ContratosAccesoQueryContextFalso(), new EmpresasQueryContextFalso());

        (await Handler(new AutorizacionInboundSoloCon(CapacidadInbound.ParticipanteTec), new AlcanceDatosServiceFalso())
            .Handle(new ObtenerInformacionCentroQuery(), CancellationToken.None)).Should().BeEmpty();
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [Guid.NewGuid()]);
        (await Handler(new AutorizacionInboundQuePermite(), cartera).Handle(new ObtenerInformacionCentroQuery(), CancellationToken.None))
            .Should().BeEmpty();
        (await Handler(new AutorizacionInboundQuePermite(), cartera).Handle(new ObtenerInformacionCentroQuery(_centro.Id), CancellationToken.None))
            .Should().BeEmpty();
        (await Handler(new AutorizacionInboundQuePermite(), new AlcanceDatosServiceFalso())
            .Handle(new ObtenerInformacionCentroQuery(), CancellationToken.None)).Should().ContainSingle("el control");
    }

    [Theory]
    [InlineData(false, Administrador)]
    [InlineData(true, "Gestor")]
    [InlineData(true, null)]
    public async Task El_Tenant_TEC_sin_ParticipanteTec_o_sin_ser_Administrador_no_llama_al_lector(bool participante, string? rol)
    {
        var lector = new LectorFalso();
        var puerta = participante ? new AutorizacionInboundSoloCon(CapacidadInbound.ParticipanteTec) : new AutorizacionInboundSoloCon(CapacidadInbound.GestionarInbound);
        var usuario = new CurrentUserServiceFalso(_usuario, rol, Guid.NewGuid());
        var almacen = new AlmacenInformacionFalso(Pdf);

        (await new ObtenerInformacionCentroTecQueryHandler(puerta, usuario, lector).Handle(new ObtenerInformacionCentroTecQuery(), CancellationToken.None))
            .Should().BeEmpty();
        var acuse = await new AcusarInformacionCentroCommandHandler(puerta, usuario, lector)
            .Handle(new AcusarInformacionCentroCommand(Guid.NewGuid(), "Ana", "Gerente"), CancellationToken.None);
        acuse.Error.Should().Be(participante ? AutorizacionLecturaAutoridad.SoloAdministrador : AutorizacionInboundErrores.SinCapacidad);
        (await new DescargarInformacionCentroTecQueryHandler(puerta, usuario, lector, almacen, NullLogger<DescargarInformacionCentroTecQueryHandler>.Instance)
            .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None)).Should().BeNull();

        lector.Llamadas.Should().Be(0, "sin capacidad ni rol no se cruza ningún Tenant");
        almacen.Aperturas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_Administrador_del_Tenant_TEC_lista_acusa_y_descarga_por_el_lector()
    {
        var version = Guid.NewGuid();
        var archivo = new ArchivoInformacionCentroDto(_tce, $"{_tce:N}/v1.pdf", "Normas.pdf", Huella(Pdf));
        var fila = new InformacionCentroTecFilaDto(Guid.NewGuid(), version, _tce, _centro.Id, "Nave norte", "Normas",
            TipoInformacionCentro.InformacionRiesgos, ModalidadAcuseInformacion.Firmado, 1, DateTime.UtcNow, DiaDeNegocio.Hoy().AddDays(7),
            Huella(Pdf), null, null, null);
        var lector = new LectorFalso { Archivo = archivo, Filas = [fila] };
        var almacen = new AlmacenInformacionFalso(Pdf);
        var puerta = new AutorizacionInboundSoloCon(CapacidadInbound.ParticipanteTec);
        var usuario = new CurrentUserServiceFalso(_usuario, Administrador, Guid.NewGuid());

        (await new ObtenerInformacionCentroTecQueryHandler(puerta, usuario, lector).Handle(new ObtenerInformacionCentroTecQuery(), CancellationToken.None))
            .Should().Equal([fila], "el listado del Tenant TEC es el de la función definer, sin filtrar ni reordenar");
        lector.Llamadas.Should().Be(1);
        (await new AcusarInformacionCentroCommandHandler(puerta, usuario, lector)
            .Handle(new AcusarInformacionCentroCommand(version, "Ana", "Gerente"), CancellationToken.None)).EsExitoso.Should().BeTrue();
        lector.Acuses.Should().Equal((version, "Ana", "Gerente"));

        var descargado = await new DescargarInformacionCentroTecQueryHandler(puerta, usuario, lector, almacen,
                NullLogger<DescargarInformacionCentroTecQueryHandler>.Instance)
            .Handle(new DescargarInformacionCentroTecQuery(version), CancellationToken.None);

        descargado.Should().NotBeNull();
        descargado!.Contenido.Should().Equal(Pdf);
        (descargado.NombreArchivo, descargado.TipoMime).Should().Be(("Normas.pdf", "application/pdf"));
        almacen.Aperturas.Should().Equal([archivo], "el almacén se abre solo con el DTO de la función definer");
    }

    [Fact]
    public async Task La_descarga_no_sirve_un_contenido_cuya_huella_no_es_la_publicada_ni_uno_que_no_existe()
    {
        var puerta = new AutorizacionInboundSoloCon(CapacidadInbound.ParticipanteTec);
        var usuario = new CurrentUserServiceFalso(_usuario, Administrador, Guid.NewGuid());
        var archivo = new ArchivoInformacionCentroDto(_tce, $"{_tce:N}/v1.pdf", "Normas.pdf", new string('0', 64));

        DescargarInformacionCentroTecQueryHandler Handler(LectorFalso lector, AlmacenInformacionFalso almacen) =>
            new(puerta, usuario, lector, almacen, NullLogger<DescargarInformacionCentroTecQueryHandler>.Instance);

        (await Handler(new LectorFalso { Archivo = archivo }, new AlmacenInformacionFalso(Pdf))
            .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None)).Should().BeNull("la huella no coincide");
        (await Handler(new LectorFalso { Archivo = archivo with { HuellaSha256 = Huella(Pdf) } }, new AlmacenInformacionFalso(null))
            .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None)).Should().BeNull("el almacén no lo encuentra");
        var sinArchivo = new AlmacenInformacionFalso(Pdf);
        (await Handler(new LectorFalso(), sinArchivo).Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None))
            .Should().BeNull("la función no la da: fuera de alcance, sustituida o inexistente");
        sinArchivo.Aperturas.Should().BeEmpty();
    }

    [Fact]
    public void El_acuse_admite_firmante_vacio_y_rechaza_uno_demasiado_largo()
    {
        var validador = new AcusarInformacionCentroCommandValidator();

        validador.Validate(new AcusarInformacionCentroCommand(Guid.NewGuid(), null, null)).IsValid.Should().BeTrue(
            "en la modalidad Leído no firma nadie; la función decide según la modalidad");
        validador.Validate(new AcusarInformacionCentroCommand(Guid.NewGuid(), new string('a', AcuseInformacionCentro.LongitudMaximaFirmante + 1), "Cargo"))
            .IsValid.Should().BeFalse();
        validador.Validate(new AcusarInformacionCentroCommand(Guid.Empty, "Ana", "Gerente")).IsValid.Should().BeFalse();
    }

    private sealed class RepositorioFalso : IDocumentoInformacionCentroRepository
    {
        public List<DocumentoInformacionCentro> Documentos { get; } = [];

        public Task<DocumentoInformacionCentro?> ObtenerConVersionesAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Documentos.FirstOrDefault(d => d.Id == id));

        public void Agregar(DocumentoInformacionCentro documento) => Documentos.Add(documento);
    }

    private sealed class InformacionCentroQueryContextFalso : IInformacionCentroQueryContext
    {
        public List<DocumentoInformacionCentro> Documentos { get; } = [];
        public List<VersionInformacionCentro> Versiones { get; } = [];
        public List<AcuseInformacionCentro> Acuses { get; } = [];

        public IQueryable<DocumentoInformacionCentro> DocumentosInformacionCentro => new TestAsyncQueryable<DocumentoInformacionCentro>(Documentos.AsQueryable());
        public IQueryable<VersionInformacionCentro> VersionesInformacionCentro => new TestAsyncQueryable<VersionInformacionCentro>(Versiones.AsQueryable());
        public IQueryable<AcuseInformacionCentro> AcusesInformacionCentro => new TestAsyncQueryable<AcuseInformacionCentro>(Acuses.AsQueryable());
    }

    private sealed class LectorFalso : ILectorInformacionCentroTec
    {
        public ArchivoInformacionCentroDto? Archivo { get; init; }
        public IReadOnlyList<InformacionCentroTecFilaDto> Filas { get; init; } = [];
        public int Llamadas { get; private set; }
        public List<(Guid, string?, string?)> Acuses { get; } = [];

        public Task<IReadOnlyList<InformacionCentroTecFilaDto>> ListarAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Task.FromResult(Filas);
        }

        public Task<ArchivoInformacionCentroDto?> ArchivoAsync(Guid versionId, CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Task.FromResult(Archivo);
        }

        public Task<Result<Guid>> AcusarAsync(Guid versionId, string? firmanteNombre, string? firmanteCargo, CancellationToken cancellationToken = default)
        {
            Llamadas++;
            Acuses.Add((versionId, firmanteNombre, firmanteCargo));
            return Task.FromResult(Result.Exito(Guid.NewGuid()));
        }
    }

    /// <summary>Con contenido null, el almacén no tiene el archivo (como el real, <see cref="FileNotFoundException"/>).</summary>
    private sealed class AlmacenInformacionFalso(byte[]? contenido) : IAlmacenInformacionCentroInbound
    {
        public List<ArchivoInformacionCentroDto> Aperturas { get; } = [];

        public Task<Stream> AbrirAsync(ArchivoInformacionCentroDto archivo, CancellationToken cancellationToken = default)
        {
            Aperturas.Add(archivo);
            return contenido is null
                ? throw new FileNotFoundException("No encontramos el archivo solicitado.")
                : Task.FromResult<Stream>(new MemoryStream(contenido));
        }
    }

    private sealed class VerificadorQueRechaza : IVerificadorArchivoAlmacenado
    {
        public Task<bool> EsDocumentoValidoAsync(string archivoUrl, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
