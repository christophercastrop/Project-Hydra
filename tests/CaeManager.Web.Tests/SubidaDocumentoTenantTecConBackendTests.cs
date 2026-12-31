using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El adaptador de la subida del Tenant TEC (demo Inbound, P2): busca la clave por tipo del requerimiento en la lectura, guarda el
/// archivo como un PDF y manda <see cref="SubirDocumentoRequerimientoTecCommand"/>; la pantalla, con los dos adaptadores
/// reales, sube y vuelve a leer el estado. Lo que el comando revalida lo prueban sus tests de Application. Datos ficticios.
/// </summary>
public sealed class SubidaDocumentoTenantTecConBackendTests : BunitContext
{
    private const string CorreoPersonal = "persona@ejemplo.test";
    private static readonly Guid ContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    public SubidaDocumentoTenantTecConBackendTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        // El aviso de contrato nuevo ya no lo monta Requerimientos sino el Inicio (ComponenteDeInicio); el sustituto sin backend queda registrado por si una prueba lo resuelve.
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
    }

    private static RequerimientoTecDto Fila(string tipo, string sujetoNombre, bool conDocumento = false) =>
        new(Guid.NewGuid(), ContratoId, Guid.NewGuid(), SujetoRequerimientoTec.Trabajador, Guid.NewGuid(), "Logística Delta Sur",
            "Logística Delta Sur S.A.", "Planta Zaragoza Norte", tipo, "Certificado vigente",
            [new NivelRequerimientoTecDto(Guid.NewGuid(), "DeCentro", "GeneralTec"), new NivelRequerimientoTecDto(Guid.NewGuid(), "PorActividad", "GeneralTec")],
            true, "Montajes Moncayo S.L.",
            sujetoNombre, conDocumento ? EstadoRequerimientoTecSinVeredicto.PendienteDeValidar : EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
            conDocumento ? EstadoDocumento.Vigente : null, null, conDocumento ? 1 : 0, false)
        {
            AdmiteSubida = true,
        };

    /// <summary>La lectura y el comando: al recibir una subida con éxito, la fila de esa clave pasa a «Pendiente de validar».</summary>
    private sealed class MediadorDePrueba(List<RequerimientoTecDto> filas, Result<Guid>? respuesta = null) : IMediator
    {
        public List<SubirDocumentoRequerimientoTecCommand> Subidas { get; } = [];


        public int Consultas { get; private set; }

        public bool ConVeredictosEsperado { get; init; }
        public EstadoLecturaTenantTce? Lectura { get; init; }

        /// <summary>El comando lanza en vez de responder (un fallo fuera del <see cref="Result"/>).</summary>
        public Exception? ExcepcionAlSubir { get; init; }

        /// <summary>La lectura número N (empezando en 1) lanza.</summary>
        public int? ConsultaQueFalla { get; init; }

        /// <summary>Desde que se asigna, la lectura deniega como la real: solo avisa a quien pide <c>AvisarSinPermiso</c>.</summary>
        public bool SinPermisoDeLectura { get; set; }

        /// <summary>El permiso se retira justo después de guardar el documento.</summary>
        public bool SinPermisoTrasSubir { get; init; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            switch (request)
            {
                case ObtenerQuienLeeQuery:
                    return Lectura is { } estado
                        ? (TResponse)(object)LecturaParaEntregaTec.Panorama(filas.Single().ContratoAccesoId, estado)
                        : throw new InvalidOperationException("Fallo de lectura");
                case ObtenerRequerimientosTecQuery consulta:
                    if (Subidas.Count == 0)
                        consulta.ConVeredictos.Should().Be(ConVeredictosEsperado, "antes del comando basta la aplicabilidad");
                    Consultas++;
                    if (Consultas == ConsultaQueFalla)
                        throw new InvalidOperationException($"La lectura de prueba falla para {CorreoPersonal}.");
                    if (SinPermisoDeLectura)
                        return consulta.AvisarSinPermiso
                            ? throw new AccesoListadoDenegadoException()
                            : (TResponse)(object)new List<RequerimientoTecDto>();
                    // Como la lectura real: sin veredictos no se sabe que un original de baja sigue aceptado.
                    return (TResponse)(object)filas.Select(f => consulta.ConVeredictos || f.DocumentosVigentes > 0
                        ? f : f with { Veredicto = null, EstadoDocumento = null }).ToList();
                case SubirDocumentoRequerimientoTecCommand subida:
                    Subidas.Add(subida);
                    if (ExcepcionAlSubir is not null)
                        throw ExcepcionAlSubir;
                    var resultado = respuesta ?? Result.Exito(Guid.NewGuid());
                    if (resultado.EsExitoso)
                    {
                        var i = filas.FindIndex(f => f.ContratoAccesoId == subida.ContratoAccesoId && f.TipoDocumentoId == subida.TipoDocumentoId
                                                     && f.Sujeto == subida.Sujeto && f.SujetoId == subida.SujetoId);
                        filas[i] = filas[i] with
                        {
                            Estado = EstadoRequerimientoTecSinVeredicto.PendienteDeValidar,
                            EstadoDocumento = EstadoDocumento.Vigente,
                            DocumentosVigentes = 1,
                        };
                        SinPermisoDeLectura |= SinPermisoTrasSubir;
                    }

                    return (TResponse)(object)resultado;
                default:
                    throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class AlmacenEnMemoria : IFileStorageService
    {
        public Dictionary<string, byte[]> Guardados { get; } = [];

        public List<string> Eliminados { get; } = [];

        public bool FallaAlGuardar { get; init; }
        public int IntentosDeGuardado { get; private set; }

        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            using var memoria = new MemoryStream();
            IntentosDeGuardado++;
            await contenido.CopyToAsync(memoria, cancellationToken);
            if (FallaAlGuardar)
                throw new IOException(CorreoPersonal);
            var clave = $"clave-{Guardados.Count + 1}-{nombreArchivoOriginal}";
            Guardados[clave] = memoria.ToArray();
            return clave;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(Guardados[identificador]));

        public bool FallaAlEliminar { get; init; }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Eliminados.Add(identificador);
            return FallaAlEliminar ? throw new IOException($"El almacenamiento de prueba no borra para {CorreoPersonal}.") : Task.CompletedTask;
        }
    }

    private sealed class LecturaInterrumpida(byte[] contenido, CancellationTokenSource fuente) : MemoryStream(contenido)
    {
        public int BytesLeidos { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var leidos = await base.ReadAsync(buffer[..(buffer.Length / 2)], cancellationToken);
            BytesLeidos += leidos;
            fuente.Cancel();
            return leidos;
        }
    }

    private sealed class ConversorQueNadieDebeTocar : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Un PDF no pasa por el conversor de Word.");
    }

    private sealed class ConversorDePrueba(Exception? fallo = null) : IConversorWordPdfService
    {
        public Task<byte[]> ConvertirAPdfAsync(byte[] contenidoDocx, CancellationToken cancellationToken = default) =>
            fallo is null ? Task.FromResult(PdfDeUnaPagina(180)) : throw fallo;
    }

    private static byte[] Word()
    {
        using var memoria = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(memoria, System.IO.Compression.ZipArchiveMode.Create))
        {
            foreach (var nombre in new[] { "[Content_Types].xml", "word/document.xml" })
            {
                using var entrada = zip.CreateEntry(nombre).Open();
                entrada.Write("<documento/>"u8);
            }
        }
        return memoria.ToArray();
    }

    private static IPresupuestoMemoriaDocumentos Presupuesto() =>
        new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);

    private static byte[] PdfDeUnaPagina(int giro = 0)
    {
        using var documento = new PdfSharp.Pdf.PdfDocument();
        documento.AddPage().Rotate = giro;
        using var memoria = new MemoryStream();
        documento.Save(memoria);
        return memoria.ToArray();
    }

    private SubidaDocumentoTenantTecConBackend Adaptador(
        MediadorDePrueba mediador, AlmacenEnMemoria almacen, ILogger<SubidaDocumentoTenantTecConBackend>? registro = null,
        IConversorWordPdfService? conversor = null) =>
        new(mediador, almacen, conversor ?? new ConversorQueNadieDebeTocar(), CombinadorPdfDePrueba.Real(), Presupuesto(),
            registro ?? NullLogger<SubidaDocumentoTenantTecConBackend>.Instance,
            Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

    private static readonly DateOnly Emision = new(2026, 11, 10);

    private static SolicitudSubidaTec Solicitud(Guid requerimientoId, byte[] contenido, string nombre = "formacion.pdf", DateOnly? emision = null) =>
        new(requerimientoId, [Archivo(nombre, contenido)], emision ?? Emision, null, "Curso de 2026");

    private static ArchivoSubidaTec Archivo(string nombre, byte[] contenido) =>
        new(nombre, contenido.Length, _ => new MemoryStream(contenido));

    [Fact]
    public async Task Dos_archivos_se_guardan_en_orden_en_un_solo_PDF_con_un_comando_y_un_siguiente_pendiente()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var otra = Fila("Entrega de EPI", "Marta Ruiz");
        var mediador = new MediadorDePrueba([fila, otra]);
        var almacen = new AlmacenEnMemoria();
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("z.pdf", PdfDeUnaPagina(90)), Archivo("a.pdf", PdfDeUnaPagina(180))], Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        respuesta.SiguientePendienteId.Should().Be(otra.Id);
        var comando = mediador.Subidas.Should().ContainSingle().Which;
        comando.SujetoId.Should().Be(fila.SujetoId);
        almacen.Guardados.Should().ContainSingle();
        using var flujo = new MemoryStream(almacen.Guardados[comando.ArchivoUrl]);
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(flujo, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        pdf.PageCount.Should().Be(2);
        pdf.Pages[0].Rotate.Should().Be(90);
        pdf.Pages[1].Rotate.Should().Be(180);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Formación en altura")]
    public async Task La_subida_dice_al_comando_si_actualiza_el_documento_equivalente(string? documentoQueCubre)
    {
        var fila = Fila("Curso de trabajos en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);

        await Adaptador(mediador, new AlmacenEnMemoria()).SubirAsync(
            Solicitud(fila.Id, PdfDeUnaPagina()) with { DocumentoQueCubre = documentoQueCubre });

        var comando = mediador.Subidas.Should().ContainSingle().Which;
        comando.TipoDocumentoId.Should().Be(fila.TipoDocumentoId, "la clave sigue siendo la del requerimiento");
        comando.TipoEquivalenteNombre.Should().Be(documentoQueCubre);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_rechazo_del_tipo_equivalente_identifica_el_documento_que_se_intento_subir(bool nombreNoValido)
    {
        var fila = Fila("Curso de trabajos en altura", "Luis Gómez Ara");
        const string equivalente = "Formación en altura";
        var error = nombreNoValido
            ? SubirDocumentoRequerimientoTecErrores.NombrePedidoNoValido(equivalente)
            : SubirDocumentoRequerimientoTecErrores.TipoSinCorrespondencia(equivalente, 0);
        var mediador = new MediadorDePrueba([fila], Result.Fallo<Guid>(error));

        var respuesta = await Adaptador(mediador, new AlmacenEnMemoria()).SubirAsync(
            Solicitud(fila.Id, PdfDeUnaPagina()) with { DocumentoQueCubre = equivalente });

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain(equivalente).And.NotContain(fila.TipoDocumentoNombre);
    }

    [Fact]
    public async Task El_siguiente_pendiente_no_es_uno_que_ya_cubre_un_equivalente()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var cubierta = Fila("Curso de trabajos en altura", "Marta Ruiz") with { TipoQueCubreNombre = "Formación en altura" };
        var otra = Fila("Entrega de EPI", "Marta Ruiz");

        var respuesta = await Adaptador(new MediadorDePrueba([fila, cubierta, otra]), new AlmacenEnMemoria())
            .SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.SiguientePendienteId.Should().Be(otra.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_subida_admite_la_clave_de_propietario_y_senala_el_archivo_si_exige_clave_de_apertura(bool exigeApertura)
    {
        using var documento = new PdfSharp.Pdf.PdfDocument();
        documento.AddPage().Rotate = 180;
        documento.SecuritySettings.OwnerPassword = "propietario";
        if (exigeApertura)
            documento.SecuritySettings.UserPassword = "apertura";
        using var flujo = new MemoryStream();
        documento.Save(flujo);

        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", PdfDeUnaPagina(90)), Archivo("dos.pdf", flujo.ToArray())], Emision, null, null);
        var respuesta = await Adaptador(mediador, almacen).SubirAsync(solicitud);

        if (exigeApertura)
        {
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
            respuesta.Mensaje.Should().Contain("2 (dos.pdf)").And.Contain("incorporar al PDF");
            almacen.IntentosDeGuardado.Should().Be(0);
            mediador.Subidas.Should().BeEmpty();
            return;
        }

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        var comando = mediador.Subidas.Should().ContainSingle().Which;
        using var unido = new MemoryStream(almacen.Guardados[comando.ArchivoUrl]);
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(unido, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        pdf.PageCount.Should().Be(2);
        pdf.Pages[0].Rotate.Should().Be(90);
        pdf.Pages[1].Rotate.Should().Be(180);
    }

    [Fact]
    public async Task Al_unir_un_PDF_con_firma_avisa_sin_guardar_y_solo_lo_confirma_la_solicitud_que_trae_ese_aviso()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var otraFila = Fila("Otra formación", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila, otraFila]);
        var almacen = new AlmacenEnMemoria();
        var adaptador = Adaptador(mediador, almacen);
        var certificado = Archivo("certificado.pdf", HerramientasPdf.UnionSobrePdfRealTests.ConCampoDeFirma(PdfDeUnaPagina()));
        var anexo = Archivo("anexo.pdf", PdfDeUnaPagina(90));
        var solicitud = new SolicitudSubidaTec(fila.Id, [certificado, anexo], Emision, null, null);

        var primera = await adaptador.SubirAsync(solicitud);

        primera.Resultado.Should().Be(ResultadoSubidaTec.Error);
        primera.Mensaje.Should().Contain("«certificado.pdf»").And.NotContain("anexo.pdf").And.Contain("vuelve a pulsar «Subir documento»");
        primera.ConfirmacionUnion.Should().NotBeNullOrEmpty();

        // Sin el aviso confirmado, o confirmado para otra unión, se vuelve a avisar aunque sea la misma sesión.
        foreach (var (caso, otra) in new (string, SolicitudSubidaTec)[]
        {
            ("sin confirmar", solicitud),
            ("otro archivo", solicitud with { Archivos = [certificado, Archivo("anexo.pdf", PdfDeUnaPagina(180))], ConfirmacionUnion = primera.ConfirmacionUnion }),
            ("otro orden", solicitud with { Archivos = [anexo, certificado], ConfirmacionUnion = primera.ConfirmacionUnion }),
            ("un archivo más", solicitud with { Archivos = [certificado, anexo, anexo], ConfirmacionUnion = primera.ConfirmacionUnion }),
            ("otro requerimiento", solicitud with { RequerimientoId = otraFila.Id, ConfirmacionUnion = primera.ConfirmacionUnion }),
        })
        {
            var respuesta = await adaptador.SubirAsync(otra);
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error, caso);
            respuesta.ConfirmacionUnion.Should().NotBeNullOrEmpty(caso);
        }
        almacen.IntentosDeGuardado.Should().Be(0);
        mediador.Subidas.Should().BeEmpty();

        var confirmada = await adaptador.SubirAsync(solicitud with { ConfirmacionUnion = primera.ConfirmacionUnion });

        confirmada.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        confirmada.ConfirmacionUnion.Should().BeNull();
        mediador.Subidas.Should().ContainSingle();
        almacen.Guardados.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_unico_PDF_firmado_se_guarda_como_llego_y_si_su_firma_no_se_conserva_avisa_antes()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var almacen = new AlmacenEnMemoria();
        var adaptador = Adaptador(new MediadorDePrueba([fila]), almacen);
        var firmado = HerramientasPdf.PdfFirmadoDePrueba.Crear();
        var declarado = new SolicitudSubidaTec(fila.Id,
            [Archivo("declarado.pdf", HerramientasPdf.UnionSobrePdfRealTests.ConCampoDeFirma(PdfDeUnaPagina()))], Emision, null, null);

        var avisada = await adaptador.SubirAsync(declarado);

        avisada.Resultado.Should().Be(ResultadoSubidaTec.Error);
        avisada.Mensaje.Should().Contain("«declarado.pdf»").And.EndWith("Para subirlo igualmente, vuelve a pulsar «Subir documento».");
        almacen.IntentosDeGuardado.Should().Be(0);
        (await adaptador.SubirAsync(declarado with { ConfirmacionUnion = avisada.ConfirmacionUnion })).Resultado.Should().Be(ResultadoSubidaTec.Subido);

        almacen.Guardados.Clear();
        (await adaptador.SubirAsync(new SolicitudSubidaTec(fila.Id, [Archivo("certificado.pdf", firmado)], Emision, null, null)))
            .Resultado.Should().Be(ResultadoSubidaTec.Subido);
        almacen.Guardados.Should().ContainSingle().Which.Value.Should().Equal(firmado);
    }

    [Fact]
    public async Task PDF_imagen_y_Word_se_guardan_en_orden_en_un_unico_documento()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var imagen = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", PdfDeUnaPagina(90)), Archivo("foto.png", imagen), Archivo("tres.docx", Word())],
            Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen, conversor: new ConversorDePrueba()).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        var comando = mediador.Subidas.Should().ContainSingle().Which;
        almacen.Guardados.Should().ContainSingle();
        using var flujo = new MemoryStream(almacen.Guardados[comando.ArchivoUrl]);
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(flujo, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        pdf.PageCount.Should().Be(3);
        pdf.Pages[0].Rotate.Should().Be(90);
        pdf.Pages[1].Rotate.Should().Be(0);
        pdf.Pages[2].Rotate.Should().Be(180);
    }

    [Fact]
    public async Task Si_falla_el_guardado_no_se_manda_el_comando_ni_queda_archivo()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria { FallaAlGuardar = true };
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();

        var respuesta = await Adaptador(mediador, almacen, registro).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain("Inténtalo de nuevo");
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle().Which.Contenido.Should().Contain("Diagnostico=IOException");
        almacen.IntentosDeGuardado.Should().Be(1);
        almacen.Guardados.Should().BeEmpty();
        mediador.Subidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelar_a_mitad_de_la_segunda_lectura_no_guarda_ni_registra_un_fallo()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();
        using var fuente = new CancellationTokenSource();
        var pdf = PdfDeUnaPagina();
        using var flujo = new LecturaInterrumpida(pdf, fuente);
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", pdf), new ArchivoSubidaTec("dos.pdf", pdf.Length, _ => flujo)], Emision, null, null);

        var subir = () => Adaptador(mediador, almacen, registro).SubirAsync(solicitud, fuente.Token);

        await subir.Should().ThrowAsync<OperationCanceledException>();
        flujo.BytesLeidos.Should().Be(pdf.Length / 2);
        registro.Entradas.Should().BeEmpty();
        almacen.IntentosDeGuardado.Should().Be(0);
        almacen.Guardados.Should().BeEmpty();
        mediador.Subidas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Un_fallo_transitorio_no_se_atribuye_al_archivo_y_solo_se_registra_el_inesperado(bool ocupado, bool lectura)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();
        const string nombre = "privado.docx";
        Exception fallo = ocupado ? new ConversionWordPdfOcupadaException() : new IOException(nombre);
        var archivo = Archivo(nombre, Word());
        if (lectura)
            archivo = archivo with { Abrir = _ => throw fallo };

        var respuesta = await Adaptador(mediador, almacen, registro, new ConversorDePrueba(fallo))
            .SubirAsync(new SolicitudSubidaTec(fila.Id, [archivo], Emision, null, null));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain(ocupado ? "ocupada" : "Inténtalo de nuevo").And.NotContain(nombre);
        if (ocupado)
            registro.Entradas.Should().BeEmpty();
        else
        {
            registro.DebeEstarLimpioDeDatosPersonales(nombre);
            registro.Entradas.Should().ContainSingle().Which.Contenido.Should()
                .Contain($"RequerimientoId={fila.Id}").And.Contain("Diagnostico=IOException");
        }
        almacen.Guardados.Should().BeEmpty();
        mediador.Subidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_presupuesto_de_memoria_se_pide_esperar_sin_culpar_al_archivo_ni_registrar_error()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();
        var archivo = new ArchivoSubidaTec("privado.pdf", 100, _ => throw new PresupuestoMemoriaAgotadoException());

        var respuesta = await Adaptador(mediador, almacen, registro)
            .SubirAsync(new SolicitudSubidaTec(fila.Id, [archivo], Emision, null, null));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain("servidor está ocupado").And.Contain("Espera").And.NotContain("privado.pdf");
        registro.Entradas.Should().BeEmpty();
        almacen.IntentosDeGuardado.Should().Be(0);
        mediador.Subidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_PDF_al_que_le_faltan_paginas_identifica_el_archivo_y_no_guarda_el_lote()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", PdfDeUnaPagina()), Archivo("dos.pdf", HerramientasPdf.LecturaPdfEnProcesoAparteTests.ConTresPaginas("3 0 R 4 0 R"))],
            Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain("2 (dos.pdf)").And.Contain("le faltan páginas");
        almacen.IntentosDeGuardado.Should().Be(0);
        mediador.Subidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_PNG_truncado_con_cabecera_valida_identifica_el_archivo_y_no_guarda_el_lote()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        // Firma e IHDR de 1 × 1, sin los datos de imagen.
        var truncado = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwC");
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", PdfDeUnaPagina()), Archivo("foto.png", truncado)], Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain("2 (foto.png)").And.Contain("incorporar al PDF");
        almacen.IntentosDeGuardado.Should().Be(0);
        mediador.Subidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Los_datos_invalidos_al_convertir_un_Word_identifican_su_posicion_en_el_lote()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var conversor = new ConversorDePrueba(new InvalidDataException(CorreoPersonal));
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", PdfDeUnaPagina()), Archivo("dos.docx", Word())], Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen, conversor: conversor).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain("2 (dos.docx)").And.Contain("incorporar al PDF").And.NotContain(CorreoPersonal);
        almacen.IntentosDeGuardado.Should().Be(0);
        mediador.Subidas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MotivoFalloConversionWordPdf.Contenido, "incorporar al PDF")]
    [InlineData(MotivoFalloConversionWordPdf.TiempoAgotado, "Prueba a subirlo en PDF")]
    [InlineData(MotivoFalloConversionWordPdf.EjecutableNoDisponible, "Inténtalo de nuevo")]
    public async Task El_rechazo_del_Word_y_el_tiempo_agotado_identifican_el_archivo_y_registran_el_motivo(
        MotivoFalloConversionWordPdf motivo, string aviso)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();
        var conversor = new ConversorDePrueba(new FalloConversionWordPdfException(motivo, CorreoPersonal));
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", PdfDeUnaPagina()), Archivo("dos.docx", Word())], Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen, registro, conversor).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain(aviso).And.NotContain(CorreoPersonal);
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal, "uno.pdf", "dos.docx");
        var entrada = registro.Entradas.Should().ContainSingle().Which;
        if (motivo == MotivoFalloConversionWordPdf.EjecutableNoDisponible)
        {
            respuesta.Mensaje.Should().NotContain("dos.docx");
            entrada.Nivel.Should().Be(LogLevel.Error);
        }
        else
        {
            respuesta.Mensaje.Should().Contain("2 (dos.docx)");
            entrada.Nivel.Should().Be(LogLevel.Warning);
            entrada.Contenido.Should().Contain($"RequerimientoId={fila.Id}").And.Contain($"Motivo={motivo}")
                .And.Contain("Diagnostico=FalloConversionWordPdfException");
        }
        almacen.IntentosDeGuardado.Should().Be(0);
        mediador.Subidas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_comando_recibe_el_original_de_la_solicitud_y_nada_si_la_fila_no_lo_trae(bool conOriginal)
    {
        var original = conOriginal ? new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()) : null;
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);

        await Adaptador(mediador, new AlmacenEnMemoria()).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()) with { Original = original, EsperabaAlta = !conOriginal });

        var subida = mediador.Subidas.Should().ContainSingle().Subject;
        subida.Corregir.Should().Be(original);
        subida.EsperabaAlta.Should().Be(!conOriginal);
    }

    [Fact]
    public async Task Un_PDF_suelto_con_solo_contrasena_de_propietario_se_admite()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        using var documento = new PdfSharp.Pdf.PdfDocument();
        documento.AddPage().Rotate = 90;
        documento.SecuritySettings.OwnerPassword = "propietario";
        using var memoria = new MemoryStream();
        documento.Save(memoria);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, memoria.ToArray()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        var comando = mediador.Subidas.Should().ContainSingle().Which;
        using var flujo = new MemoryStream(almacen.Guardados[comando.ArchivoUrl]);
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(flujo, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        pdf.PageCount.Should().Be(1);
        pdf.Pages[0].Rotate.Should().Be(90);
    }

    [Theory]
    [InlineData("sin firma", 0, "contenido")]
    [InlineData("%PDF-truncado", 0, "incorporar al PDF")]
    [InlineData("%PDF-truncado", 1, "tamaño real")]
    [InlineData("%PDF-truncado", -1, "tamaño real")]
    public async Task Un_archivo_invalido_entre_dos_identifica_el_fallo_y_no_guarda_nada(string datos, int diferencia, string motivo)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var malo = Archivo("medio.pdf", System.Text.Encoding.UTF8.GetBytes(datos));
        var solicitud = new SolicitudSubidaTec(fila.Id,
            [Archivo("uno.pdf", PdfDeUnaPagina()), malo with { Tamano = malo.Tamano + diferencia },
                Archivo("tres.pdf", PdfDeUnaPagina())], Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain("2 (medio.pdf)").And.Contain(motivo);
        almacen.Guardados.Should().BeEmpty();
        mediador.Subidas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(21, 100, "20 archivos")]
    [InlineData(6, LimitesArchivoSubido.TamanoMaximoBytes, "50 MB")]
    [InlineData(1, LimitesArchivoSubido.TamanoMaximoBytes + 1, "10 MB")]
    [InlineData(1, 0, "vacío")]
    public async Task Los_limites_se_validan_en_el_servidor_antes_de_abrir_flujos(int cantidad, int tamano, string motivo)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var abiertos = 0;
        var archivo = new ArchivoSubidaTec("origen.pdf", tamano, _ => { abiertos++; return Stream.Null; });
        var solicitud = new SolicitudSubidaTec(fila.Id, Enumerable.Repeat(archivo, cantidad).ToArray(), Emision, null, null);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(solicitud);

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain(motivo);
        abiertos.Should().Be(0);
        almacen.Guardados.Should().BeEmpty();
        mediador.Subidas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_siguiente_pendiente_es_del_mismo_contrato_antes_que_el_de_otro_Centro_y_se_dice_cual()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var deOtroContrato = Fila("Entrega de EPI", "Marta Ruiz") with { ContratoAccesoId = Guid.NewGuid(), CentroNombre = "Plataforma Teruel" };
        var delMismo = Fila("Alta en la Seguridad Social", "Marta Ruiz") with { SujetoDocumento = "****678Z" };
        var mediador = new MediadorDePrueba([fila, deOtroContrato, delMismo]);

        var respuesta = await Adaptador(mediador, new AlmacenEnMemoria())
            .SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina(), emision: DiaDeNegocio.Hoy().AddDays(-3)));

        respuesta.SiguientePendienteId.Should().Be(delMismo.Id);
        respuesta.SiguientePendiente.Should().Be("Alta en la Seguridad Social · Marta Ruiz · ****678Z · Planta Zaragoza Norte");
    }

    [Theory]
    [InlineData(EstadoDocumento.Vigente, true, false)]
    [InlineData(EstadoDocumento.Vigente, false, false)]
    [InlineData(EstadoDocumento.Urgente, true, false)]
    [InlineData(EstadoDocumento.Vigente, true, true)]
    [InlineData(EstadoDocumento.Vigente, false, true)]
    public async Task El_siguiente_pendiente_no_es_un_requerimiento_ya_validado_aunque_su_original_no_este(
        EstadoDocumento vigencia, bool quedaOtro, bool conRegistroSinArchivo)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var validado = Fila("Entrega de EPI", "Marta Ruiz") with
        {
            EstadoDocumento = vigencia,
            Veredicto = Aceptado(),
            RegistroSinArchivo = conRegistroSinArchivo ? new(Guid.NewGuid(), Guid.NewGuid()) : null,
        };
        var pendiente = Fila("Alta en la Seguridad Social", "Marta Ruiz");
        var mediador = new MediadorDePrueba(quedaOtro ? [fila, validado, pendiente] : [fila, validado]);

        var respuesta = await Adaptador(mediador, new AlmacenEnMemoria()).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        respuesta.SiguientePendienteId.Should().Be(quedaOtro ? pendiente.Id : null);
    }

    [Theory]
    [InlineData(EstadoDocumento.Vencido)]
    [InlineData(EstadoDocumento.SinConfirmar)]
    public async Task El_siguiente_pendiente_puede_ser_uno_validado_que_hay_que_renovar(EstadoDocumento vigencia)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var caducado = Fila("Entrega de EPI", "Marta Ruiz") with { EstadoDocumento = vigencia, Veredicto = Aceptado() };

        var respuesta = await Adaptador(new MediadorDePrueba([fila, caducado]), new AlmacenEnMemoria())
            .SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.SiguientePendienteId.Should().Be(caducado.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_siguiente_pendiente_no_repite_una_renovacion_que_ya_espera_validacion(bool yaEntregada)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var porRenovar = Fila("Entrega de EPI", "Marta Ruiz") with
        {
            RequiereRenovacion = true,
            Veredicto = Aceptado(),
            EstadoDocumento = EstadoDocumento.Vencido,
            DocumentosVigentes = 1,
            PendienteDeValidacion = yaEntregada ? new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()) : null,
        };

        var respuesta = await Adaptador(new MediadorDePrueba([fila, porRenovar]), new AlmacenEnMemoria())
            .SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.SiguientePendienteId.Should().Be(yaEntregada ? null : porRenovar.Id);
    }

    private static VeredictoRequerimientoTecDto Aceptado() =>
        new(EstadoVeredictoTec.Aceptada, null, new DateTime(2026, 11, 10, 9, 30, 0, DateTimeKind.Utc), Guid.NewGuid());

    [Theory]
    [InlineData(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir)]
    [InlineData(EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso)]
    public async Task Un_PDF_se_guarda_y_se_manda_con_el_trio_del_requerimiento_y_ofrece_el_siguiente_pendiente_subible(
        EstadoRequerimientoTecSinVeredicto estado)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var noSubible = Fila("Entrega de EPI", "Marta Ruiz") with { AdmiteSubida = false };
        var otra = Fila("Alta en la Seguridad Social", "Marta Ruiz") with { Estado = estado };
        var mediador = new MediadorDePrueba([fila, noSubible, otra]);
        var almacen = new AlmacenEnMemoria();
        var emision = DiaDeNegocio.Hoy().AddDays(-3);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina(), emision: emision));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        respuesta.SiguientePendienteId.Should().Be(otra.Id);
        respuesta.SiguientePendiente.Should().Be($"Alta en la Seguridad Social · Marta Ruiz · {otra.CentroNombre}");
        mediador.Consultas.Should().Be(2);
        var subida = mediador.Subidas.Should().ContainSingle().Subject;
        subida.ContratoAccesoId.Should().Be(fila.ContratoAccesoId);
        subida.TipoDocumentoId.Should().Be(fila.TipoDocumentoId, "la subida se dirige al requerimiento por su tipo, no por uno de sus niveles");
        subida.Sujeto.Should().Be(SujetoRequerimientoTec.Trabajador);
        subida.SujetoId.Should().Be(fila.SujetoId);
        subida.FechaEmision.Should().Be(emision);
        subida.Comentarios.Should().Be("Curso de 2026");
        almacen.Guardados.Should().ContainKey(subida.ArchivoUrl);
        almacen.Guardados[subida.ArchivoUrl].Take(4).Should().Equal("%PDF"u8.ToArray());
        almacen.Eliminados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_fecha_de_emision_no_se_lee_el_archivo_ni_se_guarda_nada(bool renovacion)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();
        var abiertos = 0;
        var pdf = PdfDeUnaPagina();
        var archivo = new ArchivoSubidaTec("formacion.pdf", pdf.Length, _ => { abiertos++; return new MemoryStream(pdf); });
        var solicitud = new SolicitudSubidaTec(fila.Id, [archivo], null, DiaDeNegocio.Hoy().AddYears(1), null,
            renovacion ? new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()) : null, EsperabaAlta: !renovacion);

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(solicitud);

        respuesta.Should().Be(new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: "Indica la fecha de emisión del documento."));
        abiertos.Should().Be(0);
        almacen.Guardados.Should().BeEmpty();
        mediador.Subidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_comando_falla_borra_el_archivo_que_ningun_documento_adopta_y_responde_error()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila], Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado));
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Mensaje);
        almacen.Eliminados.Should().Equal(almacen.Guardados.Keys);
    }

    [Fact]
    public async Task Si_el_comando_rechaza_una_clave_ya_utilizada_conserva_el_PDF_y_devuelve_el_motivo()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var error = Error.Crear("RequerimientoTec.ArchivoYaUtilizado", "El PDF ya está en uso.");
        var mediador = new MediadorDePrueba([fila], Result.Fallo<Guid>(error));
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(error.Mensaje);
        almacen.Guardados.Should().ContainSingle();
        almacen.Eliminados.Should().BeEmpty();
    }

    [Fact]
    public async Task El_rechazo_por_la_fecha_de_emision_se_marca_para_pintarlo_junto_a_la_fecha_y_borra_el_PDF()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila], Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido));
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.EnFechaEmision.Should().BeTrue();
        respuesta.ListaObsoleta.Should().BeFalse();
        respuesta.Mensaje.Should().NotBeNullOrWhiteSpace();
        almacen.Eliminados.Should().ContainSingle();
    }

    [Fact]
    public async Task El_rechazo_por_un_vencimiento_ya_pasado_no_se_pinta_en_la_emision_y_borra_el_PDF()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila], Result.Fallo<Guid>(SubirDocumentoRequerimientoTecErrores.VencimientoYaPasado));
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.EnFechaEmision.Should().BeFalse();
        respuesta.Mensaje.Should().NotBeNullOrWhiteSpace();
        almacen.Eliminados.Should().ContainSingle();
    }

    [Theory]
    [InlineData("RequerimientoTec.OriginalCambiado", true)]
    [InlineData("RequerimientoTec.RequisitoNoEncontrado", true)]
    [InlineData("RequerimientoTec.SujetoNoAsignado", true)]
    [InlineData("RequerimientoTec.RequisitoEspecifico", false)]
    public async Task Los_errores_que_piden_releer_marcan_la_lista_como_obsoleta(string codigo, bool obsoleta)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var error = new[]
        {
            SubirDocumentoRequerimientoTecErrores.OriginalCambiado,
            SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado,
            SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado,
            SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico,
        }.Single(e => e.Codigo == codigo);

        var respuesta = await Adaptador(new MediadorDePrueba([fila], Result.Fallo<Guid>(error)), new AlmacenEnMemoria())
            .SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Mensaje.Should().Be(error.Mensaje);
        respuesta.ListaObsoleta.Should().Be(obsoleta);
    }

    [Fact]
    public async Task Si_el_comando_lanza_conserva_el_archivo_por_si_un_Documento_lo_adopto_y_deja_salir_la_excepcion()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var excepcion = new InvalidOperationException($"Fallo de prueba para {CorreoPersonal}.");
        var mediador = new MediadorDePrueba([fila]) { ExcepcionAlSubir = excepcion };
        var almacen = new AlmacenEnMemoria();
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();

        var subir = () => Adaptador(mediador, almacen, registro).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        (await subir.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(excepcion);
        almacen.Guardados.Should().ContainSingle();
        almacen.Eliminados.Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal, almacen.Guardados.Keys.Single());
        var entrada = registro.Entradas.Should().ContainSingle().Which;
        entrada.Nivel.Should().Be(LogLevel.Warning);
        entrada.Contenido.Should().StartWith($"La subida al requerimiento {fila.Id} ha fallado; se conserva el archivo por si un Documento lo adoptó.")
            .And.Contain($"RequerimientoId={fila.Id}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Si_la_validacion_rechaza_el_comando_borra_el_archivo_y_responde_su_motivo()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila])
        {
            ExcepcionAlSubir = new FluentValidation.ValidationException(
                [new FluentValidation.Results.ValidationFailure("FechaEmision", "La fecha de emisión no puede ser futura.")]),
        };
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be("La fecha de emisión no puede ser futura.");
        almacen.Eliminados.Should().Equal(almacen.Guardados.Keys);
    }

    [Fact]
    public async Task Si_el_borrado_del_huerfano_falla_la_respuesta_sigue_dando_el_motivo_del_servidor()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var error = SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado;
        var mediador = new MediadorDePrueba([fila], Result.Fallo<Guid>(error));
        var almacen = new AlmacenEnMemoria { FallaAlEliminar = true };
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();

        var respuesta = await Adaptador(mediador, almacen, registro).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(error.Mensaje);
        almacen.Eliminados.Should().ContainSingle();
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal, almacen.Eliminados.Single(), error.Mensaje);
        var borrado = registro.Entradas.Should().ContainSingle(e => e.Contenido.StartsWith("No se ha podido borrar el archivo huérfano")).Which;
        borrado.Nivel.Should().Be(LogLevel.Warning);
        borrado.Contenido.Should().StartWith($"No se ha podido borrar el archivo huérfano de la subida al requerimiento {fila.Id}.")
            .And.Contain($"RequerimientoId={fila.Id}").And.Contain("Diagnostico=IOException");
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning &&
            e.Contenido.StartsWith($"La subida al requerimiento {fila.Id} no se ha guardado: {error.Codigo}.") &&
            e.Contenido.Contains($"Codigo={error.Codigo}"));
    }

    [Fact]
    public async Task Si_falla_la_segunda_lectura_con_el_documento_ya_guardado_responde_Subido_sin_siguiente()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var otra = Fila("Alta en la Seguridad Social", "Marta Ruiz");
        var mediador = new MediadorDePrueba([fila, otra]) { ConsultaQueFalla = 2 };
        var almacen = new AlmacenEnMemoria();
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();

        var respuesta = await Adaptador(mediador, almacen, registro).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        respuesta.SiguientePendienteId.Should().BeNull();
        respuesta.SiguientePendiente.Should().BeNull();
        respuesta.Mensaje.Should().BeNull();
        respuesta.SinPermiso.Should().BeTrue("sin esa lectura no se sabe si sigue habiendo permiso");
        mediador.Subidas.Should().ContainSingle();
        almacen.Eliminados.Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        var entrada = registro.Entradas.Should().ContainSingle().Which;
        entrada.Nivel.Should().Be(LogLevel.Warning);
        entrada.Contenido.Should().StartWith($"El documento del requerimiento {fila.Id} se ha guardado, pero no se ha podido leer el siguiente pendiente.")
            .And.Contain($"RequerimientoId={fila.Id}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Un_archivo_cuyo_contenido_no_es_un_documento_no_se_guarda_ni_se_manda()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]);
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, "esto no es un PDF"u8.ToArray()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Contain("formacion.pdf").And.Contain("contenido");
        mediador.Subidas.Should().BeEmpty();
        almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", false, "Este requisito ya no se pide")]
    [InlineData("ca-ES", false, "Aquest requisit ja no es demana")]
    [InlineData("es-ES", true, "un único tipo de documento válido para «Formación en altura»")]
    [InlineData("ca-ES", true, "un únic tipus de document vàlid per a «Formación en altura»")]
    public void La_confirmacion_traduce_el_rechazo_si_el_Centro_o_el_catalogo_cambian(string cultura, bool tipo, string esperado)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            var fila = Fila("Formación en altura", "Luis Gómez Ara");
            var error = tipo
                ? SubirDocumentoRequerimientoTecErrores.TipoSinCorrespondencia("Formación en altura", 0)
                : SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado;
            var mediador = new MediadorDePrueba([fila], Result.Fallo<Guid>(error));
            var listado = new MediadorDePrueba([fila]) { ConVeredictosEsperado = true };
            Services.AddSingleton<IMediator>(mediador);
            Services.AddSingleton<IFileStorageService>(new AlmacenEnMemoria());
            Services.AddSingleton<IConversorWordPdfService>(new ConversorQueNadieDebeTocar());
            Services.AddSingleton<ICombinadorPdfSubida>(new CombinadorPdfDePrueba());
            Services.AddSingleton(Presupuesto());
            Services.AddScoped<IRequerimientosTenantTec>(sp => new RequerimientosTenantTecConBackend(
                listado, sp.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()));
            Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecConBackend>();
            var textos = Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>();
            var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, fila.Id));
            cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Formación en altura"));
            cut.FindComponent<InputFile>().UploadFiles(
                InputFileContent.CreateFromBinary(PdfDeUnaPagina(), "formacion.pdf", contentType: "application/pdf"));
            cut.FindAll(".sub-campos input")[0].Input(Emision.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            BotonDelDialogo(cut, textos["Subir"].Value).Click();

            cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain(esperado));
            mediador.Subidas.Should().ContainSingle();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Un_requerimiento_que_ya_no_esta_en_la_lectura_no_guarda_nada()
    {
        var mediador = new MediadorDePrueba([Fila("Formación en altura", "Luis Gómez Ara")]);
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(Guid.NewGuid(), PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Mensaje);
        mediador.Subidas.Should().BeEmpty();
        almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoLecturaTenantTce.Lee, "Pendiente de validar")]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, "Ahora mismo no se entregan ni se validan.")]
    [InlineData(EstadoLecturaTenantTce.RevocadaPorTi, "Ahora mismo no se entregan ni se validan.")]
    [InlineData(null, "El estado de la entrega y la validación no está disponible.")]
    public void La_pantalla_con_los_adaptadores_reales_sube_y_al_cerrar_refresca_el_estado_del_requerimiento(
        EstadoLecturaTenantTce? lectura, string mensaje)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var filas = new List<RequerimientoTecDto> { fila };
        var mediador = new MediadorDePrueba(filas);
        var mediadorListado = new MediadorDePrueba(filas) { ConVeredictosEsperado = true, Lectura = lectura };
        var almacen = new AlmacenEnMemoria();
        Services.AddSingleton<IMediator>(mediador);
        Services.AddSingleton<IFileStorageService>(almacen);
        Services.AddSingleton<IConversorWordPdfService>(new ConversorQueNadieDebeTocar());
        Services.AddSingleton<ICombinadorPdfSubida>(new CombinadorPdfDePrueba());
        Services.AddSingleton(Presupuesto());
        Services.AddScoped<IRequerimientosTenantTec>(sp => new RequerimientosTenantTecConBackend(
            mediadorListado, sp.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecConBackend>();

        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, fila.Id));
        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Formación en altura"));
        // La pantalla abre en «Por gestionar» y la fila subida sale de ahí: se sigue en «Todos».
        cut.FindAll("[role=tab]")[1].Click();
        FilaDe(cut, "Formación en altura").TextContent.Should().Contain("Pendiente de subir");
        if (lectura != EstadoLecturaTenantTce.Lee)
            cut.Find("[role=dialog]").TextContent.Should().Contain(mensaje);

        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(PdfDeUnaPagina(90), "anverso.pdf", contentType: "application/pdf"),
            InputFileContent.CreateFromText("sin firma", "incorrecto.pdf"),
            InputFileContent.CreateFromBinary(PdfDeUnaPagina(180), "reverso.pdf", contentType: "application/pdf"));
        cut.FindAll(".sub-campos input")[0].Input(Emision.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        cut.Find("#sub-mismo-documento").Change(true);
        BotonDelDialogo(cut, "Subir documento").Click();

        cut.WaitForAssertion(() => cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain("2 (incorrecto.pdf)"));
        almacen.Guardados.Should().BeEmpty();
        mediador.Subidas.Should().BeEmpty();
        cut.FindAll(".sub-archivos li")[1].QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Quitar").Click();
        BotonDelDialogo(cut, "Mover después").Click();
        cut.Find("#sub-mismo-documento").Change(true);
        BotonDelDialogo(cut, "Subir documento").Click();

        cut.WaitForAssertion(() => cut.Find(".sub-hecho").TextContent.Should().Contain(mensaje));
        almacen.Guardados.Should().ContainSingle();
        mediador.Subidas.Should().ContainSingle().Which.SujetoId.Should().Be(fila.SujetoId);
        mediador.Subidas.Single().FechaEmision.Should().Be(Emision, "se guarda la fecha escrita");
        mediador.Consultas.Should().Be(3, "la lectura inicial de cada intento y la del siguiente pendiente tras el éxito");
        using var flujo = new MemoryStream(almacen.Guardados.Values.Single());
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(flujo, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        pdf.PageCount.Should().Be(2);
        pdf.Pages[0].Rotate.Should().Be(180);
        pdf.Pages[1].Rotate.Should().Be(90);
        var consultasAntesDeCerrar = mediadorListado.Consultas;

        BotonDelDialogo(cut, "Más tarde").Click();

        cut.WaitForAssertion(() => mediadorListado.Consultas.Should().BeGreaterThan(consultasAntesDeCerrar));
        cut.WaitForAssertion(() =>
        {
            var refrescada = FilaDe(cut, "Formación en altura");
            refrescada.TextContent.Should().Contain(lectura == EstadoLecturaTenantTce.Lee ? "Pendiente de validar" : "Guardado");
            refrescada.QuerySelectorAll("button").Should().NotContain(b => b.TextContent.Trim().StartsWith("Subir"));
        });
    }

    [Fact]
    public async Task Sin_permiso_de_lectura_lo_dice_y_no_guarda_nada()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]) { SinPermisoDeLectura = true };
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.SinPermiso.Should().BeTrue();
        respuesta.ListaObsoleta.Should().BeTrue();
        respuesta.Mensaje.Should().Be(Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()["SbSinPermiso"].Value);
        mediador.Subidas.Should().BeEmpty();
        almacen.Guardados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_lectura_previa_falla_no_dice_que_el_requerimiento_no_existe()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]) { ConsultaQueFalla = 1 };
        var almacen = new AlmacenEnMemoria();
        var registro = new RegistroQueCapturaTodo<SubidaDocumentoTenantTecConBackend>();

        var respuesta = await Adaptador(mediador, almacen, registro).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.Mensaje.Should().Be(Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()["SbLecturaFallida"].Value);
        respuesta.SinPermiso.Should().BeFalse();
        respuesta.ListaObsoleta.Should().BeFalse("no se ha guardado nada y se puede reintentar");
        mediador.Subidas.Should().BeEmpty();
        almacen.Guardados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_rechazo_por_permiso_al_confirmar_se_dice_como_tal(bool soloAdministrador)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var error = soloAdministrador ? AutorizacionLecturaAutoridad.SoloAdministrador : AutorizacionInboundErrores.SinCapacidad;

        var respuesta = await Adaptador(new MediadorDePrueba([fila], Result.Fallo<Guid>(error)), new AlmacenEnMemoria())
            .SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.SinPermiso.Should().BeTrue();
        respuesta.ListaObsoleta.Should().BeTrue();
        respuesta.Mensaje.Should().Be(Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()["SbSinPermiso"].Value);
    }

    [Theory]
    [InlineData("Autorizacion.SoloLectura", true)]
    [InlineData("Autorizacion.OperacionQueYaNoAutoriza", true)]
    [InlineData("Autorizacion.SesionPrivilegiadaSoloLectura", true)]
    [InlineData("Encargo.ActoExcluido", true)]
    [InlineData("Documento.ArchivoNoValido", false)]
    public async Task Una_denegacion_previa_al_comando_se_dice_como_falta_de_permiso(string codigo, bool sinPermiso)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var error = Error.Crear(codigo, "Motivo del servidor.");
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(new MediadorDePrueba([fila], Result.Fallo<Guid>(error)), almacen)
            .SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
        respuesta.SinPermiso.Should().Be(sinPermiso, "control negativo: un rechazo del archivo no es falta de permiso");
        respuesta.ListaObsoleta.Should().Be(sinPermiso);
        respuesta.Mensaje.Should().Be(sinPermiso
            ? Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()["SbSinPermiso"].Value : error.Mensaje);
        almacen.Eliminados.Should().Equal(almacen.Guardados.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_permiso_falta_al_buscar_el_siguiente_responde_Subido_y_lo_indica(bool sinPermiso)
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var otra = Fila("Alta en la Seguridad Social", "Marta Ruiz");
        var mediador = new MediadorDePrueba([fila, otra]) { SinPermisoTrasSubir = sinPermiso };
        var almacen = new AlmacenEnMemoria();

        var respuesta = await Adaptador(mediador, almacen).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        respuesta.SinPermiso.Should().Be(sinPermiso);
        respuesta.SiguientePendienteId.Should().Be(sinPermiso ? null : otra.Id);
        respuesta.Mensaje.Should().BeNull();
        almacen.Guardados.Should().ContainSingle();
        almacen.Eliminados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_lista_llega_vacia_tras_subir_y_no_se_puede_saber_por_que_pide_releerla()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var mediador = new MediadorDePrueba([fila]) { SinPermisoTrasSubir = true, ConsultaQueFalla = 3 };

        var respuesta = await Adaptador(mediador, new AlmacenEnMemoria()).SubirAsync(Solicitud(fila.Id, PdfDeUnaPagina()));

        mediador.Consultas.Should().Be(3, "la previa, la del siguiente y la que pregunta por el permiso");
        respuesta.Resultado.Should().Be(ResultadoSubidaTec.Subido);
        respuesta.SinPermiso.Should().BeTrue();
        respuesta.SiguientePendienteId.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_pantalla_distingue_una_lectura_fallida_de_un_requerimiento_que_no_existe(bool lecturaFalla)
    {
        var mediador = new MediadorDePrueba([Fila("Formación en altura", "Luis Gómez Ara")])
        {
            ConVeredictosEsperado = true,
            ConsultaQueFalla = lecturaFalla ? 1 : null,
        };
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<IRequerimientosTenantTec>(sp => new RequerimientosTenantTecConBackend(
            mediador, sp.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var textos = Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>();

        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, Guid.NewGuid()));

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should()
            .Contain(textos[lecturaFalla ? "ErrorCarga" : "SbNoEncontrado"].Value)
            .And.NotContain(textos[lecturaFalla ? "SbNoEncontrado" : "ErrorCarga"].Value));
    }

    [Fact]
    public void Si_el_permiso_se_pierde_con_el_formulario_abierto_al_confirmar_se_retira_la_lista()
    {
        var fila = Fila("Formación en altura", "Luis Gómez Ara");
        var filas = new List<RequerimientoTecDto> { fila };
        var mediador = new MediadorDePrueba(filas);
        var mediadorListado = new MediadorDePrueba(filas) { ConVeredictosEsperado = true };
        var almacen = new AlmacenEnMemoria();
        Services.AddSingleton<IMediator>(mediador);
        Services.AddSingleton<IFileStorageService>(almacen);
        Services.AddSingleton<IConversorWordPdfService>(new ConversorQueNadieDebeTocar());
        Services.AddSingleton<ICombinadorPdfSubida>(new CombinadorPdfDePrueba());
        Services.AddSingleton(Presupuesto());
        Services.AddScoped<IRequerimientosTenantTec>(sp => new RequerimientosTenantTecConBackend(
            mediadorListado, sp.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecConBackend>();
        var textos = Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>();
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, fila.Id));
        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Formación en altura"));
        cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(PdfDeUnaPagina(), "formacion.pdf", contentType: "application/pdf"));
        cut.FindAll(".sub-campos input")[0].Input(Emision.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

        mediador.SinPermisoDeLectura = mediadorListado.SinPermisoDeLectura = true;
        BotonDelDialogo(cut, "Subir documento").Click();

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            cut.Markup.Should().Contain(textos["McSinPermisoTexto"].Value).And.NotContain("Luis Gómez Ara");
        });
        mediador.Subidas.Should().BeEmpty();
        almacen.Guardados.Should().BeEmpty();
    }

    private static IElement FilaDe(IRenderedComponent<Requerimientos> cut, string nombre) =>
        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains(nombre));

    private static IElement BotonDelDialogo(IRenderedComponent<Requerimientos> cut, string texto) =>
        cut.Find("[role=dialog]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == texto);
}
