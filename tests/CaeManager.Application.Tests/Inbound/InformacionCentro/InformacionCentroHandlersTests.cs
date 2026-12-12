using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.InformacionCentro;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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
public class InformacionCentroHandlersTests : IDisposable
{
    private const string Administrador = "Administrador";

    private readonly Guid _tce = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly AlmacenQueAnotaLaVia _almacen = new();
    // Lo que retiene el formulario: una reserva real del PDF, que el handler hace crecer al guardar y reduce al terminar.
    private readonly PresupuestoMemoriaDocumentos _presupuesto = new(
        Microsoft.Extensions.Options.Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
    private readonly ReservaMemoriaDocumentos _reserva;
    private readonly RepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly Centro _centro;

    public InformacionCentroHandlersTests()
    {
        _almacen.TenantId = _tce;
        _presupuesto.TryReservar(Pdf.Length, out _reserva).Should().BeTrue();
        _almacen.Reservado = () => _presupuesto.Reservado;
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        _centro = TenantDeEntidad.Fijar(new Centro(cliente.Id, cliente.Id, "Nave norte"), _tce);
        _centros.ListaCentros.Add(_centro);
    }

    public void Dispose() => _reserva.Dispose();

    private static byte[] Pdf => "%PDF-1.4 contenido"u8.ToArray();

    private async Task<string> GuardarAsync(string nombre = "normas.pdf")
    {
        await using var flujo = new MemoryStream(Pdf);
        return await _almacen.GuardarAsync(flujo, nombre);
    }

    private static string Huella(byte[] contenido) => Convert.ToHexString(SHA256.HashData(contenido)).ToLowerInvariant();

    private PublicarInformacionCentroCommandHandler Publicar(IAutorizacionInbound? puerta = null, IAlcanceDatosService? alcance = null) =>
        new(puerta ?? new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuario, Administrador, _tce), _centros,
            alcance ?? new AlcanceDatosServiceFalso(), _almacen, _repositorio, _unidad, TimeProvider.System,
            NullLogger<PublicarInformacionCentroCommandHandler>.Instance);

    private PublicarVersionInformacionCentroCommandHandler PublicarVersion(IAlcanceDatosService? alcance = null) =>
        new(new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuario, Administrador, _tce), _centros,
            alcance ?? new AlcanceDatosServiceFalso(), _almacen, _repositorio, _unidad, TimeProvider.System,
            NullLogger<PublicarVersionInformacionCentroCommandHandler>.Instance);

    private PublicarInformacionCentroCommand Comando(byte[]? contenido = null, string nombreArchivo = "Normas de seguridad.pdf") =>
        new(_centro.Id, "Normas de seguridad", TipoInformacionCentro.InformacionRiesgos, ModalidadAcuseInformacion.Firmado,
            contenido ?? Pdf, nombreArchivo, _reserva);

    private DocumentoInformacionCentro DocumentoPublicado()
    {
        var documento = DocumentoInformacionCentro.Publicar(_centro.Id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v1.pdf", "v1.pdf", new string('a', 64)),
            _usuario, DateTime.UtcNow, DiaDeNegocio.Hoy());
        _repositorio.Documentos.Add(documento);
        return documento;
    }

    [Fact]
    public async Task Publica_el_PDF_subido_en_una_clave_nueva_de_la_carpeta_del_Tenant_del_Centro_con_su_huella()
    {
        var resultado = await Publicar().Handle(Comando(), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var documento = _repositorio.Documentos.Single();
        documento.Id.Should().Be(resultado.Valor);
        documento.CentroId.Should().Be(_centro.Id);
        var vigente = documento.VersionVigente;
        ClavesDeAlmacen.EsDeLaCarpetaDelTenant(vigente.ArchivoUrl, _tce).Should().BeTrue();
        vigente.NombreArchivo.Should().Be("Normas de seguridad.pdf");
        vigente.HuellaSha256.Should().Be(Huella(Pdf), "la huella se calcula del contenido que se guarda, nunca se recibe");
        await using (var guardado = await _almacen.AbrirAsync(vigente.ArchivoUrl))
        {
            using var memoria = new MemoryStream();
            await guardado.CopyToAsync(memoria);
            memoria.ToArray().Should().Equal(Pdf);
        }
        vigente.PlazoAcuseHasta.Should().Be(DiaDeNegocio.Hoy().AddDays(DocumentoInformacionCentro.PlazoAcuseDias));
        _unidad.VecesGuardado.Should().Be(1);
    }

    /// <summary>
    /// Revisión Codex de la #435 (MEDIA): la publicación no puede vincular un PDF ya almacenado para otro Centro u otro módulo
    /// del mismo Tenant TCE. Los Commands no reciben ninguna referencia al almacén, solo el contenido, y cada publicación lo
    /// guarda en una clave nueva: aunque exista la clave de un PDF de otro Centro con el mismo contenido, la versión publicada
    /// apunta a la suya.
    /// </summary>
    [Fact]
    public async Task Una_clave_de_otro_Centro_no_se_puede_publicar_porque_la_publicacion_solo_recibe_el_contenido()
    {
        var deOtroCentro = await GuardarAsync("documentacion-de-otro-centro.pdf");

        foreach (var comando in new[] { typeof(PublicarInformacionCentroCommand), typeof(PublicarVersionInformacionCentroCommand) })
        {
            comando.GetProperties().Select(p => p.Name).Should().NotContain(
                n => n.Contains("Url", StringComparison.OrdinalIgnoreCase) || n.Contains("Clave", StringComparison.OrdinalIgnoreCase)
                     || n.Contains("Referencia", StringComparison.OrdinalIgnoreCase),
                "la publicación no acepta una referencia al almacén");
            comando.GetProperty("Contenido")!.PropertyType.Should().Be(typeof(byte[]));
        }

        (await Publicar().Handle(Comando(), CancellationToken.None)).EsExitoso.Should().BeTrue();
        var documento = _repositorio.Documentos.Single();
        documento.VersionVigente.ArchivoUrl.Should().NotBe(deOtroCentro);

        (await PublicarVersion().Handle(
            new PublicarVersionInformacionCentroCommand(documento.Id, Pdf, "v2.pdf", "Cambio", documento.Version, _reserva),
            CancellationToken.None)).EsExitoso.Should().BeTrue();
        documento.Versiones.Select(v => v.ArchivoUrl).Should().OnlyHaveUniqueItems().And.NotContain(deOtroCentro);
        _almacen.ArchivosGuardados.Should().Be(3, "el PDF de otro Centro y uno nuevo por cada publicación");
    }

    [Fact]
    public async Task Sin_la_capacidad_Gestionar_no_publica_ni_guarda_el_archivo()
    {
        var resultado = await Publicar(new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound)).Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _repositorio.Documentos.Should().BeEmpty();
        _almacen.ArchivosGuardados.Should().Be(0);
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_Centro_fuera_de_la_cartera_se_trata_como_inexistente()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [], centroIdsParaGestion: []);

        var resultado = await Publicar(alcance: alcance).Handle(Comando(), CancellationToken.None);

        resultado.Error.Should().Be(InformacionCentroErrores.CentroNoEncontrado);
        _repositorio.Documentos.Should().BeEmpty();
        _almacen.ArchivosGuardados.Should().Be(0);
    }

    [Theory]
    [InlineData("otro-tenant")]
    [InlineData("no-pdf")]
    [InlineData("nombre-no-pdf")]
    [InlineData("firma-no-valida")]
    [InlineData("demasiado-grande")]
    public async Task Rechaza_un_archivo_que_no_es_un_PDF_valido_y_no_deja_nada_guardado(string caso)
    {
        var comando = caso switch
        {
            "otro-tenant" => Comando(),
            "no-pdf" => Comando(nombreArchivo: "Normas.docx"),
            "nombre-no-pdf" => Comando(nombreArchivo: "Normas.exe"),
            "firma-no-valida" => Comando("no soy un PDF"u8.ToArray()),
            _ => Comando([.. Pdf, .. new byte[LimitesArchivoSubido.TamanoMaximoBytes]]),
        };
        if (caso == "otro-tenant")
            _almacen.TenantId = Guid.NewGuid();

        var resultado = await Publicar().Handle(comando, CancellationToken.None);

        resultado.Error.Should().Be(InformacionCentroErrores.ArchivoNoValido, caso);
        _repositorio.Documentos.Should().BeEmpty();
        _almacen.ArchivosGuardados.Should().Be(0, "un PDF que no se publica no se queda en el almacén");
    }

    /// <summary>
    /// Solo una <see cref="DbUpdateException"/> garantiza que el alta no se confirmó: entonces se borra el PDF recién guardado,
    /// también al publicar una versión, y si el borrado falla se relanza la del alta, no la del borrado.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Si_el_alta_no_se_confirma_el_PDF_guardado_se_borra(bool version, bool fallaElBorrado)
    {
        var documento = version ? DocumentoPublicado() : null;
        _unidad.ExcepcionAlGuardar = new DbUpdateException("fallo simulado");
        if (fallaElBorrado)
            _almacen.ExcepcionAlEliminar = new IOException("no se pudo borrar");

        var accion = version
            ? FluentActions.Awaiting(() => PublicarVersion().Handle(
                new PublicarVersionInformacionCentroCommand(documento!.Id, Pdf, "v2.pdf", "Cambio", documento.Version, _reserva), CancellationToken.None))
            : FluentActions.Awaiting(() => Publicar().Handle(Comando(), CancellationToken.None));

        await accion.Should().ThrowExactlyAsync<DbUpdateException>("se relanza la excepción del alta");
        _almacen.ArchivosGuardados.Should().Be(fallaElBorrado ? 1 : 0);
    }

    /// <summary>
    /// Revisión de la #435 (MEDIA): una excepción que no es de EF puede llegar con el alta ya confirmada (al restaurar el
    /// contexto RLS después del COMMIT, un corte durante el COMMIT o una cancelación). El PDF no se borra: un huérfano es
    /// inocuo y una versión publicada sin archivo no se puede descargar.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_alta_falla_con_resultado_incierto_el_PDF_no_se_borra(bool version)
    {
        var documento = version ? DocumentoPublicado() : null;
        _unidad.ExcepcionAlGuardar = new InvalidOperationException("no se pudo restaurar el contexto tras el COMMIT");

        var accion = version
            ? FluentActions.Awaiting(() => PublicarVersion().Handle(
                new PublicarVersionInformacionCentroCommand(documento!.Id, Pdf, "v2.pdf", "Cambio", documento.Version, _reserva), CancellationToken.None))
            : FluentActions.Awaiting(() => Publicar().Handle(Comando(), CancellationToken.None));

        await accion.Should().ThrowExactlyAsync<InvalidOperationException>();
        _almacen.ArchivosGuardados.Should().Be(1);
    }

    /// <summary>
    /// Segunda revisión Codex de la #435 (BAJA): una cancelación entre el guardado del PDF y el alta lo borraría o lo dejaría
    /// huérfano según el instante. Se atiende antes del alta, borrando el PDF, y el alta se guarda sin token, así que una
    /// cancelación no deja el COMMIT en duda.
    /// </summary>
    [Fact]
    public async Task La_cancelacion_se_atiende_antes_del_alta_y_el_alta_no_es_cancelable()
    {
        using var vigente = new CancellationTokenSource();
        (await Publicar().Handle(Comando(), vigente.Token)).EsExitoso.Should().BeTrue();
        _unidad.TokensDeGuardado.Should().Equal([CancellationToken.None], "el alta, una vez empezada, no se cancela");

        var archivo = await ArchivosInformacionCentro.GuardarSiEsValidoAsync(Pdf, "v2.pdf", _tce, _almacen, _reserva, CancellationToken.None);
        using var cancelada = new CancellationTokenSource();
        await cancelada.CancelAsync();
        await FluentActions.Awaiting(() => ArchivosInformacionCentro.GuardarOBorrarAsync(
                _unidad, _almacen, archivo!, NullLogger.Instance, cancelada.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        _unidad.TokensDeGuardado.Should().HaveCount(1, "cancelada, no se intenta el alta");
        _almacen.ArchivosGuardados.Should().Be(1, "el PDF de la publicación cancelada se borra; queda solo el publicado");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_alta_y_la_version_prestan_al_almacen_el_mismo_PDF_con_su_reserva(bool version)
    {
        var pdf = Pdf;
        var original = pdf.ToArray();
        if (version)
        {
            var documento = DocumentoPublicado();
            var comando = new PublicarVersionInformacionCentroCommand(documento.Id, pdf, "v2.pdf", "Cambio", documento.Version, _reserva);
            (await PublicarVersion().Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
        }
        else
            (await Publicar().Handle(Comando(pdf), CancellationToken.None)).EsExitoso.Should().BeTrue();

        _almacen.ContenidosReservados.Should().ContainSingle().Which.Should().BeSameAs(pdf);
        _almacen.ReservadoAlGuardar.Should().Equal([FlujoConReservaDeGuardado.Pico(pdf.Length)],
            "durante la escritura, la misma reserva cubre el cifrado; no hay otra");
        _reserva.Bytes.Should().Be(pdf.Length, "terminada la escritura, el suplemento del cifrado se devuelve (Codex, #534)");
        _presupuesto.Reservado.Should().Be(pdf.Length, "el formulario conserva la reserva del PDF");
        pdf.Should().Equal(original, "el PDF sigue siendo de quien publica, que lo recupera si la publicación se rechaza");
    }

    private sealed class AlmacenQueAnotaLaVia : FileStorageServiceFalso, IFileStorageService
    {
        public List<byte[]> ContenidosReservados { get; } = [];
        public List<long> ReservadoAlGuardar { get; } = [];
        public Func<long>? Reservado { get; set; }

        Task<string> IFileStorageService.GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken)
        {
            if (contenido is FlujoConReservaDeGuardado reservado)
            {
                ReservadoAlGuardar.Add(Reservado?.Invoke() ?? -1);
                ContenidosReservados.Add(reservado.TomarContenido());
                reservado.Position = 0;
            }
            return GuardarAsync(contenido, nombreArchivoOriginal, cancellationToken);
        }
    }

    [Fact]
    public async Task Una_version_nueva_sustituye_la_vigente_y_exige_la_version_vista()
    {
        var documento = DocumentoPublicado();

        var conflicto = await PublicarVersion().Handle(
            new PublicarVersionInformacionCentroCommand(documento.Id, Pdf, "v2.pdf", "Cambia el punto de reunión", Guid.NewGuid(), _reserva),
            CancellationToken.None);
        conflicto.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _almacen.ArchivosGuardados.Should().Be(0, "el conflicto se detecta antes de guardar el PDF");

        var resultado = await PublicarVersion().Handle(
            new PublicarVersionInformacionCentroCommand(documento.Id, Pdf, "v2.pdf", "Cambia el punto de reunión", documento.Version, _reserva),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        documento.VersionVigente.Id.Should().Be(resultado.Valor);
        documento.VersionVigente.Numero.Should().Be(2);
        documento.VersionVigente.HuellaSha256.Should().Be(Huella(Pdf));
        documento.Versiones.Single(v => v.Numero == 1).Estado.Should().Be(EstadoVersionInformacionCentro.Sustituida);
    }

    /// <summary>
    /// Revisión Codex de la #435 (MEDIA): <see cref="ConcurrenciaOptimista.Verificar"/> acepta <see cref="Guid.Empty"/> como
    /// «sin token», así que una versión nueva sin la versión vista sustituiría la que otro acaba de publicar. El validador lo
    /// rechaza.
    /// </summary>
    [Fact]
    public void Una_version_nueva_sin_la_version_vista_no_pasa_el_validador()
    {
        var validador = new PublicarVersionInformacionCentroCommandValidator();

        validador.Validate(new PublicarVersionInformacionCentroCommand(Guid.NewGuid(), Pdf, "v2.pdf", "Cambio", Guid.Empty, _reserva))
            .Errors.Should().Contain(e => e.PropertyName == nameof(PublicarVersionInformacionCentroCommand.Version));
        validador.Validate(new PublicarVersionInformacionCentroCommand(Guid.NewGuid(), Pdf, "v2.pdf", "Cambio", Guid.NewGuid(), _reserva))
            .IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Una_version_nueva_de_un_Centro_fuera_de_la_cartera_es_un_documento_inexistente()
    {
        var documento = DocumentoPublicado();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [], centroIdsParaGestion: []);

        var resultado = await PublicarVersion(alcance).Handle(
            new PublicarVersionInformacionCentroCommand(documento.Id, Pdf, "v2.pdf", "Cambio", documento.Version, _reserva),
            CancellationToken.None);

        resultado.Error.Should().Be(InformacionCentroErrores.DocumentoNoEncontrado);
        documento.Versiones.Should().ContainSingle();
        _almacen.ArchivosGuardados.Should().Be(0);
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

        var documento = TenantDeEntidad.Fijar(DocumentoInformacionCentro.Publicar(_centro.Id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Firmado, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v1.pdf", "v1.pdf", new string('a', 64)),
            _usuario, DateTime.UtcNow, hoy), _tce);
        var informacion = new InformacionCentroQueryContextFalso();
        informacion.Documentos.Add(documento);
        informacion.Versiones.AddRange(documento.Versiones);
        var lineas = new List<ProductoContratado> { LineaInbound(_tce) };

        Task<IReadOnlyList<InformacionCentroDto>> ListarAsync() =>
            new ObtenerInformacionCentroQueryHandler(new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound),
                    new AlcanceDatosServiceFalso(), informacion, _centros, contratos, empresas, new LineasFalsas(lineas), TimeProvider.System)
                .Handle(new ObtenerInformacionCentroQuery(_centro.Id), CancellationToken.None);

        var resultado = await ListarAsync();

        var dto = resultado.Should().ContainSingle().Subject;
        dto.Centro.Should().Be("Nave norte");
        dto.Vigente.Numero.Should().Be(1);
        dto.Empresas.Should().ContainSingle().Which.Should().Be(
            new AcuseEmpresaContratistaDto(tec, "Montajes Moncayo S.L.", true, null, null, null, false));

        // Sin la línea Inbound vigente del Tenant TCE, app_inbound_tenant_contratista_del_contrato no nombra a nadie: ni lista ni
        // acusa el Tenant TEC, y no se espera su acuse (revisión Codex de la #435).
        lineas.Clear();
        (await ListarAsync()).Should().ContainSingle().Which.Empresas.Should().BeEmpty("sin línea Inbound no se espera el acuse de nadie");
        lineas.Add(LineaInbound(_tce, desde: DateTime.UtcNow.AddDays(1)));
        (await ListarAsync()).Should().ContainSingle().Which.Empresas.Should().BeEmpty("una línea programada todavía no es vigente");
        lineas.Add(LineaInbound(Guid.NewGuid()));
        (await ListarAsync()).Should().ContainSingle().Which.Empresas.Should().BeEmpty("la línea de otro Tenant no cuenta");
        lineas.Add(LineaInbound(_tce));
        (await ListarAsync()).Single().Empresas.Should().ContainSingle("el control");

        // Dos Tenants TEC con Participación vigente en el mismo contrato: la auxiliar SQL no nombra a ninguno (count = 1).
        var otraContratista = new Empresa("Instalaciones Ebro S.L.", "B10380202");
        empresas.ListaEmpresas.Add(otraContratista);
        var segunda = contrato.AnadirParticipacion(otraContratista.Id, hoy.AddDays(-1));
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!.SetValue(segunda, Guid.NewGuid());
        (await ListarAsync()).Single().Empresas.Should().BeEmpty("con dos Tenants TEC en el contrato no se espera el acuse de ninguno");
        contrato.RetirarParticipacionPorId(segunda.Id, hoy, _usuario, DateTime.UtcNow);
        (await ListarAsync()).Single().Empresas.Should().ContainSingle("retirada hoy, la segunda ya no cuenta y vuelve a haber un solo Tenant TEC");

        // Con el Centro de baja la función definer cierra el listado y el acuse del Tenant TEC: ya no se espera su acuse.
        _centro.MarcarComoEliminado(_usuario);
        (await ListarAsync()).Should().ContainSingle().Which.Empresas.Should().BeEmpty("un Centro de baja no espera el acuse de nadie");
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
            new(puerta, alcance, informacion, _centros, new ContratosAccesoQueryContextFalso(), new EmpresasQueryContextFalso(),
                new LineasFalsas([]), TimeProvider.System);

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
        descargado!.Contenido.Should().BeSameAs(almacen.Abiertos.Single(),
            "se sirve el flujo del almacén, con su reserva de memoria, sin copiarlo fuera de ella");
        almacen.Abiertos.Single().Cerrado.Should().BeFalse("lo cierra quien lo sirve");
        descargado.Contenido.Position.Should().Be(0);
        using (var memoria = new MemoryStream())
        {
            await descargado.Contenido.CopyToAsync(memoria);
            memoria.ToArray().Should().Equal(Pdf);
        }
        (descargado.NombreArchivo, descargado.TipoMime).Should().Be(("Normas.pdf", "application/pdf"));
        almacen.Aperturas.Should().Equal([archivo], "el almacén se abre solo con el DTO de la función definer");
        await descargado.DisposeAsync();
        almacen.Abiertos.Single().Cerrado.Should().BeTrue();
    }

    [Fact]
    public async Task La_descarga_no_sirve_un_contenido_cuya_huella_no_es_la_publicada_ni_uno_que_no_existe()
    {
        var puerta = new AutorizacionInboundSoloCon(CapacidadInbound.ParticipanteTec);
        var usuario = new CurrentUserServiceFalso(_usuario, Administrador, Guid.NewGuid());
        var archivo = new ArchivoInformacionCentroDto(_tce, $"{_tce:N}/v1.pdf", "Normas.pdf", new string('0', 64));

        DescargarInformacionCentroTecQueryHandler Handler(LectorFalso lector, AlmacenInformacionFalso almacen) =>
            new(puerta, usuario, lector, almacen, NullLogger<DescargarInformacionCentroTecQueryHandler>.Instance);

        var conOtraHuella = new AlmacenInformacionFalso(Pdf);
        (await Handler(new LectorFalso { Archivo = archivo }, conOtraHuella)
            .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None)).Should().BeNull("la huella no coincide");
        conOtraHuella.Abiertos.Single().Cerrado.Should().BeTrue("un flujo que no se sirve se cierra y devuelve su reserva");
        (await Handler(new LectorFalso { Archivo = archivo with { HuellaSha256 = Huella(Pdf) } }, new AlmacenInformacionFalso(null))
            .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None)).Should().BeNull("el almacén no lo encuentra");
        var sinArchivo = new AlmacenInformacionFalso(Pdf);
        (await Handler(new LectorFalso(), sinArchivo).Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None))
            .Should().BeNull("la función no la da: fuera de alcance, sustituida o inexistente");
        sinArchivo.Aperturas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_descarga_cierra_el_flujo_si_no_es_posicionable_o_se_cancela()
    {
        var puerta = new AutorizacionInboundSoloCon(CapacidadInbound.ParticipanteTec);
        var usuario = new CurrentUserServiceFalso(_usuario, Administrador, Guid.NewGuid());
        var lector = new LectorFalso { Archivo = new ArchivoInformacionCentroDto(_tce, $"{_tce:N}/v1.pdf", "Normas.pdf", Huella(Pdf)) };

        var noPosicionable = new AlmacenInformacionFalso(Pdf) { Posicionable = false };
        (await new DescargarInformacionCentroTecQueryHandler(puerta, usuario, lector, noPosicionable,
                NullLogger<DescargarInformacionCentroTecQueryHandler>.Instance)
            .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None)).Should().BeNull();
        noPosicionable.Abiertos.Single().Cerrado.Should().BeTrue();

        var almacen = new AlmacenInformacionFalso(Pdf);
        using var cancelada = new CancellationTokenSource();
        await cancelada.CancelAsync();
        await FluentActions.Awaiting(() => new DescargarInformacionCentroTecQueryHandler(puerta, usuario, lector, almacen,
                    NullLogger<DescargarInformacionCentroTecQueryHandler>.Instance)
                .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), cancelada.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        almacen.Abiertos.Single().Cerrado.Should().BeTrue("una cancelación a mitad de la huella cierra el flujo");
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

    private static ProductoContratado LineaInbound(Guid tenant, DateTime? desde = null)
    {
        var ahora = DateTime.UtcNow;
        var producto = ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorTalveg", TramoTrabajadoresActivos.De1A10,
            ModalidadSuscripcionAlta.Anual, ahora.AddDays(-30), ahoraUtc: ahora);
        if (desde is { } programada)
            typeof(ProductoContratado).GetProperty(nameof(ProductoContratado.VigenteDesdeUtc))!.SetValue(producto, programada);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(producto, tenant);
        return producto;
    }

    private sealed class LineasFalsas(List<ProductoContratado> filas) : ILineaInboundQueryContext
    {
        public IQueryable<ProductoContratado> ProductosContratados => new TestAsyncQueryable<ProductoContratado>(filas.AsQueryable());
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
        public List<FlujoQueAvisa> Abiertos { get; } = [];
        public bool Posicionable { get; init; } = true;

        public Task<Stream> AbrirAsync(ArchivoInformacionCentroDto archivo, CancellationToken cancellationToken = default)
        {
            Aperturas.Add(archivo);
            if (contenido is null)
                throw new FileNotFoundException("No encontramos el archivo solicitado.");
            var flujo = new FlujoQueAvisa(contenido, Posicionable);
            Abiertos.Add(flujo);
            return Task.FromResult<Stream>(flujo);
        }
    }

    /// <summary>Como el flujo con reserva del almacén: dice si se cerró, que es cuando devolvería la reserva.</summary>
    private sealed class FlujoQueAvisa(byte[] contenido, bool posicionable = true) : MemoryStream(contenido, writable: false)
    {
        public bool Cerrado { get; private set; }

        public override bool CanSeek => posicionable && base.CanSeek;

        protected override void Dispose(bool disposing)
        {
            Cerrado = true;
            base.Dispose(disposing);
        }
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
