using Bunit;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.InformacionDelCentro;
using CaeManager.Web.Features.Inbound.InformacionDelCentro.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using CaeManager.Infrastructure.Identity;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Información del Centro» del Tenant TCE (tarjeta 15, B-29 PR 3): la lista con el acuse de cada Empresa contratista, «Añadir
/// documento» (publica la v1) y «Editar documento» → «Revisar la publicación» → «Publicar versión nueva», con el recorte que Chris
/// aceptó el 2026-12-10 (solo PDF, plazo fijo de 7 días, sin bloqueo CA-8, sin traslado y sin aviso por correo).
/// </summary>
public class InformacionDelCentroPaginaTests : BunitContext
{
    private static readonly Guid CentroNorte = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid CentroSur = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(5);
    private static readonly byte[] Pdf = "%PDF-1.4 prueba"u8.ToArray();
    // Mientras el PDF espera en el formulario se retiene solo el PDF; durante la publicación, el pico del guardado.
    private static readonly long RetenidoEnEspera = Pdf.Length;
    private static readonly long PicoGuardado = 3L * Pdf.Length + 4096;

    private readonly ServicioFalso _servicio = new();

    public InformacionDelCentroPaginaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<TimeProvider>(new RelojFijo(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero)));
        Services.AddScoped<IInformacionDelCentro>(_ => _servicio);
        Services.AddSingleton<CaeManager.Application.Common.IAlertaOperativa>(_alerta);
        Services.AddSingleton<CaeManager.Application.Common.IPresupuestoMemoriaDocumentos>(_presupuesto);
        _enLaLlamada = new InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada(_presupuesto.Real);
        _servicio.Retenido = () =>
        {
            _enLaLlamada.Observar();
            return _presupuesto.Retenido;
        };
    }

    private readonly PresupuestoQueCuenta _presupuesto = new();

    /// <summary>
    /// El invariante de la #442 en la llamada: el Command guarda el PDF con <c>FlujoConReservaDeGuardado</c>, que no lo
    /// copia ni espera, así que la página lo conserva con su reserva, y solo con ella, mientras publica.
    /// </summary>
    private readonly InvarianteReservaArchivoRetenido.RetenidoEnLaLlamada _enLaLlamada;

    /// <summary>El presupuesto real, con las reservas que entregó a la vista: lo retenido es la suma de las vivas.</summary>
    private sealed class PresupuestoQueCuenta : CaeManager.Application.Common.IPresupuestoMemoriaDocumentos
    {
        private readonly CaeManager.Application.Common.PresupuestoMemoriaDocumentos _real = new(
            Microsoft.Extensions.Options.Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        private readonly List<CaeManager.Application.Common.ReservaMemoriaDocumentos> _reservas = [];

        public CaeManager.Application.Common.PresupuestoMemoriaDocumentos Real => _real;

        public long Maximo => _real.Maximo;
        public long Retenido => _reservas.Sum(r => r.Bytes);
        public int Reservas => _reservas.Count;
        public bool SinHueco { get; set; }

        /// <summary>Si está puesta, cada reserva espera a que el test la abra: el presupuesto está lleno y la cola avanza despacio.</summary>
        public TaskCompletionSource? Espera { get; set; }
        public int EsperasCanceladas { get; private set; }

        public async ValueTask<CaeManager.Application.Common.ReservaMemoriaDocumentos> ReservarAsync(long bytes, CancellationToken cancellationToken = default)
        {
            if (Espera is { } espera)
            {
                try
                {
                    await espera.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    EsperasCanceladas++;
                    throw;
                }
            }

            if (SinHueco)
                throw new CaeManager.Application.Common.PresupuestoMemoriaAgotadoException();
            var reserva = await _real.ReservarAsync(bytes, cancellationToken);
            _reservas.Add(reserva);
            return reserva;
        }

        public bool TryReservar(long bytes, out CaeManager.Application.Common.ReservaMemoriaDocumentos reserva)
        {
            if (SinHueco)
            {
                reserva = null!;
                return false;
            }

            if (!_real.TryReservar(bytes, out reserva))
                return false;
            _reservas.Add(reserva);
            return true;
        }
    }

    private readonly AlertaQueGuarda _alerta = new();

    /// <summary>Lo que LimiteDeErrores capture: ningún test debe acabar con una excepción de la pantalla.</summary>
    private sealed class AlertaQueGuarda : CaeManager.Application.Common.IAlertaOperativa
    {
        public List<Exception> Excepciones { get; } = [];
        public void Emitir(string mensaje, CaeManager.Application.Common.NivelAlertaOperativa nivel) { }
        public void CapturarExcepcion(Exception excepcion) => Excepciones.Add(excepcion);
        public void DejarMigaDePan(string mensaje) { }
        public IDisposable IniciarAmbitoDeCaptura() => new Nada();
        private sealed class Nada : IDisposable { public void Dispose() { } }
    }


    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private sealed class ServicioFalso : IInformacionDelCentro
    {
        public IReadOnlyList<DocumentoInformacionCentro>? Documentos { get; set; } = [];
        public IReadOnlyList<CentroInformacion>? Centros { get; set; } =
            [new(CentroSur, "Almacén Sur"), new(CentroNorte, "Planta Zaragoza Norte")];
        public bool PuedePublicar { get; set; } = true;
        public ResultadoPublicacion Respuesta { get; set; } = ResultadoPublicacion.Publicada(Guid.NewGuid());
        public List<(Guid CentroId, string Nombre, TipoInformacion Tipo, ModalidadInformacion Modalidad, ArchivoInformacion Archivo)> Altas { get; } = [];
        public List<(Guid DocumentoId, Guid Token, ArchivoInformacion Archivo, string Cambio)> Versiones { get; } = [];

        public int Lecturas { get; private set; }

        /// <summary>Lo retenido en el presupuesto en el momento de cada publicación: el PDF, que el Command retiene, sigue reservado.</summary>
        public Func<long> Retenido { get; set; } = () => 0;
        public List<long> RetenidoAlPublicar { get; } = [];
        public Action? AlPublicar { get; set; }

        /// <summary>Si está puesta, la publicación espera a que el test la abra (respuesta tardía del servidor).</summary>
        public TaskCompletionSource? Puerta { get; set; }

        public Task<IReadOnlyList<DocumentoInformacionCentro>?> ListarAsync(Guid? centroId, CancellationToken cancellationToken = default)
        {
            Lecturas++;
            return Task.FromResult(Documentos);
        }

        public int LecturasCentros { get; private set; }
        public TaskCompletionSource? PuertaCentros { get; set; }

        public async Task<CentrosParaPublicar?> CentrosAsync(CancellationToken cancellationToken = default)
        {
            LecturasCentros++;
            if (PuertaCentros is { } puerta)
                await puerta.Task;
            return Centros is null ? null : PuedePublicar ? new CentrosParaPublicar(true, Centros) : CentrosParaPublicar.SinPublicacion;
        }

        public async Task<ResultadoPublicacion> PublicarAsync(
            Guid centroId, string nombre, TipoInformacion tipo, ModalidadInformacion modalidad, ArchivoInformacion archivo,
            CancellationToken cancellationToken = default)
        {
            RetenidoAlPublicar.Add(Retenido());
            AlPublicar?.Invoke();
            Altas.Add((centroId, nombre, tipo, modalidad, archivo));
            if (!CreceComoElHandler(archivo))
                return new ResultadoPublicacion(CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario);
            if (Puerta is { } puerta)
                await puerta.Task;
            return Respuesta;
        }

        /// <summary>La reserva del PDF durante la escritura cifrada que imita <see cref="CreceComoElHandler"/>.</summary>
        public List<long> ReservaAlCifrar { get; } = [];

        // Lo que hace el handler al guardar (ArchivosInformacionCentro.GuardarSiEsValidoAsync): la misma reserva del PDF crece
        // hasta el cifrado, sin esperar, y al terminar la escritura vuelve a cubrir solo el PDF; sin hueco, el adaptador lo
        // convierte en el aviso de «vuelve a intentarlo».
        private bool CreceComoElHandler(ArchivoInformacion archivo)
        {
            try
            {
                using (CaeManager.Application.Common.FlujoConReservaDeGuardado.Prestar(archivo.Contenido, archivo.ReservaGuardado))
                    ReservaAlCifrar.Add(archivo.ReservaGuardado.Bytes);
                archivo.ReservaGuardado.ReducirA(archivo.Contenido.LongLength);
                return true;
            }
            catch (CaeManager.Application.Common.PresupuestoMemoriaAgotadoException)
            {
                return false;
            }
        }

        public async Task<ResultadoPublicacion> PublicarVersionAsync(
            Guid documentoId, Guid token, ArchivoInformacion archivo, string cambio, CancellationToken cancellationToken = default)
        {
            RetenidoAlPublicar.Add(Retenido());
            AlPublicar?.Invoke();
            Versiones.Add((documentoId, token, archivo, cambio));
            if (!CreceComoElHandler(archivo))
                return new ResultadoPublicacion(CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario);
            if (Puerta is { } puerta)
                await puerta.Task;
            return Respuesta;
        }
    }

    private static DocumentoInformacionCentro Documento(string nombre, bool alDia, Guid? token = null) =>
        new(Guid.NewGuid(), CentroNorte, "Planta Zaragoza Norte", nombre, "Información de riesgos", ModalidadInformacion.Firmado, "v5",
            new DateOnly(2026, 11, 14),
            [new AcuseEmpresaContratista("Montajes Moncayo S.L.", alDia,
                alDia ? "Firmado 15/11/2026" : "Acuse pendiente · vence el 21/11/2026",
                alDia ? "Firmó Jorge Royo Lacasta, gerente · 15/11/2026" : "No consta nombre ni cargo")],
            [new VersionInformacion("v5", new DateOnly(2026, 11, 14), "Nuevo sentido de circulación"),
             new VersionInformacion("v4", new DateOnly(2026, 4, 12), "Primera versión")],
            token ?? Guid.NewGuid(), 5);

    private async Task<IRenderedComponent<InformacionDelCentroPagina>> CargadaAsync()
    {
        var cut = Render<InformacionDelCentroPagina>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista"), Plazo);
        return cut;
    }

    private static Task PulsarAsync(IRenderedComponent<InformacionDelCentroPagina> cut, string texto) =>
        cut.FindAll("button").First(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    // CampoTexto aplica lo escrito con retardo o al perder el foco, como al pulsar un botón.
    private static async Task EscribirAsync(IRenderedComponent<InformacionDelCentroPagina> cut, string selector, string texto)
    {
        await cut.Find(selector).InputAsync(new ChangeEventArgs { Value = texto });
        await cut.Find(selector).BlurAsync(new FocusEventArgs());
    }

    private static Task GuardarDrawerAsync(IRenderedComponent<InformacionDelCentroPagina> cut) =>
        cut.Find(".drawer-pie .boton-primario").ClickAsync(new MouseEventArgs());

    private static Task SubirAsync(IRenderedComponent<InformacionDelCentroPagina> cut) =>
        cut.InvokeAsync(() => cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(Pdf, "normas.pdf", contentType: "application/pdf")));

    // «Descartar» de ConfirmarDescartarCambios, por su texto localizado.
    private async Task DescartarAsync(IRenderedComponent<InformacionDelCentroPagina> cut)
    {
        var texto = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<CaeManager.Web.Recursos.TextosComunes>>()["DescartarCambiosConfirmar"].Value;
        await cut.WaitForAssertionAsync(() => cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == texto), Plazo);
        await PulsarAsync(cut, texto);
    }

    private IReadOnlyList<ToastMensaje> Toasts => Services.GetRequiredService<ToastService>().Mensajes;

    [Fact]
    public async Task Lista_los_documentos_con_pendientes_primero_y_su_panel_sin_vista_previa_ni_textos_fuera_del_recorte()
    {
        _servicio.Documentos = [Documento("Riesgos de la zona de muelles", alDia: true), Documento("Normas de seguridad del Centro", alDia: false)];

        var cut = await CargadaAsync();

        var filas = cut.FindAll("tbody tr").Select(f => f.TextContent).ToList();
        filas[0].Should().Contain("Normas de seguridad del Centro").And.Contain("0 de 1 firmaron");
        filas[1].Should().Contain("Riesgos de la zona de muelles").And.Contain("Todas al día");
        var panel = cut.Find("[data-pieza=detalle-documento]").TextContent;
        panel.Should().Contain("Acuse pendiente · vence el 21/11/2026").And.Contain("No consta nombre ni cargo")
            .And.Contain("1 Empresa contratista no ha firmado la v5, publicada el 14/11/2026.").And.Contain("(vigente)");
        cut.FindAll("[data-pieza=aviso-vista-previa]").Should().BeEmpty("la pantalla ya guarda");
        cut.Find("[data-pieza=subtitulo-informacion]").TextContent.Should()
            .Be("Lo que cada Centro entrega a las Empresas contratistas. Una versión nueva vuelve a pedir la firma o la lectura.");
        cut.Find("[data-accion=editar-documento]").HasAttribute("disabled").Should().BeFalse();
        cut.Find("[data-accion=anadir-documento]").HasAttribute("disabled").Should().BeFalse();
        // Recorte del 2026-12-10: ni bloqueo CA-8, ni traslado a los Trabajadores, ni aviso por correo.
        cut.Markup.Should().NotContain("Reglas de aviso").And.NotContain("asignar a nadie").And.NotContain("no aptos")
            .And.NotContain("trasladar").And.NotContain("Trabajadores informados");
    }

    [Fact]
    public async Task La_fila_entera_abre_el_detalle_y_solo_lo_pendiente_lleva_pastilla()
    {
        _servicio.Documentos = [Documento("Riesgos de la zona de muelles", alDia: true), Documento("Normas de seguridad del Centro", alDia: false)];

        var cut = await CargadaAsync();

        cut.HasComponent<CaeManager.Web.Components.DesignSystem.AtajosListaTeclado>().Should().BeTrue();
        var filas = cut.FindAll("tbody tr.fila-pulsable");
        filas[0].QuerySelector("td.col-estado [data-pieza=estado-correcto]").Should().BeNull("lo pendiente pide acción");
        filas[1].QuerySelector("td.col-estado [data-pieza=estado-correcto]").Should().NotBeNull();
        await filas[1].QuerySelector(".nombre-abre-vista-rapida")!.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        cut.Find("[data-pieza=detalle-documento] h2").TextContent.Should().Be("Riesgos de la zona de muelles");
    }

    [Fact]
    public async Task Sin_documentos_publicados_muestra_el_estado_vacio_sin_aviso_de_vista_previa()
    {
        _servicio.Documentos = [];

        var cut = await CargadaAsync();

        cut.Markup.Should().Contain("Ningún Centro ha publicado información");
        cut.FindAll("[data-pieza=aviso-vista-previa]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_lectura_falla_lo_dice_y_ofrece_reintentar()
    {
        _servicio.Documentos = null;

        var cut = await CargadaAsync();

        cut.Markup.Should().Contain("No se pudo cargar la información del Centro");
        cut.FindAll("[data-pieza=aviso-vista-previa]").Should().BeEmpty();
        cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Reintentar");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public async Task Anadir_documento_pide_titulo_y_PDF_y_publica_la_v1_en_el_Centro_elegido()
    {
        var nuevo = Guid.NewGuid();
        _servicio.Respuesta = ResultadoPublicacion.Publicada(nuevo);
        var cut = await CargadaAsync();

        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        _alerta.Excepciones.Select(e => e.ToString()).Should().BeEmpty();
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        cut.Markup.Should().Contain("Almacén Sur · se publica como v1", "sin Centro filtrado se propone el primero");
        // Recorte del 2026-12-10: sin vigencia, riesgo grave, forma texto ni «Solo algunas».
        cut.Markup.Should().NotContain("Vigencia").And.NotContain("Riesgo grave").And.NotContain("Solo algunas")
            .And.NotContain("Texto del documento");
        cut.FindAll("[data-campo=tipo] option").Select(o => o.TextContent)
            .Should().Equal("Información de riesgos", "Medidas de emergencia", "Otra instrucción");

        await GuardarDrawerAsync(cut);
        cut.Markup.Should().Contain("Falta el título.").And.Contain("Falta el documento PDF.");
        _servicio.Altas.Should().BeEmpty();

        await cut.Find("[data-campo=centro] select").ChangeAsync(CentroNorte.ToString());
        await EscribirAsync(cut, "input[data-campo=titulo]", "  Plan de evacuación  ");
        await cut.Find("[data-campo=tipo] select").ChangeAsync(nameof(TipoInformacion.OtraInstruccion));
        await cut.FindAll("input[name=modalidad-informacion]")[1].ChangeAsync(true);
        await SubirAsync(cut);
        cut.Markup.Should().Contain("normas.pdf");

        _servicio.Documentos = [Documento("Plan de evacuación", alDia: false) with { Id = nuevo }];
        await GuardarDrawerAsync(cut);

        await cut.WaitForAssertionAsync(() => _servicio.Altas.Should().ContainSingle(), Plazo);
        var alta = _servicio.Altas.Single();
        alta.CentroId.Should().Be(CentroNorte);
        alta.Nombre.Should().Be("  Plan de evacuación  ", "el adaptador recorta; la pantalla pasa lo escrito");
        alta.Tipo.Should().Be(TipoInformacion.OtraInstruccion);
        alta.Modalidad.Should().Be(ModalidadInformacion.Leido);
        alta.Archivo.Contenido.Should().Equal(Pdf);
        alta.Archivo.Nombre.Should().Be("normas.pdf");
        await cut.WaitForAssertionAsync(() => Toasts.Select(t => t.Mensaje).Should()
            .Contain("Documento añadido en la v1."), Plazo);
        Toasts.Select(t => t.Mensaje).Should().NotContain(m => m.Contains("Empresa contratista"),
            "la publicación no fija el número de Empresas contratistas: no se anuncia una cifra leída después (Codex, ronda 2)");
        cut.Find("[data-pieza=detalle-documento]").TextContent.Should().Contain("Plan de evacuación");
        _presupuesto.Reservas.Should().Be(1, "el PDF se lee con reserva del presupuesto de memoria");
        _presupuesto.Retenido.Should().Be(0, "publicado el documento, su memoria se devuelve");
        _servicio.RetenidoAlPublicar.Should().Equal([RetenidoEnEspera],
            "mientras el Command retiene el PDF, su reserva sigue viva (Codex, ronda 3); el handler la hace crecer");
        _enLaLlamada.DebeSerSoloElArchivo("PublicarInformacionCentroCommand", RetenidoEnEspera);
    }

    [Fact]
    public async Task Editar_documento_revisa_la_publicacion_y_publica_la_version_nueva_con_el_token_visto()
    {
        var token = Guid.NewGuid();
        var documento = Documento("Normas de seguridad del Centro", alDia: true, token);
        _servicio.Documentos = [documento];
        // El Command crea la v6 y devuelve su Id; antes de recargar, otra persona publica la v7 (Codex, ronda 2): el aviso
        // anuncia la v6, la propia, no la vigente.
        var v6 = Guid.NewGuid();
        _servicio.Respuesta = ResultadoPublicacion.Publicada(v6);
        var trasLaAjena = documento with
        {
            Version = "v7",
            Numero = 7,
            Versiones =
            [
                new VersionInformacion("v7", new DateOnly(2026, 12, 10), "Cambio de otra persona", Guid.NewGuid()),
                // La etiqueta que da el servidor a la versión del Command se distingue del respaldo que la pantalla calcula
                // («v6»): si se pierde el mapeo del Id, el aviso diría «v6 publicada.» y el test falla (Codex, ronda 3).
                new VersionInformacion("v6 (servidor)", new DateOnly(2026, 12, 10), "Nuevo punto de encuentro", v6),
                .. documento.Versiones,
            ],
            Empresas = [.. documento.Empresas, new AcuseEmpresaContratista("Electro Aragón S.L.", false, "Acuse pendiente", "")],
        };
        _servicio.AlPublicar = () => _servicio.Documentos = [trasLaAjena];
        var cut = await CargadaAsync();

        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        _alerta.Excepciones.Select(e => e.ToString()).Should().BeEmpty();
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        cut.Markup.Should().Contain("Normas de seguridad del Centro · v5 · Planta Zaragoza Norte");
        cut.Find("[data-pieza=reabre]").TextContent.Should().Be("Al publicar se crea la v6: 1 Empresa contratista vuelve a dar su acuse.");
        cut.FindAll("input[data-campo=titulo]").Should().BeEmpty("una versión nueva no cambia el nombre, el tipo ni la modalidad");

        await GuardarDrawerAsync(cut);
        cut.Markup.Should().Contain("Cuenta qué cambia en la versión nueva.").And.Contain("Falta el documento PDF.");

        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        cut.Markup.Should().NotContain("campo-mensaje-error", "con el cambio y el PDF no queda ningún error de campo");

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6 de «Normas de seguridad del Centro»"), Plazo);
        cut.Markup.Should().Contain("La Empresa contratista tendrá un plazo para el nuevo acuse.").And.Contain("7 días")
            .And.Contain("Vencería el 17/12/2026.");
        cut.FindAll("#in-plazo, input[inputmode=numeric]").Should().BeEmpty("el plazo es fijo (D-14): no se edita");
        _servicio.Versiones.Should().BeEmpty("revisar no publica");

        await PulsarAsync(cut, "Publicar versión nueva");

        await cut.WaitForAssertionAsync(() => _servicio.Versiones.Should().ContainSingle(), Plazo);
        var version = _servicio.Versiones.Single();
        version.DocumentoId.Should().Be(documento.Id);
        version.Token.Should().Be(token);
        version.Cambio.Should().Be("Nuevo punto de encuentro");
        version.Archivo.Contenido.Should().Equal(Pdf);
        await cut.WaitForAssertionAsync(() => Toasts.Select(t => t.Mensaje).Should().Contain("v6 (servidor) publicada."), Plazo);
        Toasts.Select(t => t.Mensaje).Should().NotContain("v6 publicada.", "el aviso sale del Id que devuelve el Command, no del respaldo");
        Toasts.Select(t => t.Mensaje).Should().NotContain(m => m.Contains("v7"), "la v7 la publicó otra persona");
        Toasts.Select(t => t.Mensaje).Should().NotContain(m => m.Contains("Empresa"), "sin cifra que la publicación no fija");
        _servicio.RetenidoAlPublicar.Should().Equal([RetenidoEnEspera],
            "mientras el Command retiene el PDF, su reserva sigue viva (Codex, ronda 3); el handler la hace crecer");
        _enLaLlamada.DebeSerSoloElArchivo("PublicarVersionInformacionCentroCommand", RetenidoEnEspera);
        _presupuesto.Reservas.Should().Be(1);
        _presupuesto.Retenido.Should().Be(0, "publicada la versión, la reserva se devuelve");
    }

    [Fact]
    public async Task Un_rechazo_al_publicar_la_version_se_queda_en_el_modal_con_su_motivo()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        _servicio.Respuesta = new ResultadoPublicacion("Otra persona ha publicado una versión: recarga el documento.");
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);

        await PulsarAsync(cut, "Publicar versión nueva");

        await cut.WaitForAssertionAsync(
            () => cut.Markup.Should().Contain("Otra persona ha publicado una versión: recarga el documento."), Plazo);
        cut.Markup.Should().Contain("Publicar la v6", "el modal sigue abierto");
        Toasts.Should().BeEmpty();
        _servicio.Lecturas.Should().Be(2, "un rechazo (p. ej. un conflicto) recarga la lista para reabrir sobre la versión vigente");
        _servicio.RetenidoAlPublicar.Should().Equal([RetenidoEnEspera],
            "mientras el Command retiene el PDF, su reserva sigue viva (Codex, ronda 3); el handler la hace crecer");
        _enLaLlamada.DebeSerSoloElArchivo("PublicarVersionInformacionCentroCommand", RetenidoEnEspera);
        _presupuesto.Reservas.Should().Be(1, "tras el rechazo el PDF conserva la reserva que tenía: no se vuelve a reservar");
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "el PDF sigue elegido en el modal con su reserva, reducida otra vez al PDF");

        await PulsarAsync(cut, "Cancelar publicación");
        await DescartarAsync(cut);

        await cut.WaitForAssertionAsync(() => _presupuesto.Retenido.Should().Be(0,
            "al cerrar el modal ya no se retienen los bytes y la reserva se devuelve"), Plazo);
    }

    [Fact]
    public async Task Un_rechazo_al_anadir_se_queda_en_el_cajon_con_su_motivo()
    {
        _servicio.Respuesta = new ResultadoPublicacion("El archivo no es un PDF válido.");
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);

        await GuardarDrawerAsync(cut);

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("El archivo no es un PDF válido."), Plazo);
        cut.Markup.Should().Contain("se publica como v1", "el cajón sigue abierto");
        Toasts.Should().BeEmpty();
        _presupuesto.Retenido.Should().BePositive("el PDF elegido sigue en el cajón");

        await cut.InvokeAsync(() => cut.Instance.Dispose());

        _presupuesto.Retenido.Should().Be(0, "al desmontar la página se devuelve la memoria del PDF");
    }

    [Fact]
    public async Task Cancelar_el_cajon_devuelve_la_memoria_del_PDF_y_otra_eleccion_suelta_la_anterior()
    {
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await SubirAsync(cut);
        var una = _presupuesto.Retenido;
        una.Should().BePositive();

        await SubirAsync(cut);

        _presupuesto.Reservas.Should().Be(2);
        _presupuesto.Retenido.Should().Be(una, "la segunda elección suelta la reserva de la primera");

        await PulsarAsync(cut, "Cancelar documento");
        await DescartarAsync(cut);

        await cut.WaitForAssertionAsync(() => _presupuesto.Retenido.Should().Be(0), Plazo);
        cut.Markup.Should().NotContain("se publica como v1");
    }

    [Fact]
    public async Task Cancelar_el_modal_devuelve_la_memoria_del_PDF()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);
        _presupuesto.Retenido.Should().BePositive("pasar del cajón al modal conserva el PDF");

        await PulsarAsync(cut, "Cancelar publicación");
        await DescartarAsync(cut);

        await cut.WaitForAssertionAsync(() => _presupuesto.Retenido.Should().Be(0), Plazo);
        _servicio.Versiones.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_la_lectura_de_los_Centros_no_ofrece_anadir_ni_editar()
    {
        // Sin la respuesta de la Query no consta que se pueda publicar (Codex, ronda 2).
        _servicio.Centros = null;
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];

        var cut = await CargadaAsync();

        cut.FindAll("[data-accion=anadir-documento]").Should().BeEmpty();
        cut.FindAll("[data-accion=editar-documento]").Should().BeEmpty();
        cut.Find("[data-pieza=detalle-documento]").TextContent.Should().Contain("Normas de seguridad del Centro");
    }

    [Fact]
    public async Task Editar_documento_solo_para_un_Centro_que_la_Query_incluye()
    {
        // Se puede publicar, pero no en «Planta Zaragoza Norte», el Centro del documento (Codex, ronda 2).
        _servicio.Centros = [new(CentroSur, "Almacén Sur")];
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];

        var cut = await CargadaAsync();

        cut.FindAll("[data-accion=anadir-documento]").Should().ContainSingle("en «Almacén Sur» sí se puede publicar");
        cut.FindAll("[data-accion=editar-documento]").Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_un_rechazo_el_PDF_conserva_su_reserva_sin_volver_a_reservar_ni_esperar()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        _servicio.Respuesta = new ResultadoPublicacion("Otra persona ha publicado una versión: recarga el documento.");
        // Una reserva nueva que esperase hueco se quedaría aquí: tras un rechazo, el PDF conserva la que ya tenía (Codex, ronda 3).
        _servicio.AlPublicar = () => _presupuesto.Espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);

        await PulsarAsync(cut, "Publicar versión nueva").WaitAsync(Plazo);

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Otra persona ha publicado una versión"), Plazo);
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "el PDF que sigue elegido tiene su reserva, reducida otra vez al PDF");
        _presupuesto.Reservas.Should().Be(1, "la misma reserva de la lectura, sin otra");
        cut.Markup.Should().NotContain("Vuelve a elegir el documento PDF");
        _presupuesto.EsperasCanceladas.Should().Be(0, "nada espera hueco");
    }

    [Fact]
    public async Task Con_el_presupuesto_lleno_tras_un_rechazo_el_PDF_sigue_elegido_con_su_reserva()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        _servicio.Respuesta = new ResultadoPublicacion("Otra persona ha publicado una versión: recarga el documento.");
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);

        await PulsarAsync(cut, "Publicar versión nueva").WaitAsync(Plazo);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Otra persona ha publicado una versión"), Plazo);

        // El presupuesto REAL se llena tras el rechazo (otros formularios, otros Tenants): no queda ni un byte libre.
        var real = _presupuesto.Real;
        var lleno = await real.ReservarAsync(real.Maximo - real.Reservado);
        real.Reservado.Should().Be(real.Maximo, "control: el presupuesto real está lleno");

        cut.Markup.Should().Contain("Publicar la v6", "el modal sigue abierto");
        cut.Markup.Should().NotContain("Vuelve a elegir el documento PDF", "la reserva nunca se soltó: no hace falta hueco nuevo");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Publicar versión nueva").HasAttribute("disabled")
            .Should().BeFalse("el PDF sigue elegido y se puede volver a publicar");
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "el PDF retenido tiene su reserva");

        // Lleno, la reserva no puede crecer para cifrar: aviso de «vuelve a intentarlo» y el PDF sigue elegido.
        await PulsarAsync(cut, "Publicar versión nueva").WaitAsync(Plazo);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain(
            CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario), Plazo);
        _servicio.ReservaAlCifrar.Should().HaveCount(1, "el segundo intento no llega a cifrar");
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera);

        lleno.Dispose();
        _servicio.Respuesta = ResultadoPublicacion.Publicada(Guid.NewGuid());
        await PulsarAsync(cut, "Publicar versión nueva").WaitAsync(Plazo);
        _servicio.Versiones.Should().HaveCount(3);
        _servicio.Versiones[2].Archivo.Should().BeSameAs(_servicio.Versiones[0].Archivo);
        _presupuesto.Reservas.Should().Be(1);
        _presupuesto.Retenido.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_envio_se_interrumpe_sin_respuesta_se_devuelve_la_reserva(bool cancelar)
    {
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);
        _servicio.Puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guardado = cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());
        await cut.WaitForAssertionAsync(() => _servicio.Altas.Should().ContainSingle(), Plazo);
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "terminada la escritura, el Command en curso retiene solo el PDF");

        if (cancelar)
        {
            _servicio.Puerta.SetCanceled();
            // Blazor puede consumir la cancelación del EventCallback.
            try { await guardado.WaitAsync(Plazo); }
            catch (OperationCanceledException) { }
        }
        else
        {
            _servicio.Puerta.SetException(new IOException("Escritura interrumpida"));
            // El Dispatcher de bUnit no siempre devuelve la excepción del EventCallback a quien invoca (la tarea puede
            // terminar bien): lo que se comprueba es que, llegue o no, la reserva vuelve al presupuesto.
            try { await guardado.WaitAsync(Plazo); }
            catch (IOException) { }
        }

        _presupuesto.Reservas.Should().Be(1);
        _presupuesto.Retenido.Should().Be(0);
    }

    /// <summary>
    /// Decisión de la coordinadora (2026-12-12): mientras el PDF espera en el formulario solo se retiene el PDF; la misma
    /// reserva crece hasta el pico del guardado durante la escritura cifrada y, al terminarla, vuelve a cubrir solo el PDF,
    /// también mientras el Command confirma y cuando el PDF vuelve al formulario (Codex, #534 ronda 1).
    /// </summary>
    [Fact]
    public async Task Mientras_el_PDF_espera_en_el_formulario_solo_se_retiene_el_PDF()
    {
        _servicio.Respuesta = new ResultadoPublicacion("El archivo no es un PDF válido.");
        _servicio.Puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "elegido y sin publicar, la reserva cubre solo el PDF");

        var guardado = GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => _servicio.Altas.Should().ContainSingle(), Plazo);
        _servicio.ReservaAlCifrar.Should().Equal([PicoGuardado], "al cifrar, la misma reserva crece hasta el pico");
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "terminada la escritura, el Command en curso retiene solo el PDF");
        _presupuesto.Reservas.Should().Be(1, "crece la reserva de la lectura; no se pide otra");

        _servicio.Puerta.SetResult();
        await guardado.WaitAsync(Plazo);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("El archivo no es un PDF válido."), Plazo);
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "rechazada, el PDF vuelve al formulario con su reserva del PDF");
    }

    /// <summary>
    /// Presupuesto justo: la reserva del PDF no puede crecer hasta el cifrado. La publicación responde con el aviso de
    /// «vuelve a intentarlo» que ya existía, el formulario conserva el PDF con su reserva del PDF y, con hueco, se reintenta
    /// la misma selección (decisión de la coordinadora, 2026-12-12).
    /// </summary>
    [Fact]
    public async Task Sin_hueco_para_crecer_la_publicacion_avisa_y_conserva_la_seleccion()
    {
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);
        var real = _presupuesto.Real;
        var ocupado = await real.ReservarAsync(real.Maximo - real.Reservado - (PicoGuardado - RetenidoEnEspera) + 1);

        await GuardarDrawerAsync(cut);

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain(
            CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario), Plazo);
        cut.Markup.Should().Contain("se publica como v1", "el cajón sigue abierto");
        cut.Markup.Should().Contain("normas.pdf", "y conserva el PDF elegido");
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "la reserva sigue cubriendo solo el PDF");
        Toasts.Should().BeEmpty();

        ocupado.Dispose();
        _servicio.Respuesta = ResultadoPublicacion.Publicada(Guid.NewGuid());
        await GuardarDrawerAsync(cut);

        _servicio.Altas.Should().HaveCount(2);
        _servicio.Altas[1].Archivo.Should().BeSameAs(_servicio.Altas[0].Archivo, "se reintenta la misma selección");
        _presupuesto.Reservas.Should().Be(1, "sin volver a leer ni a reservar");
        _presupuesto.Retenido.Should().Be(0);
    }

    [Fact]
    public async Task Desmontar_la_pagina_con_una_publicacion_en_curso_no_retiene_el_PDF()
    {
        _servicio.Respuesta = new ResultadoPublicacion("El archivo no es un PDF válido.");
        _servicio.Puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);
        var guardado = GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => _servicio.Altas.Should().ContainSingle(), Plazo);

        var campo = typeof(InformacionDelCentroPagina).GetField("_archivo",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        campo.GetValue(cut.Instance).Should().BeNull("antes de devolver la reserva, el formulario ya debe haber soltado el PDF");
        _servicio.Altas.Single().Archivo.ReservaGuardado.Bytes.Should().Be(RetenidoEnEspera);
        await cut.InvokeAsync(() => cut.Instance.Dispose());
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "desmontar no suelta la reserva mientras el Command retiene el PDF (Codex, ronda 3)");
        _servicio.Puerta.SetResult();

        await guardado.WaitAsync(Plazo);
        _presupuesto.Retenido.Should().Be(0, "con el Command de vuelta, una página desmontada suelta la reserva del PDF rechazado");
        _alerta.Excepciones.Should().BeEmpty();
    }

    /// <summary>
    /// Durante la publicación se elige otro PDF y el Command la rechaza: el PDF rechazado no vuelve al formulario ni pisa el
    /// nuevo, y su reserva se devuelve; el formulario conserva el PDF nuevo con su reserva (revisión puente, ronda 1).
    /// </summary>
    [Fact]
    public async Task Un_rechazo_tras_elegir_otro_PDF_durante_la_publicacion_conserva_solo_el_nuevo()
    {
        _servicio.Respuesta = new ResultadoPublicacion("El archivo no es un PDF válido.");
        _servicio.Puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);
        var guardado = GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => _servicio.Altas.Should().ContainSingle(), Plazo);
        var rechazado = _servicio.Altas.Single().Archivo;

        await SubirAsync(cut);
        _presupuesto.Retenido.Should().Be(2L * RetenidoEnEspera, "la publicación conserva la suya y el PDF nuevo tiene otra");
        _servicio.Puerta.SetResult();
        await guardado.WaitAsync(Plazo);

        var campo = typeof(InformacionDelCentroPagina).GetField("_archivo",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var actual = campo.GetValue(cut.Instance).Should().BeOfType<ArchivoInformacion>().Subject;
        actual.Should().NotBeSameAs(rechazado, "el PDF rechazado no pisa el elegido después");
        rechazado.ReservaGuardado.Bytes.Should().Be(0, "la reserva del PDF rechazado vuelve al presupuesto");
        actual.ReservaGuardado.Bytes.Should().Be(RetenidoEnEspera);
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera);
    }

    [Fact]
    public async Task Un_alta_que_termina_tras_cerrar_y_abrir_otro_cajon_no_toca_el_formulario_nuevo()
    {
        _servicio.Puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);
        var primero = GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => _servicio.Altas.Should().ContainSingle(), Plazo);

        // Con el guardado en curso la X no cierra (salvo que tarde); el cajón aún puede cerrarse desde fuera («Salir y descartar» al navegar).
        // Después se abre otro «Añadir documento» con otro PDF.
        cut.Find(".drawer-cerrar").HasAttribute("aria-disabled").Should().BeTrue();
        await cut.InvokeAsync(() => cut.FindComponent<Drawer>().Instance.VisibleChanged.InvokeAsync(false));
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().NotContain("se publica como v1"), Plazo);
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await SubirAsync(cut);
        _presupuesto.Retenido.Should().Be(2L * RetenidoEnEspera,
            "el alta en curso conserva la reserva de su PDF hasta que vuelve el Command, y el cajón nuevo tiene la suya (Codex, ronda 3)");

        _servicio.Puerta.SetResult();
        await primero.WaitAsync(Plazo);

        await cut.WaitForAssertionAsync(() => Toasts.Should().ContainSingle(), Plazo);
        cut.Markup.Should().Contain("se publica como v1", "el cajón nuevo sigue abierto");
        cut.Markup.Should().Contain("normas.pdf", "y conserva su PDF");
        _presupuesto.Retenido.Should().Be(RetenidoEnEspera, "con su reserva; la del alta terminada se devuelve");
    }

    [Fact]
    public async Task Si_falla_la_lectura_de_los_Centros_el_aviso_se_ve_fuera_del_cajon_y_Reintentar_los_vuelve_a_leer()
    {
        // Un fallo transitorio no deja la publicación oculta hasta volver a entrar (Codex, ronda 3).
        var centros = _servicio.Centros;
        _servicio.Centros = null;
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        var cut = await CargadaAsync();

        cut.Find("[data-pieza=error-centros]").TextContent.Should().Contain("No se pudieron cargar los Centros");
        cut.FindAll("[data-accion=anadir-documento]").Should().BeEmpty();

        _servicio.Centros = centros;
        await cut.Find("[data-accion=reintentar-centros]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-accion=anadir-documento]").Should().ContainSingle(), Plazo);
        cut.FindAll("[data-pieza=error-centros]").Should().BeEmpty();
        cut.FindAll("[data-accion=editar-documento]").Should().ContainSingle();
    }

    [Fact]
    public async Task Los_dos_avisos_comparten_el_reintento_de_Centros_en_curso()
    {
        var centros = _servicio.Centros;
        _servicio.Centros = null;
        _servicio.Documentos = null;
        var cut = await CargadaAsync();
        _servicio.Centros = centros;
        _servicio.Documentos = [];
        _servicio.PuertaCentros = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var primero = cut.Find("[data-accion=reintentar-centros]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => _servicio.LecturasCentros.Should().Be(2), Plazo);
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs()).WaitAsync(Plazo);
        _servicio.PuertaCentros.SetResult();
        await primero.WaitAsync(Plazo);

        _servicio.Lecturas.Should().Be(2);
        _servicio.LecturasCentros.Should().Be(2, "una lectura inicial y un solo reintento");
        cut.FindAll("[data-accion=anadir-documento]").Should().ContainSingle();
    }

    [Fact]
    public async Task Reintentar_la_lista_vuelve_a_leer_tambien_los_Centros_que_fallaron()
    {
        var centros = _servicio.Centros;
        _servicio.Centros = null;
        _servicio.Documentos = null;
        var cut = await CargadaAsync();
        cut.Markup.Should().Contain("No se pudo cargar la información del Centro");

        _servicio.Centros = centros;
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        // El «Reintentar» de la lista, no el del aviso de Centros.
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-accion=anadir-documento]").Should().ContainSingle(), Plazo);
        cut.FindAll("[data-pieza=error-centros]").Should().BeEmpty();
    }
}
