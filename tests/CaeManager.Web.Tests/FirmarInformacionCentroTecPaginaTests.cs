using CaeManager.Web.Tests.Email;
using Microsoft.Extensions.Logging;
using Bunit;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// «Firmar información del Centro» del Tenant TEC (tarjeta 24, B-29 PR 4), un test por estado: sin información publicada,
/// publicada sin acuse, con acuse y versión nueva tras el acuse; y las dos modalidades (firmado con nombre y cargo, o de
/// lectura). Recorte aprobado por Chris el 2026-12-10: sin bloqueo CA-8, sin declaración por Trabajador (Q-21) y sin «Guardar
/// firmas» global. Qué Centros ve y quién puede acusar lo deciden los Commands y las consultas (Application e integración).
/// </summary>
public sealed class FirmarInformacionCentroTecPaginaTests : BunitContext
{
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(5);
    private static readonly byte[] Pdf = "%PDF-1.4 prueba"u8.ToArray();
    private static readonly DateTime Publicada = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Acusada = new(2026, 12, 5, 10, 30, 0, DateTimeKind.Utc);
    private static readonly DateOnly Vence = new(2026, 12, 10);

    private readonly ServicioFalso _servicio = new();

    public FirmarInformacionCentroTecPaginaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddScoped<IInformacionCentroTenantTec>(_ => _servicio);
    }

    private sealed class ServicioFalso : IInformacionCentroTenantTec
    {
        public IReadOnlyList<InformacionCentroTecFilaDto> Filas { get; set; } = [];
        public List<(Guid Version, string? Nombre, string? Cargo)> Acuses { get; } = [];
        public string? ErrorAlAcusar { get; set; }
        public bool AgotarTiempoAcuse { get; set; }
        public bool AgotarTiempoDescarga { get; set; }
        public bool FallaLaLectura { get; set; }
        public PdfInformacionCentro? Descarga { get; set; } = new(Pdf, "normas.pdf");

        // Una recarga controlada: la próxima lectura espera a que el test la libere (la carrera del acuse en vuelo).
        public TaskCompletionSource<IReadOnlyList<InformacionCentroTecFilaDto>>? Puerta { get; set; }

        public Task<IReadOnlyList<InformacionCentroTecFilaDto>> ListarAsync(CancellationToken ct = default)
        {
            if (Puerta is { } puerta)
            {
                Puerta = null;
                return puerta.Task;
            }

            return FallaLaLectura ? throw new InvalidOperationException("detalle-interno-del-fallo") : Task.FromResult(Filas);
        }

        public Task<ResultadoAcuseInformacion> AcusarAsync(Guid versionId, string? firmanteNombre, string? firmanteCargo, CancellationToken ct = default)
        {
            Acuses.Add((versionId, firmanteNombre, firmanteCargo));
            if (AgotarTiempoAcuse)
                throw new TaskCanceledException("Tiempo agotado", new TimeoutException());
            if (ErrorAlAcusar is not null)
                return Task.FromResult(new ResultadoAcuseInformacion(ErrorAlAcusar));

            // Como la base: la misma fila, ahora con su acuse.
            Filas = Filas.Select(f => f.VersionId == versionId
                ? f with { AcusadoEnUtc = Acusada, FirmanteNombre = firmanteNombre, FirmanteCargo = firmanteCargo }
                : f).ToList();
            return Task.FromResult(new ResultadoAcuseInformacion(null));
        }

        public List<Guid> Descargas { get; } = [];

        public Task<PdfInformacionCentro?> DescargarAsync(Guid versionId, CancellationToken ct = default)
        {
            Descargas.Add(versionId);
            if (AgotarTiempoDescarga)
                throw new TaskCanceledException("Tiempo agotado", new TimeoutException());
            return Task.FromResult(Descarga);
        }
    }

    private static InformacionCentroTecFilaDto Fila(
        string nombre = "Información de riesgos", int numero = 1, ModalidadAcuseInformacion modalidad = ModalidadAcuseInformacion.Firmado,
        DateTime? acusadoEnUtc = null, string? firmante = null, string? cargo = null, Guid? version = null, Guid? documento = null,
        TipoInformacionCentro tipo = TipoInformacionCentro.InformacionRiesgos) =>
        new(documento ?? Guid.NewGuid(), version ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Planta Zaragoza Norte", nombre,
            tipo, modalidad, numero, Publicada, Vence, new string('a', 64),
            acusadoEnUtc, firmante, cargo);

    private IRenderedComponent<FirmarInformacionCentro> Mostrar(params InformacionCentroTecFilaDto[] filas)
    {
        _servicio.Filas = filas;
        var cut = Render<FirmarInformacionCentro>();
        if (filas.Length > 0)
            cut.WaitForAssertion(() => cut.FindAll("[data-version]").Should().ContainSingle(), Plazo);
        return cut;
    }

    // CampoTexto aplica lo escrito con retardo o al perder el foco, como al pulsar un botón.
    private static async Task EscribirAsync(IRenderedComponent<FirmarInformacionCentro> cut, string selector, string texto)
    {
        await cut.Find(selector).InputAsync(new ChangeEventArgs { Value = texto });
        await cut.Find(selector).BlurAsync(new FocusEventArgs());
    }

    [Theory]
    [InlineData(ModalidadAcuseInformacion.Firmado, "Firma recibida")]
    [InlineData(ModalidadAcuseInformacion.Leido, "Lectura registrada")]
    public async Task Si_la_relectura_falla_tras_el_acuse_se_confirma_lo_recibido_y_no_se_vuelve_a_pedir(
        ModalidadAcuseInformacion modalidad, string confirmacion)
    {
        var cut = Mostrar(Fila(modalidad: modalidad));
        if (modalidad == ModalidadAcuseInformacion.Firmado)
        {
            await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
            await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        }
        cut.Find("input[data-campo=leido]").Change(true);
        _servicio.FallaLaLectura = true;

        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=estado-acuse] [role=status]").TextContent.Trim()
            .Should().Be(confirmacion), Plazo);
        cut.FindAll("[data-pieza=formulario-acuse]").Should().BeEmpty();
        _servicio.Acuses.Should().ContainSingle();
    }

    [Fact]
    public void Sin_informacion_publicada_lo_dice_sin_formulario()
    {
        var cut = Mostrar();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Ningún Centro ha publicado información"));
        cut.FindAll("[data-pieza=subtitulo]").Should().BeEmpty("sin subtítulo: no consta aprobado");
        cut.FindAll("[data-pieza=visor]").Should().BeEmpty();
        cut.FindAll("[data-pieza=formulario-acuse]").Should().BeEmpty();
        cut.FindAll("[data-accion=acusar]").Should().BeEmpty();
        cut.FindAll("[data-accion=descargar-documento]").Should().BeEmpty();
    }

    [Fact]
    public async Task Publicada_sin_acuse_pide_nombre_cargo_y_lectura_antes_de_poder_firmar()
    {
        var fila = Fila();
        var cut = Mostrar(fila);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Should()
            .Contain("Pendiente de firmar · vence el 10/12/2026"));
        cut.Find("[data-pieza=datos-version]").TextContent.Trim().Should().Be("Información de riesgos · versión 1 · publicada el 03/12/2026");
        cut.FindAll("[data-pieza=version-nueva]").Should().BeEmpty("la v1 no reabre ningún acuse anterior");
        cut.Find("[data-accion=acusar]").TextContent.Trim().Should().Be("Firmar información");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("falta todo");

        await EscribirAsync(cut, "input[data-campo=nombre]", "  Javier Lacasa Pérez ");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("falta marcar «He leído y recibido la información»");

        cut.Find("input[data-campo=leido]").Change(true);
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeFalse();
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => _servicio.Acuses.Should().ContainSingle(), Plazo);
        _servicio.Acuses.Single().Should().Be((fila.VersionId, "Javier Lacasa Pérez", "Administrador"));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Should().Contain("Firmado 05/12/2026 por Javier Lacasa Pérez, Administrador"), Plazo);
        cut.FindAll("[data-pieza=formulario-acuse]").Should().BeEmpty("un acuse registrado no se vuelve a firmar");
    }

    [Fact]
    public void Con_acuse_enseña_quien_firmo_y_cuando_y_no_ofrece_firmar()
    {
        var cut = Mostrar(Fila(acusadoEnUtc: Acusada, firmante: "Javier Lacasa Pérez", cargo: "Administrador"));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Firmado 05/12/2026 por Javier Lacasa Pérez, Administrador"));
        cut.FindAll("[data-pieza=formulario-acuse]").Should().BeEmpty();
        cut.FindAll("[data-accion=acusar]").Should().BeEmpty();
        cut.FindAll("[data-pieza=version-nueva]").Should().BeEmpty();
        cut.Find("[data-accion=descargar-documento]").Should().NotBeNull("el documento acusado se puede volver a leer");
    }

    [Fact]
    public void Con_acuse_firmado_sin_nombre_enseña_solo_la_fecha()
    {
        var cut = Mostrar(Fila(acusadoEnUtc: Acusada));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Firmado 05/12/2026"));
    }

    [Fact]
    public void Con_acuse_firmado_sin_cargo_enseña_el_nombre_sin_coma()
    {
        var cut = Mostrar(Fila(acusadoEnUtc: Acusada, firmante: "Javier Lacasa Pérez"));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Firmado 05/12/2026 por Javier Lacasa Pérez"));
    }

    // Las tres fórmulas del acuse, exactas, en catalán (misma forma de fijar la cultura que CarnesTenantTecTests).
    [Fact]
    public void En_catalan_el_acuse_firmado_con_nombre_y_cargo_sale_en_catalan()
    {
        EnCatalan(() =>
        {
            var cut = Mostrar(Fila(acusadoEnUtc: Acusada, firmante: "Javier Lacasa Pérez", cargo: "Administrador"));
            cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Signat 05/12/2026 per Javier Lacasa Pérez, Administrador"));
        });
    }

    [Fact]
    public void En_catalan_el_acuse_firmado_sin_firmante_sale_en_catalan()
    {
        EnCatalan(() =>
        {
            var cut = Mostrar(Fila(acusadoEnUtc: Acusada));
            cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Signat 05/12/2026"));
        });
    }

    [Fact]
    public void En_catalan_el_acuse_de_lectura_sale_en_catalan()
    {
        EnCatalan(() =>
        {
            var cut = Mostrar(Fila(modalidad: ModalidadAcuseInformacion.Leido, acusadoEnUtc: Acusada));
            cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Llegit 05/12/2026"));
        });
    }

    private static void EnCatalan(Action comprobacion)
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            comprobacion();
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    [Fact]
    public void La_firma_de_200_mas_200_caracteres_va_en_una_insignia_que_parte_el_texto_en_lugar_de_desbordar()
    {
        // Los dos campos admiten AcuseInformacionCentro.LongitudMaximaFirmante (200): una firma válida de ese tamaño no cabe en una línea.
        var nombre = new string('N', AcuseInformacionCentro.LongitudMaximaFirmante);
        var cargo = new string('C', AcuseInformacionCentro.LongitudMaximaFirmante);
        var cut = Mostrar(Fila(acusadoEnUtc: Acusada, firmante: nombre, cargo: cargo));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse] [data-pieza=pastilla]").TextContent.Trim()
            .Should().Be($"Firmado 05/12/2026 por {nombre}, {cargo}"));
        var insignia = cut.Find("[data-pieza=estado-acuse] [data-pieza=pastilla]");
        insignia.ClassList.Should().Contain("badge", "sigue siendo la insignia del sistema de diseño")
            .And.Contain("ic-acuse-texto", "la clase local que permite el ajuste de línea");

        // La clase no vale sin su regla: el CSS aislado de la página debe quitarle el white-space: nowrap de la insignia global y
        // dejar partir el texto sin huecos. (Se lee la hoja de la página: bUnit no aplica CSS.)
        var regla = ReglaCss(".ic-estado ::deep .ic-acuse-texto");
        regla.Should().MatchRegex(@"(^|;|\s)white-space\s*:\s*normal\s*;");
        regla.Should().MatchRegex(@"(^|;|\s)overflow-wrap\s*:\s*anywhere\s*;");
    }

    private static string ReglaCss(string selector)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("se necesita la raíz del repositorio");
        var css = File.ReadAllText(Path.Combine(dir!, "src", "CaeManager.Web", "Features", "Inbound", "TenantTec", "Pages", "FirmarInformacionCentro.razor.css"));
        css = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(css, @"(?<sel>[^{}]+)\{(?<c>[^{}]*)\}"))
        {
            if (System.Text.RegularExpressions.Regex.Replace(m.Groups["sel"].Value, @"\s+", " ").Trim() == selector)
                return m.Groups["c"].Value;
        }

        throw new Xunit.Sdk.XunitException($"No hay una regla con el selector «{selector}» en FirmarInformacionCentro.razor.css.");
    }

    [Fact]
    public async Task Una_version_nueva_tras_el_acuse_vuelve_a_pedir_la_firma()
    {
        // La v1 estaba acusada; la versión vigente es ya la v2 y, al ser otra versión, llega sin acuse.
        var fila = Fila(numero: 2);
        var cut = Mostrar(fila);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Should().Contain("Pendiente de firmar · vence el 10/12/2026"));
        // Sin el acuse anterior en la Query no se afirma ninguna firma previa: ni «vuelve a firmar» ni «Tu acuse anterior».
        cut.FindAll("[data-pieza=version-nueva]").Should().BeEmpty();
        cut.Markup.Should().NotContain("vuelve a firmar");
        cut.Find("[data-pieza=datos-version]").TextContent.Should().Contain("versión 2");
        cut.Find("[data-pieza=estado-acuse]").TextContent.Should().NotContain(" por ", "el firmante de la versión anterior no se arrastra a la nueva");
        cut.Find("[data-pieza=formulario-acuse]").Should().NotBeNull();
        cut.Markup.Should().NotContain("Tu acuse anterior");

        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => _servicio.Acuses.Should().ContainSingle().Which.Version.Should().Be(fila.VersionId), Plazo);
    }

    [Fact]
    public async Task En_modalidad_de_lectura_no_pide_firmante_y_acusa_sin_nombre_ni_cargo()
    {
        var fila = Fila(modalidad: ModalidadAcuseInformacion.Leido);
        var cut = Mostrar(fila);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Should()
            .Contain("Acuse pendiente · vence el 10/12/2026"));
        cut.FindAll("input[data-campo=nombre]").Should().BeEmpty();
        cut.FindAll("input[data-campo=cargo]").Should().BeEmpty();
        cut.Find("[data-accion=acusar]").TextContent.Trim().Should().Be("Firmar información", "la modalidad de lectura reutiliza el verbo aprobado; solo cambia el estado resultante");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue();

        cut.Find("input[data-campo=leido]").Change(true);
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => _servicio.Acuses.Should().ContainSingle(), Plazo);
        _servicio.Acuses.Single().Should().Be((fila.VersionId, null, null));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Should().Contain("Leído 05/12/2026"), Plazo);
        cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Leído 05/12/2026", "en Leído no hay firmante");
    }

    [Fact]
    public async Task Si_el_acuse_falla_lo_dice_y_conserva_el_formulario()
    {
        _servicio.ErrorAlAcusar = "La versión ya no es la vigente.";
        var cut = Mostrar(Fila());

        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-acuse]").TextContent.Should().Contain("No pudimos guardar los cambios"), Plazo);
        cut.Find("[data-pieza=error-acuse]").TextContent.Should().NotContain("La versión ya no es la vigente", "el texto del Command no se enseña tal cual");
        cut.Find("[data-pieza=formulario-acuse]").Should().NotBeNull();
    }

    [Fact]
    public async Task Firmar_exige_nombre_y_cargo_con_texto_cada_uno_ademas_de_la_casilla()
    {
        var cut = Mostrar(Fila());
        cut.Find("input[data-campo=leido]").Change(true);

        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("falta el cargo");

        await EscribirAsync(cut, "input[data-campo=nombre]", string.Empty);
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("falta el nombre");

        await EscribirAsync(cut, "input[data-campo=nombre]", "   ");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("un nombre de solo espacios no cuenta");

        await EscribirAsync(cut, "input[data-campo=nombre]", "\u200B\u200D");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("un nombre de solo caracteres invisibles no cuenta");

        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeFalse();
        _servicio.Acuses.Should().BeEmpty();
    }

    [Fact]
    public async Task Cambiar_de_pestana_no_arrastra_nombre_cargo_ni_la_casilla_al_otro_documento()
    {
        var cut = Mostrar(Fila("Información de riesgos"), Fila("Medidas de emergencia", tipo: TipoInformacionCentro.MedidasEmergencia));
        cut.WaitForAssertion(() => cut.FindAll("[role=tab]").Should().HaveCount(2));
        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);

        cut.FindAll("[role=tab]").Single(p => p.TextContent.Contains("Medidas de emergencia")).Click();

        cut.WaitForAssertion(() => cut.Find("section.ic-documento").GetAttribute("aria-label").Should().Be("Medidas de emergencia"));
        cut.Find("input[data-campo=nombre]").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Find("input[data-campo=cargo]").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Find("input[data-campo=leido]").HasAttribute("checked").Should().BeFalse("firmar el otro documento exige leerlo");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_acuse_falla_por_una_version_nueva_la_pantalla_recarga_y_enseña_la_vigente()
    {
        var cut = Mostrar(Fila(numero: 1));
        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);

        // Mientras tanto se publicó la v2: el Command rechaza la v1 y la lectura ya devuelve la v2.
        _servicio.ErrorAlAcusar = "Esta versión ya no está vigente.";
        _servicio.Filas = [Fila(numero: 2)];
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=datos-version]").TextContent.Should().Contain("versión 2"), Plazo);
        cut.Find("[data-pieza=error-acuse]").TextContent.Should().Contain("No pudimos guardar los cambios");
        cut.Find("input[data-campo=leido]").HasAttribute("checked").Should().BeFalse("la versión nueva se vuelve a leer antes de firmarla");
    }

    [Fact]
    public async Task Mientras_se_recarga_tras_el_acuse_no_se_cambia_de_pestana_ni_se_marca_la_casilla_y_la_version_nueva_llega_sin_leer()
    {
        var emergencia = Guid.NewGuid();
        var riesgos = Fila("Información de riesgos", documento: Guid.NewGuid());
        var cut = Mostrar(riesgos, Fila("Medidas de emergencia", documento: emergencia, tipo: TipoInformacionCentro.MedidasEmergencia));
        cut.WaitForAssertion(() => cut.FindAll("[role=tab]").Should().HaveCount(2));
        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);

        // El acuse se registra, pero la recarga posterior queda en vuelo; entretanto se publica la v2 del mismo documento.
        var recarga = new TaskCompletionSource<IReadOnlyList<InformacionCentroTecFilaDto>>();
        _servicio.Puerta = recarga;
        var clic = cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("input[data-campo=leido]").HasAttribute("disabled").Should().BeTrue("con una operación en curso la casilla no cambia"), Plazo);
        cut.Find("input[data-campo=nombre]").HasAttribute("disabled").Should().BeTrue("lo que se escriba ahora no llegaría al acuse ya enviado");
        cut.Find("input[data-campo=cargo]").HasAttribute("disabled").Should().BeTrue();

        cut.FindAll("[role=tab]").Single(p => p.TextContent.Contains("Medidas de emergencia")).Click();
        cut.Find("section.ic-documento").GetAttribute("aria-label").Should().Be("Información de riesgos", "con una operación en curso no se cambia de pestaña");

        recarga.SetResult([riesgos with { VersionId = Guid.NewGuid(), Numero = 2 }, Fila("Medidas de emergencia", documento: emergencia, tipo: TipoInformacionCentro.MedidasEmergencia)]);
        await clic;

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=datos-version]").TextContent.Should().Contain("versión 2"), Plazo);
        cut.Find("section.ic-documento").GetAttribute("aria-label").Should().Be("Información de riesgos");
        cut.Find("input[data-campo=leido]").HasAttribute("checked").Should().BeFalse("la versión nueva no se ha leído");
        cut.Find("input[data-campo=nombre]").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Con_varios_documentos_un_acuse_fallido_por_version_nueva_sigue_en_el_mismo_documento_sin_arrastrar_lo_tecleado()
    {
        var emergencia = Guid.NewGuid();
        var cut = Mostrar(Fila("Información de riesgos"),
            Fila("Medidas de emergencia", documento: emergencia, tipo: TipoInformacionCentro.MedidasEmergencia));
        cut.WaitForAssertion(() => cut.FindAll("[role=tab]").Should().HaveCount(2));
        cut.FindAll("[role=tab]").Single(p => p.TextContent.Contains("Medidas de emergencia")).Click();
        cut.WaitForAssertion(() => cut.Find("section.ic-documento").GetAttribute("aria-label").Should().Be("Medidas de emergencia"));
        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);

        // Se publica la v2 de «Medidas de emergencia»: otro VersionId, mismo documento, y la lectura ya no devuelve la v1.
        _servicio.ErrorAlAcusar = "Esta versión ya no está vigente.";
        _servicio.Filas = [Fila("Información de riesgos"), Fila("Medidas de emergencia", numero: 2, documento: emergencia)];
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Find("section.ic-documento").GetAttribute("aria-label").Should().Be("Medidas de emergencia"), Plazo);
        cut.Find("[data-pieza=datos-version]").TextContent.Should().Contain("versión 2");
        cut.Find("[data-pieza=error-acuse]").Should().NotBeNull();
        cut.Find("input[data-campo=nombre]").GetAttribute("value").Should().BeNullOrEmpty("lo tecleado era para la v1");
        cut.Find("input[data-campo=cargo]").GetAttribute("value").Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Si_se_agota_el_tiempo_de_recarga_tras_registrar_el_acuse_no_avisa_de_un_fallo_al_guardar()
    {
        var cut = Mostrar(Fila(modalidad: ModalidadAcuseInformacion.Leido));
        cut.Find("input[data-campo=leido]").Change(true);
        var recarga = new TaskCompletionSource<IReadOnlyList<InformacionCentroTecFilaDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _servicio.Puerta = recarga;
        recarga.SetException(new TaskCanceledException("Tiempo agotado", new TimeoutException()));

        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        _servicio.Filas.Single().AcusadoEnUtc.Should().Be(Acusada);
        (_servicio.Puerta is null).Should().BeTrue("la recarga con fallo se ha consumido");
        cut.FindAll("[data-pieza=error-acuse]").Should().BeEmpty();
        cut.Find("[data-accion=descargar-documento]").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Si_el_acuse_falla_y_la_recarga_tambien_la_pantalla_conserva_lo_que_enseñaba()
    {
        var cut = Mostrar(Fila());
        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);

        _servicio.ErrorAlAcusar = "fallo";
        _servicio.FallaLaLectura = true;
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-acuse]").Should().NotBeNull(), Plazo);
        cut.Find("[data-pieza=formulario-acuse]").Should().NotBeNull("no se sustituye la pantalla por un error de carga");
        cut.Markup.Should().NotContain("No se han podido cargar los datos");
    }

    [Fact]
    public void Con_varios_documentos_hay_una_pestana_por_documento_y_cada_uno_conserva_su_estado()
    {
        var riesgos = Fila("Información de riesgos", acusadoEnUtc: Acusada, firmante: "Javier Lacasa Pérez", cargo: "Administrador");
        var emergencia = Fila("Medidas de emergencia", modalidad: ModalidadAcuseInformacion.Leido, tipo: TipoInformacionCentro.MedidasEmergencia);
        var cut = Mostrar(riesgos, emergencia);

        cut.WaitForAssertion(() => cut.FindAll("[role=tab]").Should().HaveCount(2));
        var pestanas = cut.FindAll("[role=tab]");
        pestanas.Select(p => p.TextContent.Trim()).Should().BeEquivalentTo(
            "Información de riesgos · versión 1 · publicada el 03/12/2026",
            "Medidas de emergencia · versión 1 · publicada el 03/12/2026");
        cut.Find("[data-pieza=estado-acuse]").TextContent.Trim().Should().Be("Firmado 05/12/2026 por Javier Lacasa Pérez, Administrador");

        pestanas.Single(p => p.TextContent.Contains("Medidas de emergencia")).Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Should().Contain("Acuse pendiente"));
    }

    [Fact]
    public async Task Descargar_el_documento_entrega_el_PDF_al_navegador_y_si_no_existe_lo_dice()
    {
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        modulo.SetupVoid("descargarPdf", _ => true).SetVoidResult();
        var cut = Mostrar(Fila());

        var fila = _servicio.Filas.Single();
        await cut.Find("[data-accion=descargar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => modulo.Invocations["descargarPdf"].Should().ContainSingle(), Plazo);
        _servicio.Descargas.Should().Equal(fila.VersionId);
        cut.FindAll("[data-pieza=error-descarga]").Should().BeEmpty("una entrega que termina bien no deja error");

        _servicio.Descarga = null;
        await cut.Find("[data-accion=descargar-documento]").ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Find("[data-pieza=error-descarga]").TextContent.Should()
            .Contain("No se han podido cargar los datos"), Plazo);
        modulo.Invocations["descargarPdf"].Should().ContainSingle("un documento no encontrado no entrega nada");
    }

    [Fact]
    public void Un_solo_documento_tambien_muestra_su_pestana_con_el_rotulo_de_la_maqueta()
    {
        var cut = Mostrar(Fila());

        var pestanas = cut.FindAll("[role=tab]");
        pestanas.Should().ContainSingle().Which.TextContent.Trim().Should().Be("Información de riesgos · versión 1 · publicada el 03/12/2026");
    }

    [Fact]
    public void El_visor_incrusta_el_PDF_de_la_version_exacta_y_sigue_a_la_pestana()
    {
        var riesgos = Fila("Información de riesgos");
        var emergencia = Fila("Medidas de emergencia", tipo: TipoInformacionCentro.MedidasEmergencia);
        var cut = Mostrar(riesgos, emergencia);

        var visor = cut.Find("iframe[data-pieza=visor]");
        visor.GetAttribute("src").Should().Be($"/inbound/informacion-centro-tec/versiones/{riesgos.VersionId}/archivo");
        visor.GetAttribute("title").Should().Be("Información de riesgos");

        cut.FindAll("[role=tab]").Single(p => p.TextContent.Contains("Medidas de emergencia")).Click();

        cut.WaitForAssertion(() => cut.Find("iframe[data-pieza=visor]").GetAttribute("src").Should()
            .Be($"/inbound/informacion-centro-tec/versiones/{emergencia.VersionId}/archivo"));
    }

    [Fact]
    public void Dos_documentos_iguales_de_Centros_distintos_se_distinguen_por_el_Centro()
    {
        var norte = Fila(version: Guid.NewGuid());
        var huesca = new InformacionCentroTecFilaDto(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Planta Huesca", norte.Nombre,
            norte.Tipo, norte.Modalidad, norte.Numero, Publicada, Vence, new string('b', 64), null, null, null);
        var cut = Mostrar(norte, huesca);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=centro]").TextContent.Trim().Should().Be("Centro · Planta Zaragoza Norte"));
        cut.FindAll("[role=tab]").Last().Click();
        cut.WaitForAssertion(() => cut.Find("[data-pieza=centro]").TextContent.Trim().Should().Be("Centro · Planta Huesca"));
    }

    [Fact]
    public void En_modalidad_de_lectura_una_version_nueva_no_dice_vuelve_a_firmar()
    {
        var cut = Mostrar(Fila(numero: 2, modalidad: ModalidadAcuseInformacion.Leido));

        cut.WaitForAssertion(() => cut.Find("[data-pieza=estado-acuse]").TextContent.Should().Contain("Acuse pendiente · vence el 10/12/2026"));
        cut.FindAll("[data-pieza=version-nueva]").Should().BeEmpty("en Leído no hay nada que firmar");
        cut.Markup.Should().NotContain("vuelve a firmar");
        cut.Find("[data-pieza=datos-version]").TextContent.Should().Contain("versión 2");
        cut.Find("[data-pieza=formulario-acuse]").Should().NotBeNull("la versión nueva se vuelve a leer y acusar");
    }

    [Fact]
    public async Task Nombre_y_cargo_admiten_hasta_200_caracteres_como_el_Command()
    {
        var cut = Mostrar(Fila());
        cut.Find("input[data-campo=nombre]").GetAttribute("maxlength").Should().Be("200");
        cut.Find("input[data-campo=cargo]").GetAttribute("maxlength").Should().Be("200");
        cut.Find("input[data-campo=leido]").Change(true);
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");

        await EscribirAsync(cut, "input[data-campo=nombre]", new string('n', 201));
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("201 caracteres los rechaza el Command");

        await EscribirAsync(cut, "input[data-campo=nombre]", new string('n', 200));
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeFalse();

        await EscribirAsync(cut, "input[data-campo=cargo]", new string('c', 201));
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeTrue("el cargo tiene el mismo tope");

        await EscribirAsync(cut, "input[data-campo=cargo]", " " + new string('c', 200) + " ");
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeFalse("el Command mide el texto recortado");
    }

    [Fact]
    public async Task Si_se_agota_el_tiempo_del_acuse_conserva_el_formulario_y_avisa_del_fallo()
    {
        var cut = Mostrar(Fila());
        await EscribirAsync(cut, "input[data-campo=nombre]", "Javier Lacasa Pérez");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Administrador");
        cut.Find("input[data-campo=leido]").Change(true);
        _servicio.AgotarTiempoAcuse = true;

        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());

        _servicio.Acuses.Should().ContainSingle();
        cut.Find("[data-pieza=error-acuse]").TextContent.Should().Contain("No pudimos guardar los cambios");
        // El atributo value del campo no refleja lo tecleado (CampoTexto no lo reescribe al teclear): que el botón siga habilitado prueba que nombre, cargo y casilla se conservan.
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeFalse("nombre, cargo y casilla se conservan para reintentar");
    }

    [Fact]
    public async Task Si_se_agota_el_tiempo_de_descarga_avisa_y_conserva_el_documento()
    {
        var cut = Mostrar(Fila());
        _servicio.AgotarTiempoDescarga = true;

        await cut.Find("[data-accion=descargar-documento]").ClickAsync(new MouseEventArgs());

        _servicio.Descargas.Should().ContainSingle();
        cut.Find("[data-pieza=error-descarga]").TextContent.Should().Contain("No se han podido cargar los datos");
        cut.Find("[data-accion=descargar-documento]").HasAttribute("disabled").Should().BeFalse();
        cut.Find("[data-pieza=formulario-acuse]");
    }

    [Fact]
    public async Task Si_se_cierra_la_pagina_con_la_lectura_en_vuelo_no_registra_error_ni_avisa()
    {
        var registro = new RegistroQueCapturaTodo<FirmarInformacionCentro>();
        Services.AddSingleton<ILogger<FirmarInformacionCentro>>(registro);
        var lectura = new TaskCompletionSource<IReadOnlyList<InformacionCentroTecFilaDto>>();
        _servicio.Puerta = lectura;
        var cut = Render<FirmarInformacionCentro>();
        cut.Find(".esqueleto-lista[aria-busy=true]");

        await DisposeComponentsAsync();
        lectura.SetCanceled();
        await Task.Delay(300);

        registro.Entradas.Should().BeEmpty("cerrar la página cancela la lectura y eso no es un fallo");
    }

    [Fact]
    public async Task Si_se_agota_el_tiempo_de_lectura_avisa_sin_negar_la_publicacion_y_al_volver_permite_el_acuse()
    {
        var lectura = new TaskCompletionSource<IReadOnlyList<InformacionCentroTecFilaDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registro = new RegistroQueCapturaTodo<FirmarInformacionCentro>();
        Services.AddSingleton<ILogger<FirmarInformacionCentro>>(registro);
        _servicio.Puerta = lectura;
        var cut = Render<FirmarInformacionCentro>();
        cut.Find(".esqueleto-lista[aria-busy=true]");

        lectura.SetException(new TaskCanceledException("Tiempo agotado", new TimeoutException()));

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("No se han podido cargar los datos"), Plazo);
        cut.Markup.Should().NotContain("Ningún Centro ha publicado información");
        cut.FindAll(".esqueleto-lista, [data-pieza=formulario-acuse], [data-accion=descargar-documento]").Should().BeEmpty();
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error, "el aviso sale de la propia página y no del límite de errores").Which.Excepcion.Should().BeOfType<TaskCanceledException>();

        await DisposeComponentsAsync();
        var vuelta = Mostrar(Fila());
        vuelta.Find("[data-pieza=formulario-acuse]");
        vuelta.Markup.Should().NotContain("No se han podido cargar los datos");
    }

    [Fact]
    public async Task Reintentar_tras_el_fallo_inicial_carga_el_documento_y_sincroniza_el_formulario_con_su_version()
    {
        _servicio.FallaLaLectura = true;
        var cut = Render<FirmarInformacionCentro>();
        const string reintentar = "[data-accion=reintentar]";
        await cut.WaitForAssertionAsync(() => cut.Find(reintentar).TextContent.Trim().Should().Be("Reintentar"), Plazo);

        var fila = Fila();
        _servicio.FallaLaLectura = false;
        _servicio.Filas = [fila];
        var lectura = new TaskCompletionSource<IReadOnlyList<InformacionCentroTecFilaDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _servicio.Puerta = lectura;
        var clic = cut.Find(reintentar).ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Find(".esqueleto-lista[aria-busy=true]").Should().NotBeNull(), Plazo);
        cut.FindAll(reintentar).Should().BeEmpty();
        lectura.SetResult([fila]);
        await clic;

        cut.Markup.Should().NotContain("No se han podido cargar los datos");
        cut.Find("[data-version]").GetAttribute("data-version").Should().Be(fila.VersionId.ToString());
        _servicio.Acuses.Should().BeEmpty();

        // Si el formulario no quedó sincronizado, releer la misma versión borraría el nombre y el cargo.
        _servicio.ErrorAlAcusar = "fallo";
        await EscribirAsync(cut, "input[data-campo=nombre]", "Ana López");
        await EscribirAsync(cut, "input[data-campo=cargo]", "Técnica");
        cut.Find("input[data-campo=leido]").Change(true);
        await cut.Find("[data-accion=acusar]").ClickAsync(new MouseEventArgs());
        cut.Find("[data-pieza=error-acuse]");
        cut.Find("input[data-campo=leido]").Change(true);
        cut.Find("[data-accion=acusar]").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void En_catalan_el_fallo_inicial_ofrece_reintentar()
    {
        EnCatalan(() =>
        {
            _servicio.FallaLaLectura = true;
            var cut = Render<FirmarInformacionCentro>();
            cut.WaitForAssertion(() => cut.Find("[data-accion=reintentar]").TextContent.Trim().Should().Be("Tornar-ho a provar"), Plazo);
        });
    }

    [Fact]
    public void Si_la_carga_falla_lo_dice_sin_detalle_del_error_ni_formulario()
    {
        _servicio.FallaLaLectura = true;
        var cut = Render<FirmarInformacionCentro>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se han podido cargar los datos"));
        cut.Markup.Should().NotContain("detalle-interno-del-fallo");
        cut.FindAll("[data-pieza=formulario-acuse]").Should().BeEmpty();
    }

    [Fact]
    public void La_pantalla_no_promete_el_bloqueo_ni_el_traslado_ni_usa_jerga_interna()
    {
        var cut = Mostrar(Fila(numero: 2));

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=formulario-acuse]").Should().ContainSingle());
        var texto = cut.Find(".contenedor-pagina").TextContent;
        texto.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound", "InformacionRiesgos");
        texto.Should().NotContainAny("no aptos", "asignar Trabajadores", "Declaración por Trabajador", "Guardar firmas", "Aplicar traslado");
    }
}
