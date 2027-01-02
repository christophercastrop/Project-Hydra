using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.AutorizacionesLectura;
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

    private PublicarInformacionCentroCommandHandler Publicar(
        IAutorizacionInbound? puerta = null, IAlcanceDatosService? alcance = null, TimeProvider? reloj = null) =>
        new(puerta ?? new AutorizacionInboundQuePermite(), new CurrentUserServiceFalso(_usuario, Administrador, _tce), _centros,
            alcance ?? new AlcanceDatosServiceFalso(), _almacen, _repositorio, _unidad, reloj ?? TimeProvider.System,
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
        using var reloj = RelojDePrueba.FijarDia();
        var resultado = await Publicar(reloj: RelojDePrueba.Fijo).Handle(Comando(), CancellationToken.None);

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
        vigente.PublicadaEnUtc.Should().Be(RelojDePrueba.Fijo.GetUtcNow().UtcDateTime);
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
    /// Una <see cref="DbUpdateException"/> y la base confirma que la versión no está guardada: entonces se borra el PDF recién guardado,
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
    /// La perdedora de dos publicaciones simultáneas de una versión: el contexto traduce su rechazo a
    /// <see cref="DbUpdateConcurrencyException"/> (también el del disparador de sustitución irreversible). Con el pipeline,
    /// el Tenant TCE recibe el conflicto de concurrencia, no un 500, y el PDF que no llegó a publicarse se borra.
    /// <para>
    /// Aquí la excepción llega ya traducida porque este proyecto solo referencia Application y Domain: la traducción real del
    /// rechazo del disparador por <c>CaeManagerDbContext</c>, encadenada con la compensación y <c>ConcurrenciaBehavior</c>, la
    /// prueba <c>SustitucionVersionInformacionCentroYaSustituidaTests</c> (Web.Tests), y con la base real
    /// <c>InformacionCentroBajoRuntimeTests</c> en CI.
    /// </para>
    /// </summary>
    [Fact]
    public async Task La_publicacion_perdedora_de_una_version_es_un_conflicto_y_su_PDF_se_borra()
    {
        var documento = DocumentoPublicado();
        _unidad.ExcepcionAlGuardar = new DbUpdateConcurrencyException("otra publicación ya sustituyó la versión vigente");
        var comando = new PublicarVersionInformacionCentroCommand(documento.Id, Pdf, "v2.pdf", "Cambio", documento.Version, _reserva);
        var handler = PublicarVersion();

        var resultado = await new ConcurrenciaBehavior<PublicarVersionInformacionCentroCommand, Result<Guid>>()
            .Handle(comando, ct => handler.Handle(comando, ct), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _almacen.ArchivosGuardados.Should().Be(0, "el PDF de la publicación que perdió no se queda en el almacén");
        _repositorio.Comprobadas.Should().Equal([documento.Versiones[^1].Id], "antes de borrar se comprueba la versión nueva");
    }

    /// <summary>
    /// Revisión Codex de la #543 (P1): con <c>EnableRetryOnFailure</c>, un COMMIT confirmado cuya respuesta se perdió se
    /// reintenta y el reintento falla con una <see cref="DbUpdateException"/> (la clave o el token ya escritos). La versión está
    /// guardada y referencia el PDF: no se borra. Si no se puede comprobar (la conexión no ve el Centro, o la consulta falla),
    /// tampoco: un huérfano es inocuo.
    /// </summary>
    [Theory]
    [InlineData(false, "guardada")]
    [InlineData(true, "guardada")]
    [InlineData(false, "no se ve")]
    [InlineData(true, "no se ve")]
    [InlineData(false, "falla")]
    [InlineData(true, "falla")]
    public async Task Si_el_alta_falla_pero_la_version_esta_guardada_o_no_se_sabe_el_PDF_se_conserva(bool version, string comprobacion)
    {
        var documento = version ? DocumentoPublicado() : null;
        _unidad.ExcepcionAlGuardar = new DbUpdateException("el reintento choca con la versión que el COMMIT perdido ya guardó");
        if (comprobacion == "falla")
            _repositorio.ExcepcionAlComprobar = new TimeoutException("la base sigue sin responder");
        else
            _repositorio.VersionGuardada = comprobacion == "guardada" ? true : null;

        var accion = version
            ? FluentActions.Awaiting(() => PublicarVersion().Handle(
                new PublicarVersionInformacionCentroCommand(documento!.Id, Pdf, "v2.pdf", "Cambio", documento.Version, _reserva), CancellationToken.None))
            : FluentActions.Awaiting(() => Publicar().Handle(Comando(), CancellationToken.None));

        await accion.Should().ThrowExactlyAsync<DbUpdateException>("se relanza la excepción del alta");
        _almacen.ArchivosGuardados.Should().Be(1, "el PDF de una versión que puede estar publicada no se borra");
        var comprobada = version ? documento!.Versiones[^1] : _repositorio.Documentos.Single().VersionVigente;
        _repositorio.Comprobadas.Should().Equal([comprobada.Id]);
        _repositorio.CentrosComprobados.Should().Equal([_centro.Id], "la conexión tiene que ver el Centro de la publicación");
        comprobada.ArchivoUrl.Should().NotBe($"{_tce:N}/v1.pdf", "se comprueba la versión del PDF recién guardado");
    }

    /// <summary>
    /// Revisión Codex de la #543 (P1, E10 de la auditoría de escritores): si el agregado leído no tiene una sola versión
    /// publicada (otra publicación lo cambió entre lecturas del mismo circuito), es el conflicto de concurrencia y se responde
    /// antes de guardar el PDF, sin excepción del dominio ni huérfano.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Un_documento_sin_una_sola_version_publicada_es_un_conflicto_sin_PDF_guardado(int publicadas)
    {
        var documento = DocumentoPublicado();
        var versiones = (List<VersionInformacionCentro>)typeof(DocumentoInformacionCentro)
            .GetField("_versiones", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(documento)!;
        if (publicadas == 0)
            versiones.Clear();
        else
            versiones.Add(DocumentoInformacionCentro.Publicar(_centro.Id, "Otra lectura", TipoInformacionCentro.InformacionRiesgos,
                ModalidadAcuseInformacion.Leido, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v2.pdf", "v2.pdf", new string('b', 64)),
                _usuario, DateTime.UtcNow, DiaDeNegocio.Hoy()).VersionVigente);
        var comando = new PublicarVersionInformacionCentroCommand(documento.Id, Pdf, "v3.pdf", "Cambio", documento.Version, _reserva);
        var handler = PublicarVersion();

        var resultado = await new ConcurrenciaBehavior<PublicarVersionInformacionCentroCommand, Result<Guid>>()
            .Handle(comando, ct => handler.Handle(comando, ct), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _almacen.ArchivosGuardados.Should().Be(0);
        _unidad.TokensDeGuardado.Should().BeEmpty();
    }

    /// <summary>
    /// Si el dominio rechaza la versión después de guardar el PDF, no hubo escritura en la base: el PDF se borra y se relanza
    /// el rechazo, sin intentar el alta.
    /// </summary>
    [Fact]
    public async Task Si_el_dominio_rechaza_la_version_despues_de_guardar_el_PDF_se_borra()
    {
        var documento = DocumentoPublicado();

        await FluentActions.Awaiting(() => PublicarVersion().Handle(
                new PublicarVersionInformacionCentroCommand(documento.Id, Pdf, "v2.pdf", "   ", documento.Version, _reserva), CancellationToken.None))
            .Should().ThrowExactlyAsync<ArgumentException>();

        _almacen.ArchivosGuardados.Should().Be(0);
        _unidad.TokensDeGuardado.Should().BeEmpty();
        documento.Versiones.Should().ContainSingle();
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
                _unidad, _repositorio, Guid.NewGuid(), _centro.Id, _almacen, archivo!, NullLogger.Instance, cancelada.Token))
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
    public async Task El_listado_lee_juntos_el_token_y_el_historial_y_al_recargar_ve_la_publicacion_de_otro_circuito()
    {
        var escenario = EscenarioListadoTce();
        var leido = escenario.Informacion.Documentos.Single();
        var actualizado = (DocumentoInformacionCentro)typeof(object)
            .GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(leido, null)!;
        var alcance = new AlcanceDatosServiceFalso();
        // Otra publicación se confirma justo después de materializar la fila del documento. Si el historial se
        // consulta aparte, ya devuelve la segunda versión aunque el token leído corresponda a la primera.
        escenario.Informacion.AlLeerDocumento = () =>
        {
            escenario.Informacion.AlLeerDocumento = null;
            escenario.Informacion.Versiones.Add(actualizado.PublicarVersion(
                new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v2.pdf", "v2.pdf", new string('b', 64)),
                "Nuevo punto de reunión", _usuario, DateTime.UtcNow, DiaDeNegocio.Hoy()));
        };

        var inicial = (await ListarTceAsync(escenario, alcance, PapelActivo.Inbound)).Single();
        inicial.Version.Should().Be(leido.Version);
        inicial.Vigente.Id.Should().Be(escenario.VersionId);
        inicial.Versiones.Should().ContainSingle();

        escenario.Informacion.Documentos[0] = actualizado;
        var fila = (await ListarTceAsync(escenario, alcance, PapelActivo.Inbound)).Single();
        fila.Version.Should().Be(actualizado.Version).And.NotBe(leido.Version);
        fila.Vigente.Id.Should().Be(actualizado.VersionVigente.Id);
        fila.Versiones.Select(v => v.Id).Should().Equal(fila.Vigente.Id, escenario.VersionId);
        fila.Versiones[1].SustituidaEnUtc.Should().NotBeNull();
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
                    new AlcanceDatosServiceFalso(), informacion, _centros, contratos, empresas, new LineasFalsas(lineas),
                    new CurrentUserServiceFalso(), TimeProvider.System)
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
    public async Task El_listado_muestra_el_acuse_del_ultimo_dia_y_abre_un_plazo_propio_para_la_version_siguiente()
    {
        var hoy = DiaDeNegocio.Hoy();
        var escenario = EscenarioListadoTce(DiaDeNegocio.InicioEnUtc(hoy.AddDays(-8)));
        var empresa = new Empresa("Montajes de prueba");
        var tec = ContratoConTenantTec(escenario, _centro.ClienteId, empresa);
        var sustitucion = DiaDeNegocio.InicioEnUtc(hoy);
        var acusadoEn = sustitucion.AddSeconds(-1);
        escenario.Informacion.Acuses.Add(Acuse(escenario.VersionId, tec, acusadoEn));
        var cartera = new AlcanceDatosServiceFalso();

        var antes = (await ListarTceAsync(escenario, cartera, PapelActivo.Inbound)).Single();
        antes.Vigente.PlazoAcuseHasta.Should().Be(hoy.AddDays(-1));
        antes.Empresas.Should().ContainSingle().Which.AcusadoEnUtc.Should().Be(acusadoEn);

        var documento = escenario.Informacion.Documentos.Single();
        var nueva = documento.PublicarVersion(
            new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v2.pdf", "v2.pdf", new string('b', 64)),
            "Nuevo punto de reunión", _usuario, sustitucion, hoy);
        escenario.Informacion.Versiones.Add(nueva);

        var despues = (await ListarTceAsync(escenario, cartera, PapelActivo.Inbound)).Single();
        despues.Vigente.Id.Should().Be(nueva.Id);
        despues.Vigente.PlazoAcuseHasta.Should().Be(hoy.AddDays(7));
        var anterior = despues.Versiones.Single(v => v.Id == escenario.VersionId);
        anterior.PlazoAcuseHasta.Should().Be(antes.Vigente.PlazoAcuseHasta);
        anterior.SustituidaEnUtc.Should().Be(sustitucion);
        despues.Empresas.Should().ContainSingle().Which.Should().Be(
            new AcuseEmpresaContratistaDto(tec, empresa.RazonSocial, true, null, null, null, false));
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
                new LineasFalsas([]), new CurrentUserServiceFalso(), TimeProvider.System);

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

    // R1-06 (DECISION_LOG, 2026-12-10, punto 4): la regla de presentación de ObtenerDatosDeFilasContratoAccesoQuery. Con un papel
    // distinto de Inbound rige el ámbito de lectura de Empresas; con papel Inbound basta el contrato visible. La fila se conserva.
    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, false, false)]
    [InlineData(PapelActivo.SinPapel, false, false)]
    [InlineData(PapelActivo.TenantDeOrigen, true, true)]
    [InlineData(PapelActivo.Inbound, false, true)]
    public async Task Fuera_del_ambito_de_Empresas_con_un_papel_distinto_de_Inbound_la_fila_se_conserva_sin_razon_social_ni_firmante(
        PapelActivo papel, bool empresaEnElAmbito, bool seNombra)
    {
        var escenario = EscenarioListadoTce();
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        var tec = ContratoConTenantTec(escenario, cliente.Id, contratista);
        var acusadoEn = DateTime.UtcNow.AddHours(-2);
        escenario.Informacion.Acuses.Add(Acuse(escenario.VersionId, tec, acusadoEn, tenantOrigenId: Guid.NewGuid()));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [cliente.Id],
            centroIdsVisibles: [_centro.Id], empresaIdsVisibles: empresaEnElAmbito ? [contratista.Id] : [Guid.NewGuid()]);

        var fila = (await ListarTceAsync(escenario, cartera, papel)).Should().ContainSingle()
            .Which.Empresas.Should().ContainSingle().Subject;

        fila.Should().Be(seNombra
            ? new AcuseEmpresaContratistaDto(tec, "Montajes Moncayo S.L.", true, acusadoEn, "Ana Pérez", "Gerente", true)
            : new AcuseEmpresaContratistaDto(tec, null, true, acusadoEn, null, null, true));
    }

    [Fact]
    public async Task La_Empresa_contratista_de_un_contrato_de_otro_Cliente_empresarial_conserva_la_fila_sin_razon_social_ni_firmante()
    {
        var escenario = EscenarioListadoTce();
        var visible = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
        var tecVisible = ContratoConTenantTec(escenario, visible.Id, new Empresa("Montajes Moncayo S.L.", "B10380194"));
        var tecDeOtroCliente = ContratoConTenantTec(escenario, otroCliente.Id, new Empresa("Instalaciones Ebro S.L.", "B10380202"));
        // Un acuse sin ninguna Participación legible en el Centro (p. ej., su contrato se canceló y se dio de baja): no hay contrato
        // visible que justifique al firmante, tampoco con acceso total.
        var tecSinParticipacion = Guid.NewGuid();
        var acusadoEn = DateTime.UtcNow.AddHours(-2);
        foreach (var tec in new[] { tecVisible, tecDeOtroCliente, tecSinParticipacion })
            escenario.Informacion.Acuses.Add(Acuse(escenario.VersionId, tec, acusadoEn));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [visible.Id], centroIdsVisibles: [_centro.Id]);

        // Con papel Inbound (basta el contrato visible) y con el de origen y las dos Empresas en el ámbito de lectura.
        foreach (var (papel, alcance) in new[]
        {
            (PapelActivo.Inbound, cartera),
            (PapelActivo.TenantDeOrigen, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [visible.Id],
                centroIdsVisibles: [_centro.Id], empresaIdsVisibles: escenario.Empresas.ListaEmpresas.Select(e => e.Id).ToList())),
        })
        {
            (await ListarTceAsync(escenario, alcance, papel)).Should().ContainSingle().Which.Empresas.Should().BeEquivalentTo(new[]
            {
                new AcuseEmpresaContratistaDto(tecVisible, "Montajes Moncayo S.L.", true, acusadoEn, "Ana Pérez", "Gerente", false),
                new AcuseEmpresaContratistaDto(tecDeOtroCliente, null, true, acusadoEn, null, null, false),
                new AcuseEmpresaContratistaDto(tecSinParticipacion, null, false, acusadoEn, null, null, false),
            }, $"con el papel {papel}");
        }

        // Con acceso total se nombran las dos Empresas contratistas, pero el acuse sin Participación legible conserva la fila sin
        // firmante: una sola regla, sin excepción para el acceso total (revisión Codex de la #520, ronda 1, MEDIA 1).
        foreach (var papel in new[] { PapelActivo.TenantDeOrigen, PapelActivo.Inbound })
        {
            (await ListarTceAsync(escenario, new AlcanceDatosServiceFalso(), papel)).Should().ContainSingle()
                .Which.Empresas.Should().BeEquivalentTo(new[]
                {
                    new AcuseEmpresaContratistaDto(tecVisible, "Montajes Moncayo S.L.", true, acusadoEn, "Ana Pérez", "Gerente", false),
                    new AcuseEmpresaContratistaDto(tecDeOtroCliente, "Instalaciones Ebro S.L.", true, acusadoEn, "Ana Pérez", "Gerente", false),
                    new AcuseEmpresaContratistaDto(tecSinParticipacion, null, false, acusadoEn, null, null, false),
                }, $"con acceso total y el papel {papel}");
        }
    }

    /// <summary>
    /// Revisión Codex de la #520, ronda 1 (BAJA): un mismo Tenant TEC con una Participación en un contrato visible y otra en uno
    /// oculto. La razón social y el firmante salen de la visible aunque no esté vigente; si se espera su acuse lo decide la
    /// vigente, aunque esté en el contrato oculto. Sin la visible, la fila se conserva sin nombre ni firmante.
    /// </summary>
    [Theory]
    [InlineData(PapelActivo.Inbound)]
    [InlineData(PapelActivo.TenantDeOrigen)]
    public async Task Con_Participaciones_visibles_y_ocultas_del_mismo_Tenant_TEC_el_nombre_sale_de_la_visible_y_la_expectativa_de_todas(
        PapelActivo papel)
    {
        var escenario = EscenarioListadoTce();
        var visible = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
        var moncayo = new Empresa("Montajes Moncayo S.L.", "B10380194");
        var ebro = new Empresa("Instalaciones Ebro S.L.", "B10380202");
        // La visible empieza dentro de cinco días (presentable, no vigente); la oculta es la vigente que hace esperar el acuse.
        var tec = ContratoConTenantTec(escenario, visible.Id, moncayo, desdeDias: 5);
        ContratoConTenantTec(escenario, otroCliente.Id, ebro, tec: tec);
        var acusadoEn = DateTime.UtcNow.AddHours(-2);
        escenario.Informacion.Acuses.Add(Acuse(escenario.VersionId, tec, acusadoEn));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [visible.Id],
            centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [moncayo.Id, ebro.Id]);

        (await ListarTceAsync(escenario, cartera, papel)).Should().ContainSingle().Which.Empresas.Should().Equal(
            new AcuseEmpresaContratistaDto(tec, "Montajes Moncayo S.L.", true, acusadoEn, "Ana Pérez", "Gerente", false));

        // Sin la Participación visible (ahora el contrato de Moncayo es de otro Cliente empresarial), nada la nombra.
        var soloOtro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()],
            centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [moncayo.Id, ebro.Id]);
        (await ListarTceAsync(escenario, soloOtro, papel)).Should().ContainSingle().Which.Empresas.Should().Equal(
            new AcuseEmpresaContratistaDto(tec, null, true, acusadoEn, null, null, false));
    }

    /// <summary>
    /// Revisión Codex de la #520, ronda 1 (BAJA): una fila oculta que todavía no ha acusado se conserva como esperada, sin
    /// razón social y sin firmante ni fecha de acuse.
    /// </summary>
    [Theory]
    [InlineData(PapelActivo.Inbound)]
    [InlineData(PapelActivo.TenantDeOrigen)]
    public async Task Una_fila_oculta_sin_acuse_se_conserva_como_esperada_sin_nombre(PapelActivo papel)
    {
        var escenario = EscenarioListadoTce();
        var visible = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
        var tecVisible = ContratoConTenantTec(escenario, visible.Id, new Empresa("Montajes Moncayo S.L.", "B10380194"));
        var tecOculto = ContratoConTenantTec(escenario, otroCliente.Id, new Empresa("Instalaciones Ebro S.L.", "B10380202"));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [visible.Id],
            centroIdsVisibles: [_centro.Id], empresaIdsVisibles: escenario.Empresas.ListaEmpresas.Select(e => e.Id).ToList());

        (await ListarTceAsync(escenario, cartera, papel)).Should().ContainSingle().Which.Empresas.Should().BeEquivalentTo(new[]
        {
            new AcuseEmpresaContratistaDto(tecVisible, "Montajes Moncayo S.L.", true, null, null, null, false),
            new AcuseEmpresaContratistaDto(tecOculto, null, true, null, null, null, false),
        });
    }

    /// <summary>
    /// Q25 (DECISION_LOG Q25, opción B) con la forma que le da el alcance: el Gestor CAE con papel Inbound y Asignación de
    /// Operación sin Asignación de Cartera no tiene acceso total, ve una lista explícita con todos los Clientes empresariales y
    /// su ámbito de lectura de Empresas (la cartera Outbound) no contiene la Empresa contraparte. Con papel Inbound basta el
    /// contrato visible: se nombra la Empresa contratista; el acuse sin Participación legible sale sin firmante. La autorización
    /// real (<c>AlcanceDatosService</c>, en Infrastructure) no está al alcance de este arnés: el Tenant entero de Q25 lo prueba
    /// <c>AlcanceConPapelInboundTests</c> en Web.Tests y la lista de Clientes empresariales necesita PostgreSQL.
    /// </summary>
    [Fact]
    public async Task Con_la_forma_de_alcance_de_Q25_se_nombra_por_contrato_visible_sin_ambito_de_Empresas()
    {
        var escenario = EscenarioListadoTce();
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
        var tecMoncayo = ContratoConTenantTec(escenario, cliente.Id, new Empresa("Montajes Moncayo S.L.", "B10380194"));
        var tecEbro = ContratoConTenantTec(escenario, otroCliente.Id, new Empresa("Instalaciones Ebro S.L.", "B10380202"));
        var tecSinParticipacion = Guid.NewGuid();
        var acusadoEn = DateTime.UtcNow.AddHours(-2);
        foreach (var tec in new[] { tecMoncayo, tecSinParticipacion })
            escenario.Informacion.Acuses.Add(Acuse(escenario.VersionId, tec, acusadoEn, tenantOrigenId: Guid.NewGuid()));
        var q25 = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [cliente.Id, otroCliente.Id],
            centroIdsVisibles: [_centro.Id], empresaIdsVisibles: []);

        (await ListarTceAsync(escenario, q25, PapelActivo.Inbound)).Should().ContainSingle().Which.Empresas.Should().BeEquivalentTo(new[]
        {
            new AcuseEmpresaContratistaDto(tecMoncayo, "Montajes Moncayo S.L.", true, acusadoEn, "Ana Pérez", "Gerente", true),
            new AcuseEmpresaContratistaDto(tecEbro, "Instalaciones Ebro S.L.", true, null, null, null, false),
            new AcuseEmpresaContratistaDto(tecSinParticipacion, null, false, acusadoEn, null, null, true),
        });
    }

    private sealed record EscenarioListado(
        InformacionCentroQueryContextFalso Informacion, ContratosAccesoQueryContextFalso Contratos, EmpresasQueryContextFalso Empresas,
        Guid VersionId);

    private EscenarioListado EscenarioListadoTce(DateTime? publicadaEnUtc = null)
    {
        var documento = TenantDeEntidad.Fijar(DocumentoInformacionCentro.Publicar(_centro.Id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Firmado, new VersionInformacionCentro.ArchivoPublicado($"{_tce:N}/v1.pdf", "v1.pdf", new string('a', 64)),
            _usuario, publicadaEnUtc ?? DateTime.UtcNow, DiaDeNegocio.Hoy()), _tce);
        var informacion = new InformacionCentroQueryContextFalso();
        informacion.Documentos.Add(documento);
        informacion.Versiones.AddRange(documento.Versiones);
        return new EscenarioListado(informacion, new ContratosAccesoQueryContextFalso(), new EmpresasQueryContextFalso(),
            documento.Versiones.Single().Id);
    }

    /// <summary>
    /// Un contrato de acceso del Centro, del Cliente empresarial dado, que empieza a los <paramref name="desdeDias"/> días de hoy
    /// (vigente por defecto), con el Tenant TEC dado o uno nuevo; devuelve ese Tenant.
    /// </summary>
    private Guid ContratoConTenantTec(EscenarioListado escenario, Guid clienteEmpresarialId, Empresa contratista, Guid? tec = null,
        int desdeDias = -10)
    {
        var tenant = tec ?? Guid.NewGuid();
        var contrato = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(clienteEmpresarialId, _centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(desdeDias), null, null), _tce);
        contrato.VincularTenantContratista(tenant);
        escenario.Contratos.ListaContratos.Add(contrato);
        escenario.Empresas.ListaEmpresas.Add(contratista);
        return tenant;
    }

    // El acuse lo escribe la función definer del Tenant TEC; el dominio no tiene constructor público.
    private static AcuseInformacionCentro Acuse(Guid versionId, Guid tenantContratistaId, DateTime acusadoEnUtc, Guid? tenantOrigenId = null)
    {
        var acuse = (AcuseInformacionCentro)Activator.CreateInstance(typeof(AcuseInformacionCentro), nonPublic: true)!;
        void Fijar(string propiedad, object? valor) => typeof(AcuseInformacionCentro).GetProperty(propiedad)!.SetValue(acuse, valor);
        Fijar(nameof(AcuseInformacionCentro.VersionId), versionId);
        Fijar(nameof(AcuseInformacionCentro.TenantContratistaId), tenantContratistaId);
        Fijar(nameof(AcuseInformacionCentro.TenantOrigenId), tenantOrigenId);
        Fijar(nameof(AcuseInformacionCentro.Modalidad), ModalidadAcuseInformacion.Firmado);
        Fijar(nameof(AcuseInformacionCentro.FirmanteNombre), "Ana Pérez");
        Fijar(nameof(AcuseInformacionCentro.FirmanteCargo), "Gerente");
        Fijar(nameof(AcuseInformacionCentro.AcusadoEnUtc), acusadoEnUtc);
        return acuse;
    }

    private Task<IReadOnlyList<InformacionCentroDto>> ListarTceAsync(EscenarioListado escenario, IAlcanceDatosService alcance, PapelActivo papel) =>
        new ObtenerInformacionCentroQueryHandler(new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound), alcance, escenario.Informacion,
                _centros, escenario.Contratos, escenario.Empresas, new LineasFalsas([LineaInbound(_tce)]), new UsuarioConPapel(papel),
                TimeProvider.System)
            .Handle(new ObtenerInformacionCentroQuery(_centro.Id), CancellationToken.None);

    private sealed class UsuarioConPapel(PapelActivo papel, string? rol = null, Guid? actor = null, Guid? origen = null)
        : CurrentUserServiceFalso(actor, rol, origen), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, Administrador, true)]
    [InlineData(PapelActivo.Outbound, Administrador, true)]
    [InlineData(PapelActivo.Inbound, Administrador, false)]
    [InlineData(PapelActivo.TenantDeOrigen, "Consulta", false)]
    public async Task El_acuse_exige_ParticipanteTec_segun_el_papel_y_el_rol_efectivo(
        PapelActivo papel, string rol, bool autorizado)
    {
        var origen = Guid.NewGuid();
        var usuario = new UsuarioConPapel(papel, rol, _usuario, origen);
        var lector = new LectorFalso();
        lector.Cuentas.Con(_usuario, origen);
        var version = Guid.NewGuid();
        var resultado = await new AcusarInformacionCentroCommandHandler(new AutorizacionInbound(usuario), usuario, lector)
            .Handle(new AcusarInformacionCentroCommand(version, "Ana", "Gerente"), CancellationToken.None);

        resultado.EsExitoso.Should().Be(autorizado);
        if (autorizado)
            lector.Acuses.Should().Equal((version, "Ana", "Gerente"));
        else
        {
            resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
            lector.Llamadas.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_acuse_exige_identificadores_no_vacios_del_actor_y_del_Tenant_de_origen(bool actorVacio)
    {
        var actor = actorVacio ? Guid.Empty : _usuario;
        var origen = actorVacio ? Guid.NewGuid() : Guid.Empty;
        var usuario = new UsuarioConPapel(PapelActivo.Outbound, Administrador, actor, origen);
        var lector = new LectorFalso();
        lector.Cuentas.Con(actor, origen);

        var resultado = await new AcusarInformacionCentroCommandHandler(new AutorizacionInbound(usuario), usuario, lector)
            .Handle(new(Guid.NewGuid(), "Ana", "Gerente"), default);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        lector.Cuentas.Consultas.Should().Be(0);
        lector.Acuses.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cuenta_administradora_debe_seguir_correspondiendo_al_actor_y_al_Tenant_de_origen(bool cambiaActor)
    {
        var origen = Guid.NewGuid();
        var cuentas = new AdministradoresDelTenantFalsos().Con(_usuario, origen);
        var usuario = new UsuarioConPapel(PapelActivo.Outbound, Administrador,
            cambiaActor ? Guid.NewGuid() : _usuario, cambiaActor ? origen : Guid.NewGuid());

        var autorizado = await AutorizacionLecturaAutoridad.SigueSiendoAdministradorAsync(
            usuario, cuentas, _usuario, origen, default);

        autorizado.Should().BeFalse();
        cuentas.Consultas.Should().Be(0);
    }

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen)]
    [InlineData(PapelActivo.Outbound)]
    public async Task Una_cuenta_retirada_tras_listar_no_acusa_aunque_conserve_el_rol_de_sesion(PapelActivo papel)
    {
        var origen = Guid.NewGuid();
        var usuario = new UsuarioConPapel(papel, Administrador, _usuario, origen);
        var puerta = new AutorizacionInbound(usuario);
        var lector = new LectorFalso();
        lector.Cuentas.Con(_usuario, origen);
        await new ObtenerInformacionCentroTecQueryHandler(puerta, usuario, lector).Handle(new(), default);
        lector.Llamadas.Should().Be(1);

        lector.Cuentas.Retirar(_usuario, origen);
        var resultado = await new AcusarInformacionCentroCommandHandler(puerta, usuario, lector)
            .Handle(new(Guid.NewGuid(), null, null), default);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        lector.Cuentas.Consultas.Should().Be(1);
        lector.Acuses.Should().BeEmpty();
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
        var origen = Guid.NewGuid();
        var usuario = new CurrentUserServiceFalso(_usuario, Administrador, origen);
        lector.Cuentas.Con(_usuario, origen);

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
        foreach (var fallo in new Exception[] { new DirectoryNotFoundException(), new UnauthorizedAccessException() })
        {
            (await Handler(new LectorFalso { Archivo = archivo with { HuellaSha256 = Huella(Pdf) } }, new AlmacenInformacionFalso(null) { Fallo = fallo })
                .Handle(new DescargarInformacionCentroTecQuery(Guid.NewGuid()), CancellationToken.None)).Should().BeNull("el almacén no llega a abrirlo");
        }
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

    [Theory]
    [InlineData("\t", "Gerente")]
    [InlineData("Ana", "\r\n")]
    [InlineData(" \u00a0\u2003", "Gerente")]
    [InlineData("Ana", "\u202f")]
    [InlineData("\u200B", "Gerente")]
    [InlineData("Ana", "\u2060")]
    [InlineData("\uFEFF", "Gerente")]
    [InlineData("Ana", "...")]
    [InlineData(null, "Gerente")]
    [InlineData("Ana", "")]
    public async Task El_acuse_rechaza_el_firmante_incompleto_o_en_blanco_antes_de_escribir(string? nombre, string? cargo)
    {
        var comando = new AcusarInformacionCentroCommand(Guid.NewGuid(), nombre, cargo);
        new AcusarInformacionCentroCommandValidator().Validate(comando).IsValid.Should().BeFalse();

        var usuario = new UsuarioConPapel(PapelActivo.TenantDeOrigen, Administrador);
        var lector = new LectorFalso();
        var resultado = await new AcusarInformacionCentroCommandHandler(new AutorizacionInbound(usuario), usuario, lector)
            .Handle(comando, CancellationToken.None);

        resultado.Error.Should().Be(InformacionCentroErrores.FaltaFirmante);
        lector.Llamadas.Should().Be(0);
    }

    [Fact]
    public void El_acuse_admite_Leido_sin_firmante_y_rechaza_un_firmante_demasiado_largo()
    {
        var validador = new AcusarInformacionCentroCommandValidator();

        validador.Validate(new AcusarInformacionCentroCommand(Guid.NewGuid(), null, null)).IsValid.Should().BeTrue(
            "en la modalidad Leído no firma nadie; la función decide según la modalidad");
        validador.Validate(new AcusarInformacionCentroCommand(Guid.NewGuid(), "Ana", "Gerente")).IsValid.Should().BeTrue();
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

        /// <summary>Lo que responde la base a la compensación; por defecto, que no (el alta falló entera).</summary>
        public bool? VersionGuardada { get; set; } = false;
        public Exception? ExcepcionAlComprobar { get; set; }
        public List<Guid> Comprobadas { get; } = [];
        public List<Guid> CentrosComprobados { get; } = [];

        public Task<DocumentoInformacionCentro?> ObtenerConVersionesAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Documentos.FirstOrDefault(d => d.Id == id));

        public Task<bool?> VersionGuardadaAsync(Guid versionId, Guid centroId, CancellationToken cancellationToken = default)
        {
            Comprobadas.Add(versionId);
            CentrosComprobados.Add(centroId);
            return ExcepcionAlComprobar is { } fallo ? Task.FromException<bool?>(fallo) : Task.FromResult(VersionGuardada);
        }

        public void Agregar(DocumentoInformacionCentro documento) => Documentos.Add(documento);
    }

    private sealed class InformacionCentroQueryContextFalso : IInformacionCentroQueryContext
    {
        public List<DocumentoInformacionCentro> Documentos { get; } = [];
        public List<VersionInformacionCentro> Versiones { get; } = [];
        public List<AcuseInformacionCentro> Acuses { get; } = [];

        public Action? AlLeerDocumento { get; set; }
        public IQueryable<DocumentoInformacionCentro> DocumentosInformacionCentro =>
            new ConsultaConIdentidad<DocumentoInformacionCentro>(Documentos.AsQueryable(), fila =>
            {
                AlLeerDocumento?.Invoke();
                return fila;
            });
        public IQueryable<VersionInformacionCentro> VersionesInformacionCentro => new TestAsyncQueryable<VersionInformacionCentro>(Versiones.AsQueryable());
        public IQueryable<AcuseInformacionCentro> AcusesInformacionCentro => new TestAsyncQueryable<AcuseInformacionCentro>(Acuses.AsQueryable());
    }

    private sealed class LectorFalso : ILectorInformacionCentroTec, IAdministradorDelTenantPropietario
    {
        public AdministradoresDelTenantFalsos Cuentas { get; } = new();

        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
            => Cuentas.EsAdministradorEnBaseAsync(usuarioId, tenantId, cancellationToken);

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

    /// <summary>Con contenido null, lanza <see cref="Fallo"/>: si no se dice otro, el del almacén real sin el archivo.</summary>
    private sealed class AlmacenInformacionFalso(byte[]? contenido) : IAlmacenInformacionCentroInbound
    {
        public List<ArchivoInformacionCentroDto> Aperturas { get; } = [];
        public List<FlujoQueAvisa> Abiertos { get; } = [];
        public bool Posicionable { get; init; } = true;
        public Exception Fallo { get; init; } = new FileNotFoundException("No encontramos el archivo solicitado.");

        public Task<Stream> AbrirAsync(ArchivoInformacionCentroDto archivo, CancellationToken cancellationToken = default)
        {
            Aperturas.Add(archivo);
            if (contenido is null)
                throw Fallo;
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
