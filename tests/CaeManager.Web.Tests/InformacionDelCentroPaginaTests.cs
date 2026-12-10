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
        _servicio.Retenido = () => _presupuesto.Retenido;
    }

    private readonly PresupuestoQueCuenta _presupuesto = new();

    /// <summary>El presupuesto real, con las reservas que entregó a la vista: lo retenido es la suma de las vivas.</summary>
    private sealed class PresupuestoQueCuenta : CaeManager.Application.Common.IPresupuestoMemoriaDocumentos
    {
        private readonly CaeManager.Application.Common.PresupuestoMemoriaDocumentos _real = new(
            Microsoft.Extensions.Options.Options.Create(new CaeManager.Application.Common.OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        private readonly List<CaeManager.Application.Common.ReservaMemoriaDocumentos> _reservas = [];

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

        /// <summary>Lo retenido en el presupuesto en el momento de cada publicación: debe ser 0 (el almacén reserva por su cuenta).</summary>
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

        public Task<CentrosParaPublicar?> CentrosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Centros is null ? null : PuedePublicar ? new CentrosParaPublicar(true, Centros) : CentrosParaPublicar.SinPublicacion);

        public async Task<ResultadoPublicacion> PublicarAsync(
            Guid centroId, string nombre, TipoInformacion tipo, ModalidadInformacion modalidad, ArchivoInformacion archivo,
            CancellationToken cancellationToken = default)
        {
            RetenidoAlPublicar.Add(Retenido());
            AlPublicar?.Invoke();
            Altas.Add((centroId, nombre, tipo, modalidad, archivo));
            if (Puerta is { } puerta)
                await puerta.Task;
            return Respuesta;
        }

        public async Task<ResultadoPublicacion> PublicarVersionAsync(
            Guid documentoId, Guid token, ArchivoInformacion archivo, string cambio, CancellationToken cancellationToken = default)
        {
            RetenidoAlPublicar.Add(Retenido());
            AlPublicar?.Invoke();
            Versiones.Add((documentoId, token, archivo, cambio));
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
    public async Task Si_la_lectura_falla_lo_dice_y_ofrece_reintentar()
    {
        _servicio.Documentos = null;

        var cut = await CargadaAsync();

        cut.Markup.Should().Contain("No se pudo cargar la información del Centro");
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

        cut.Find("[data-campo=centro] select").Change(CentroNorte.ToString());
        await EscribirAsync(cut, "input[data-campo=titulo]", "  Plan de evacuación  ");
        cut.Find("[data-campo=tipo] select").Change(nameof(TipoInformacion.OtraInstruccion));
        cut.FindAll("input[name=modalidad-informacion]")[1].Change(true);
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
            .Contain("Documento añadido en la v1. Se pide el acuse a 1 Empresa contratista."), Plazo);
        cut.Find("[data-pieza=detalle-documento]").TextContent.Should().Contain("Plan de evacuación");
        _presupuesto.Reservas.Should().Be(1, "el PDF se lee con reserva del presupuesto de memoria");
        _presupuesto.Retenido.Should().Be(0, "publicado el documento, su memoria se devuelve");
        _servicio.RetenidoAlPublicar.Should().Equal([0L], "la reserva se suelta antes de publicar");
    }

    [Fact]
    public async Task Editar_documento_revisa_la_publicacion_y_publica_la_version_nueva_con_el_token_visto()
    {
        var token = Guid.NewGuid();
        var documento = Documento("Normas de seguridad del Centro", alDia: true, token);
        _servicio.Documentos = [documento];
        // Lo persistido: la v6 con su plazo (el 16/12, no el de «hoy + 7» con el reloj de ahora) y dos Empresas contratistas,
        // no la que se vio al abrir el cajón (Codex, ronda 1).
        var persistida = documento with
        {
            Version = "v6",
            Numero = 6,
            Vence = new DateOnly(2026, 12, 16),
            Empresas = [.. documento.Empresas, new AcuseEmpresaContratista("Electro Aragón S.L.", false, "Acuse pendiente", "")],
        };
        _servicio.AlPublicar = () => _servicio.Documentos = [persistida];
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
        await cut.WaitForAssertionAsync(() => Toasts.Select(t => t.Mensaje).Should()
            .Contain("v6 publicada. Las 2 Empresas contratistas tienen hasta el 16/12/2026 para el nuevo acuse."), Plazo);
        _presupuesto.Retenido.Should().Be(0);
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
        _servicio.RetenidoAlPublicar.Should().Equal([0L], "la reserva se suelta antes de publicar");
        _presupuesto.Reservas.Should().Be(2, "tras el rechazo se vuelve a reservar");
        _presupuesto.Retenido.Should().Be(Pdf.Length, "el PDF sigue elegido con una sola reserva viva, ajustada a su tamaño");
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
    public async Task Sin_hueco_para_volver_a_reservar_tras_un_rechazo_el_modal_conserva_el_motivo_y_no_publica()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        _servicio.Respuesta = new ResultadoPublicacion("Otra persona ha publicado una versión: recarga el documento.");
        _servicio.AlPublicar = () => _presupuesto.SinHueco = true;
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
        cut.Markup.Should().Contain("Publicar la v6", "el modal no se cierra ni reabre el cajón por su cuenta");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Publicar versión nueva").HasAttribute("disabled")
            .Should().BeTrue("sin PDF retenido no hay nada que publicar");
        cut.Find("[data-pieza=sin-pdf]").TextContent.Should().Be("Vuelve a elegir el documento PDF: cierra y abre «Editar documento».",
            "el motivo se ve como texto, no solo en el title del botón");
        _presupuesto.Retenido.Should().Be(0);
        _servicio.Versiones.Should().ContainSingle();
    }

    [Fact]
    public async Task Cerrar_el_modal_con_la_X_mientras_se_publica_no_reabre_nada_al_llegar_el_rechazo()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        _servicio.Respuesta = new ResultadoPublicacion("Otra persona ha publicado una versión: recarga el documento.");
        _servicio.Puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);

        var publicacion = PulsarAsync(cut, "Publicar versión nueva");
        await cut.WaitForAssertionAsync(() => _servicio.Versiones.Should().ContainSingle(), Plazo);
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        await DescartarAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().NotContain("Publicar la v6"), Plazo);

        _servicio.Puerta.SetResult();
        await publicacion;

        cut.WaitForAssertion(() => _servicio.Lecturas.Should().Be(2), Plazo);
        cut.Markup.Should().NotContain("Publicar la v6", "el modal descartado no vuelve");
        cut.Markup.Should().NotContain("Qué cambia en la versión", "ni se reabre el cajón");
        _presupuesto.Retenido.Should().Be(0, "el PDF descartado no se vuelve a reservar");
    }

    [Fact]
    public async Task Tras_un_conflicto_reeditar_parte_de_la_version_y_el_token_recargados()
    {
        var tokenViejo = Guid.NewGuid();
        var tokenNuevo = Guid.NewGuid();
        var vigente = Documento("Normas de seguridad del Centro", alDia: true, tokenViejo);
        _servicio.Documentos = [vigente];
        _servicio.Respuesta = new ResultadoPublicacion("Otra persona ha publicado una versión: recarga el documento.");
        // Otra Gestora CAE publicó la v6: la recarga tras el rechazo ya la trae, con su token.
        _servicio.AlPublicar = () => _servicio.Documentos = [vigente with { Version = "v6", Numero = 6, Token = tokenNuevo }];
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);
        await PulsarAsync(cut, "Publicar versión nueva");
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Otra persona ha publicado una versión"), Plazo);

        await PulsarAsync(cut, "Cancelar publicación");
        await DescartarAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().NotContain("Publicar la v6"), Plazo);
        _servicio.AlPublicar = null;
        _servicio.Respuesta = ResultadoPublicacion.Publicada(vigente.Id);
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v7"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v7"), Plazo);
        await PulsarAsync(cut, "Publicar versión nueva");

        await cut.WaitForAssertionAsync(() => _servicio.Versiones.Should().HaveCount(2), Plazo);
        _servicio.Versiones.Select(v => v.Token).Should().Equal(tokenViejo, tokenNuevo);
    }

    [Fact]
    public async Task Sin_hueco_tras_un_rechazo_al_anadir_lo_dice_en_el_campo_PDF()
    {
        _servicio.Respuesta = new ResultadoPublicacion("El archivo no es un PDF válido.");
        _servicio.AlPublicar = () => _presupuesto.SinHueco = true;
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);

        await GuardarDrawerAsync(cut);

        await cut.WaitForAssertionAsync(() => cut.Find("[data-error=pdf]").TextContent.Should()
            .Be(CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario), Plazo);
        cut.Markup.Should().Contain("Ningún documento subido");
        _presupuesto.Retenido.Should().Be(0);
    }

    [Fact]
    public async Task Sin_Centros_Anadir_documento_dice_por_que_no_se_puede_guardar()
    {
        _servicio.Centros = [];
        var cut = await CargadaAsync();

        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("No hay Centros dados de alta."), Plazo);
        cut.Find(".drawer-pie .boton-primario").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Sin_Empresas_contratistas_no_habla_de_cero_Empresas()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true) with { Empresas = [] }];
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        cut.FindAll("[data-pieza=reabre]").Should().BeEmpty();
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);
        cut.Markup.Should().NotContain("0 Empresas");

        await PulsarAsync(cut, "Publicar versión nueva");

        await cut.WaitForAssertionAsync(() => Toasts.Select(t => t.Mensaje).Should().Contain("v6 publicada."), Plazo);
    }

    [Fact]
    public async Task Sin_permiso_de_escritura_no_ofrece_anadir_ni_editar()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];

        var cut = await CargadaAsync();

        cut.FindAll("[data-accion=anadir-documento]").Should().BeEmpty();
        cut.FindAll("[data-accion=editar-documento]").Should().BeEmpty();
        cut.Find("[data-pieza=detalle-documento]").TextContent.Should().Contain("Normas de seguridad del Centro");
    }

    [Fact]
    public async Task Usa_la_cabecera_sin_antetitulo()
    {
        _servicio.Documentos = [Documento("Riesgos de la zona de muelles", alDia: true)];

        var cut = await CargadaAsync();

        cut.Find("h1").TextContent.Should().Contain("Información del Centro");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_poder_publicar_no_ofrece_anadir_ni_editar()
    {
        // Papel Outbound o rol sin escritura en el lado del Tenant TCE: la Query de Centros responde sin publicación.
        _servicio.PuedePublicar = false;
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];

        var cut = await CargadaAsync();

        cut.FindAll("[data-accion=anadir-documento]").Should().BeEmpty();
        cut.FindAll("[data-accion=editar-documento]").Should().BeEmpty();
        cut.Find("[data-pieza=detalle-documento]").TextContent.Should().Contain("Normas de seguridad del Centro");
    }

    [Fact]
    public async Task Cerrar_el_modal_con_la_X_mientras_se_espera_hueco_tras_un_rechazo_cancela_la_espera_y_no_retiene_el_PDF()
    {
        _servicio.Documentos = [Documento("Normas de seguridad del Centro", alDia: true)];
        _servicio.Respuesta = new ResultadoPublicacion("Otra persona ha publicado una versión: recarga el documento.");
        var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Tras el rechazo, el presupuesto está lleno: volver a reservar el PDF espera hueco.
        _servicio.AlPublicar = () => _presupuesto.Espera = espera;
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=editar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Qué cambia en la versión v6"), Plazo);
        await EscribirAsync(cut, "input[data-campo=cambio]", "Nuevo punto de encuentro");
        await SubirAsync(cut);
        await GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Publicar la v6"), Plazo);

        var publicacion = PulsarAsync(cut, "Publicar versión nueva");
        await cut.WaitForAssertionAsync(() => _servicio.Versiones.Should().ContainSingle(), Plazo);
        _presupuesto.Retenido.Should().Be(0, "mientras espera hueco, el PDF no tiene reserva");

        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        await DescartarAsync(cut);

        await cut.WaitForAssertionAsync(() => _presupuesto.EsperasCanceladas.Should().Be(1, "la X cancela la espera de hueco"), Plazo);
        espera.SetResult();
        await publicacion;
        _presupuesto.Reservas.Should().Be(1, "solo la lectura inicial reservó: la espera cancelada no reserva al abrirse hueco");
        _presupuesto.Retenido.Should().Be(0);
        _alerta.Excepciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Desmontar_la_pagina_mientras_se_espera_hueco_tras_un_rechazo_cancela_la_espera()
    {
        _servicio.Respuesta = new ResultadoPublicacion("El archivo no es un PDF válido.");
        _servicio.AlPublicar = () => _presupuesto.Espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await CargadaAsync();
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await EscribirAsync(cut, "input[data-campo=titulo]", "Plan de evacuación");
        await SubirAsync(cut);
        var guardado = GuardarDrawerAsync(cut);
        await cut.WaitForAssertionAsync(() => _servicio.Altas.Should().ContainSingle(), Plazo);

        await cut.InvokeAsync(() => cut.Instance.Dispose());

        await guardado;
        _presupuesto.EsperasCanceladas.Should().Be(1, "el desmontaje cancela la espera de hueco");
        _presupuesto.Retenido.Should().Be(0);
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

        // Se cierra con la X mientras se guarda y se abre otro «Añadir documento» con otro PDF.
        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        await DescartarAsync(cut);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().NotContain("se publica como v1"), Plazo);
        await cut.Find("[data-accion=anadir-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("se publica como v1"), Plazo);
        await SubirAsync(cut);
        var retenidoNuevo = _presupuesto.Retenido;
        retenidoNuevo.Should().BePositive();

        _servicio.Puerta.SetResult();
        await primero;

        await cut.WaitForAssertionAsync(() => Toasts.Should().ContainSingle(), Plazo);
        cut.Markup.Should().Contain("se publica como v1", "el cajón nuevo sigue abierto");
        cut.Markup.Should().Contain("normas.pdf", "y conserva su PDF");
        _presupuesto.Retenido.Should().Be(retenidoNuevo, "con su reserva");
    }
}
