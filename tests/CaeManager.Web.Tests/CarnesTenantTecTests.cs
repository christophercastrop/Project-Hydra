using CaeManager.Web.Tests.Email;
using Microsoft.Extensions.Logging;
using Bunit;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Features.Inbound.TenantTec;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Reportes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using PdfSharp.Fonts;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig.Core;
using Xunit;
using PdfPigDocument = UglyToad.PdfPig.PdfDocument;

namespace CaeManager.Web.Tests;

/// <summary>
/// Tarjeta 40 (AF-04), el carné de los Trabajadores del Tenant TEC: la pantalla lista un carné por Trabajador y Tenant TCE,
/// un carné no disponible no se descarga ni dice por qué, los QR firmados no se pintan en la página y el PDF lleva una página
/// por token. Qué carnés existen lo decide la consulta (Application) y la función de la base (integración, solo en CI).
/// </summary>
public sealed class CarnesTenantTecTests : BunitContext
{
    private const string TokenSecreto = "eyJraWQiOiJrLTEifQ.cuerpo-firmado.firma";
    private static readonly object CandadoFuente = new();
    private static readonly DateOnly FechaMaximaQr = new(2026, 11, 24);
    private static readonly TextosCarnePdf TextosPdf = new(
        "Carné de acceso", "Empresa", "Puesto", "Centros", "Datos a 23/11/2026",
        fecha => $"Carné válido hasta el {PresentacionTenantTec.Fecha(fecha)}", "Portería comprueba los documentos en cada entrada.",
        "Descargar el carné no registra la entrada.",
        new TextosTarjetaCarne("Carné de acceso", "Acceso hasta", "Centros y fin de acceso", n => $"{n} Centros",
            "Empresa empleadora", "Lleva siempre tu documento de identidad.",
            "Emitido el 23/11/2026. El estado se comprueba en TALVEG al escanear. Si lo pierdes, avisa a tu empresa.",
            "Imprime al 100 %, recorta las dos caras y pégalas por detrás."));

    public CarnesTenantTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        lock (CandadoFuente) GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
    }

    [Fact]
    public async Task El_adaptador_pide_aviso_de_denegacion_y_solo_firma_para_la_descarga()
    {
        var mediador = new MediadorPorFuncion(_ => Array.Empty<CarneTecDto>());
        var servicio = new CarnesTenantTecConBackend(mediador);
        await servicio.ListarAsync(firmarQr: false);
        await servicio.ListarAsync();
        mediador.Enviadas.OfType<ObtenerCarnesTecQuery>().Should().Equal(
            new ObtenerCarnesTecQuery(FirmarQr: false, AvisarSinPermiso: true),
            new ObtenerCarnesTecQuery(FirmarQr: true, AvisarSinPermiso: true));
    }

    private sealed class CarnesDoble(IReadOnlyList<CarneTecDto> carnes) : ICarnesTenantTec
    {
        public IReadOnlyList<CarneTecDto> Filas { get; set; } = carnes;

        public Task<IReadOnlyList<CarneTecDto>>? ProximaLectura { get; set; }

        public Task<IReadOnlyList<CarneTecDto>> ListarAsync(bool firmarQr = true, CancellationToken ct = default)
        {
            var lectura = ProximaLectura;
            ProximaLectura = null;
            return lectura ?? Task.FromResult(Filas);
        }
    }

    private static CarneTecDto Carne(string trabajador, string cliente, bool disponible, params string[] tokens) =>
        new(Guid.NewGuid(), Guid.NewGuid(), cliente, Guid.NewGuid(), trabajador, "Soldador", "Montajes Moncayo S.L.",
            [new("Planta Zaragoza Norte", null, disponible ? FechaMaximaQr : null),
             new("Almacén Plaza", null, disponible ? FechaMaximaQr : null)], disponible,
            new DateTime(2026, 11, 23, 8, 30, 0, DateTimeKind.Utc), tokens);

    [Fact]
    public void Lista_un_carne_por_Trabajador_y_Cliente_y_solo_el_disponible_se_descarga()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble(
        [
            Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto),
            Carne("Luis Gómez Ara", "Frío Industrial Cierzo", false),
        ]));

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        var filas = cut.FindAll("tbody tr");
        filas[0].TextContent.Should().Contain("Logística Delta Sur").And.Contain("Planta Zaragoza Norte · Almacén Plaza")
            .And.Contain("Si lo descargas hoy, vale hasta el");
        filas[0].QuerySelectorAll("button").Should().ContainSingle().Which.TextContent.Should().Contain("Descargar carné");
        filas[1].TextContent.Should().Contain("Frío Industrial Cierzo").And.Contain("No disponible");
        filas[1].QuerySelectorAll("button").Should().BeEmpty("un carné no disponible no se descarga");
        cut.Markup.Should().Contain("Descargar el carné no registra la entrada en el centro");
    }

    [Fact]
    public void Los_QR_firmados_no_se_pintan_en_la_pagina_ni_aparece_la_jerga_interna()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]));

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        cut.Markup.Should().NotContain(TokenSecreto).And.NotContain("cuerpo-firmado");
        cut.Find(".contenedor-pagina").TextContent.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound", "Emitida", "Revocada");
    }

    [Fact]
    public void Con_contrato_suspendido_y_sin_filas_no_afirma_que_nunca_se_emitio_el_carne()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([]));
        Services.AddSingleton<IContratosAccesoTenantTec>(new RefrescoListadosTenantTecTests.ContratosParaCarnes());

        var cut = Render<Credenciales>();

        cut.Find("[data-pieza=carnes-suspension]").TextContent.Should().Contain("Contrato suspendido en Nave Oeste");
        cut.Markup.Should().NotContain("Todavía no hay carnés");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void Sin_carnes_lo_dice_sin_tabla()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([]));

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Todavía no hay carnés"));
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_se_agota_el_tiempo_de_consulta_avisa_sin_simular_que_no_hay_carnes_y_al_volver_carga_las_filas()
    {
        var lectura = new TaskCompletionSource<IReadOnlyList<CarneTecDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registro = new RegistroQueCapturaTodo<Credenciales>();
        Services.AddSingleton<ILogger<Credenciales>>(registro);
        var doble = new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)])
        {
            ProximaLectura = lectura.Task,
        };
        Services.AddScoped<ICarnesTenantTec>(_ => doble);
        var cut = Render<Credenciales>();
        cut.Find(".esqueleto-lista[aria-busy=true]");

        lectura.SetException(new TaskCanceledException("Tiempo agotado", new TimeoutException()));

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("No se han podido cargar los datos"), TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain("Todavía no hay carnés");
        cut.FindAll(".esqueleto-lista, table").Should().BeEmpty();
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error, "el aviso sale de la propia página y no del límite de errores").Which.Excepcion.Should().BeOfType<TaskCanceledException>();

        await DisposeComponentsAsync();
        var vuelta = Render<Credenciales>();
        vuelta.Find("tbody tr").TextContent.Should().Contain("Luis Gómez Ara");
        vuelta.Markup.Should().NotContain("No se han podido cargar los datos");
    }

    [Fact]
    public async Task Si_se_cierra_la_pagina_con_la_lectura_en_vuelo_no_registra_error_ni_avisa()
    {
        var registro = new RegistroQueCapturaTodo<Credenciales>();
        Services.AddSingleton<ILogger<Credenciales>>(registro);
        var lectura = new TaskCompletionSource<IReadOnlyList<CarneTecDto>>();
        var doble = new CarnesDoble([]) { ProximaLectura = lectura.Task };
        Services.AddScoped<ICarnesTenantTec>(_ => doble);
        var cut = Render<Credenciales>();
        cut.Find(".esqueleto-lista[aria-busy=true]");

        await DisposeComponentsAsync();
        lectura.SetCanceled();
        await Task.Delay(300);

        registro.Entradas.Should().BeEmpty("cerrar la página cancela la lectura y eso no es un fallo");
    }

    [Fact]
    public void Si_la_carga_falla_lo_dice_sin_tabla_ni_detalle_del_error()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesQueFalla());

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se han podido cargar los datos"));
        cut.FindAll("table").Should().BeEmpty();
        cut.Markup.Should().NotContain("detalle-interno-del-fallo");
    }

    [Fact]
    public void Descargar_un_carne_disponible_entrega_el_PDF_al_navegador()
    {
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        modulo.SetupVoid("descargarPdf", _ => true);
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]));

        var cut = Render<Credenciales>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr button").Should().ContainSingle());
        cut.Find("tbody tr button").Click();

        cut.WaitForAssertion(() => modulo.Invocations["descargarPdf"].Should().ContainSingle());
        var invocacion = modulo.Invocations["descargarPdf"].Single();
        invocacion.Arguments[0].Should().Be("carne-de-acceso.pdf", "el nombre del fichero es fijo: nunca lleva el token ni el nombre del Trabajador");
        invocacion.Arguments[1].Should().BeOfType<DotNetStreamReference>();
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void La_descarga_no_usa_el_QR_que_quedo_en_pantalla_si_el_carne_ya_no_sale_en_la_consulta()
    {
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        modulo.SetupVoid("descargarPdf", _ => true);
        var carnes = new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]);
        Services.AddScoped<ICarnesTenantTec>(_ => carnes);

        var cut = Render<Credenciales>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr button").Should().ContainSingle());
        carnes.Filas = [];
        cut.Find("tbody tr button").Click();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr button").Should().BeEmpty());
        modulo.Invocations["descargarPdf"].Should().BeEmpty();
    }

    [Fact]
    public void Si_se_agota_el_tiempo_al_revalidar_el_carne_avisa_y_permite_volver_a_descargar()
    {
        var doble = new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]);
        Services.AddScoped<ICarnesTenantTec>(_ => doble);
        var cut = Render<Credenciales>();
        doble.ProximaLectura = Task.FromException<IReadOnlyList<CarneTecDto>>(
            new TaskCanceledException("Tiempo agotado", new TimeoutException()));

        cut.Find("tbody tr button").Click();

        cut.Find("[role=alert]").TextContent.Should().Contain("No se ha podido descargar el carné");
        cut.Find("tbody tr button").HasAttribute("disabled").Should().BeFalse();
        cut.Markup.Should().NotContain(TokenSecreto);
        cut.Find("tbody tr").TextContent.Should().Contain("Luis Gómez Ara");
    }

    [Fact]
    public void Si_la_descarga_falla_avisa_sin_detalle_del_error_y_deja_reintentar()
    {
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        modulo.SetupVoid("descargarPdf", _ => true).SetException(new InvalidOperationException("detalle-interno-del-fallo"));
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]));

        var cut = Render<Credenciales>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr button").Should().ContainSingle());
        cut.Find("tbody tr button").Click();

        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("No se ha podido descargar el carné"));
        cut.Markup.Should().NotContain("detalle-interno-del-fallo").And.NotContain(TokenSecreto);
        cut.Find("tbody tr button").HasAttribute("disabled").Should().BeFalse("tras el fallo se puede volver a intentar");
    }

    [Fact]
    public void Con_varias_Empresas_el_carne_identifica_la_de_cada_Trabajador()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([
            Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto),
            Carne("Ana Ruiz", "Otra planta", true, TokenSecreto) with { EmpresaNombre = "Otra Empresa" }
        ]));
        var cut = Render<Credenciales>();
        cut.FindAll("tbody .cr-nombre").Should().HaveCount(2);
        cut.Find("tbody").TextContent.Should().Contain("Montajes Moncayo S.L.").And.Contain("Otra Empresa");
    }

    [Fact]
    public void La_tabla_fija_las_cabeceras_la_Empresa_la_fecha_de_los_datos_en_hora_peninsular_y_la_nota()
    {
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto)]));

        var cut = Render<Credenciales>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle());
        cut.FindAll("thead th").Select(c => c.TextContent.Trim()).Should()
            .Equal("Trabajador", "Cliente", "Centros", "Fecha de los datos", "Estado", "Acción");
        cut.Markup.Should().Contain("Carnés de mis trabajadores");
        var fila = cut.Find("tbody tr");
        fila.TextContent.Should().Contain("Luis Gómez Ara").And.NotContain("Montajes Moncayo S.L.")
            .And.Contain("23/11/2026 · 09:30", "las 08:30 UTC son las 09:30 en la Península en noviembre")
            .And.Contain("Si lo descargas hoy, vale hasta el 24/11/2026");
        cut.Markup.Should().Contain("Portería comprueba los documentos en cada entrada. Si los datos cambian, descarga el carné de nuevo.")
            .And.NotContain("día anterior", "la vigencia ya no es de un día para otro");
    }

    [Fact]
    public void La_pantalla_muestra_el_fin_de_acceso_solo_junto_a_los_Centros_que_lo_tienen()
    {
        var carne = CarneConDistintasFechas(TokenSecreto);
        carne = carne with { Centros = carne.Centros.Select(centro => centro with { ValidoHastaQr = FechaMaximaQr }).ToArray() };
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([carne]));

        var cut = Render<Credenciales>();

        cut.WaitForElement("tbody td:nth-child(3)").TextContent.Trim().Should().Be(
            "Planta Norte (Fin: 23/11/2026) · Almacén Plaza (Fin: 31/01/2027) · Taller Central");
        cut.Find("tbody td:nth-child(5)").TextContent.Trim().Should().Be("Si lo descargas hoy, vale hasta el 24/11/2026");
    }

    [Fact]
    public void En_catalan_los_rotulos_salen_en_catalan_sin_jerga_interna_y_el_no_disponible_no_dice_por_que()
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble(
            [
                Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto),
                Carne("Luis Gómez Ara", "Frío Industrial Cierzo", false),
            ]));

            var cut = Render<Credenciales>();

            cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
            var texto = cut.Find(".contenedor-pagina").TextContent;
            texto.Should().Contain("Carnets dels meus treballadors").And.Contain("Descarregar carnet").And.Contain("Si el descarregues avui, val fins al 24/11/2026")
                .And.Contain("Porteria comprova els documents a cada entrada.");
            texto.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound", "Emitida", "Revocada");
            cut.FindAll("tbody tr")[1].QuerySelectorAll("button").Should().BeEmpty();
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    private sealed class CarnesQueFalla : ICarnesTenantTec
    {
        public Task<IReadOnlyList<CarneTecDto>> ListarAsync(bool firmarQr = true, CancellationToken ct = default) =>
            throw new InvalidOperationException("detalle-interno-del-fallo");
    }

    [Fact]
    public void El_PDF_lleva_una_pagina_por_QR_firmado()
    {
        var pdf = GeneradorPdfCarne.Generar(
            Carne("Luis Gómez Ara", "Logística Delta Sur", true, TokenSecreto, TokenSecreto + "-2"), TextosPdf);

        System.Text.Encoding.ASCII.GetString(pdf, 0, 4).Should().Be("%PDF");
        using var documento = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        documento.PageCount.Should().Be(2);
        documento.Info.Title.Should().Be("Carné de acceso").And.NotContain(TokenSecreto);
    }

    [Fact]
    public void Con_un_QR_por_Centro_cada_pagina_imprime_su_Centro_y_la_validez_de_su_QR()
    {
        var carne = CarneConDistintasFechas("token-planta", "token-almacen", "token-taller");

        var paginas = LeerTextoDelPdf(carne);

        paginas.Should().HaveCount(3);
        paginas[0].Should().Contain("Centros: Planta Norte").And.Contain("Carné válido hasta el 23/11/2026. Portería comprueba los documentos en cada entrada.")
            .And.NotContain("Almacén Plaza").And.NotContain("Taller Central").And.NotContain("24/11/2026");
        paginas[1].Should().Contain("Centros: Almacén Plaza").And.Contain("Carné válido hasta el 24/11/2026. Portería comprueba los documentos en cada entrada.")
            .And.NotContain("Planta Norte").And.NotContain("Taller Central");
        paginas[2].Should().Contain("Centros: Taller Central").And.Contain("Carné válido hasta el 24/11/2026")
            .And.NotContain("Planta Norte").And.NotContain("Almacén Plaza");
        paginas.Should().OnlyContain(pagina => !pagina.Contains("Fin:"));
    }

    public static TheoryData<string[]> CodigosDeUnContratoLargo => new() { new[] { TokenSecreto }, new[] { "token-planta", "token-almacen" } };

    [Theory]
    [MemberData(nameof(CodigosDeUnContratoLargo))]
    public void Con_un_contrato_de_mas_de_un_ano_ninguna_fecha_del_PDF_pasa_de_la_que_acepta_el_codigo(string[] tokens)
    {
        var finDelContrato = FechaMaximaQr.AddYears(2);
        var carne = Carne("Luis Gómez Ara", "Logística Delta Sur", true, tokens) with
        {
            Centros = [new("Planta Norte", finDelContrato, FechaMaximaQr.AddDays(3)), new("Almacén Plaza", finDelContrato, FechaMaximaQr)],
        };

        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(carne, TextosPdf));

        documento.NumberOfPages.Should().Be(tokens.Length);
        for (var i = 0; i < tokens.Length; i++)
        {
            var admitida = GeneradorPdfCarne.CentrosDeLaPagina(carne, i).Max(c => c.ValidoHastaQr)!.Value;
            // El texto en el orden en que se dibuja: la fecha girada de la tarjeta también sale seguida.
            var fechas = System.Text.RegularExpressions.Regex.Matches(documento.GetPage(i + 1).Text, @"\d{2}/\d{2}/\d{4}")
                .Select(m => DateOnly.ParseExact(m.Value, PresentacionTenantTec.FormatoFecha, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

            fechas.Should().Contain(admitida).And.OnlyContain(fecha => fecha <= admitida, "el papel no promete más días que el código");
        }
    }

    [Fact]
    public void La_pantalla_y_el_PDF_descargado_muestran_la_misma_validez_firmada_y_solo_la_pantalla_el_fin_del_contrato()
    {
        var carne = CarneConDistintasFechas(TokenSecreto);
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([carne]));
        using var pdf = new MemoryStream();
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        modulo.SetupVoid("descargarPdf", invocacion =>
        {
            var referencia = (DotNetStreamReference)invocacion.Arguments[1]!;
            referencia.Stream.CopyTo(pdf);
            return true;
        }).SetVoidResult();

        var cut = Render<Credenciales>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr button").Should().ContainSingle());
        cut.Find("tbody tr button").Click();

        cut.WaitForAssertion(() => modulo.Invocations["descargarPdf"].Should().ContainSingle());
        string[] enPantalla =
        [
            "Planta Norte (Fin: 23/11/2026 · Si lo descargas hoy, vale hasta el 23/11/2026)",
            "Almacén Plaza (Fin: 31/01/2027 · Si lo descargas hoy, vale hasta el 24/11/2026)",
            "Taller Central (Si lo descargas hoy, vale hasta el 24/11/2026)",
        ];
        string[] enPapel =
        [
            "Planta Norte (Carné válido hasta el 23/11/2026)",
            "Almacén Plaza (Carné válido hasta el 24/11/2026)",
            "Taller Central (Carné válido hasta el 24/11/2026)",
        ];
        using var documento = PdfPigDocument.Open(pdf.ToArray());
        var pagina = documento.GetPages().Should().ContainSingle().Subject;
        var textoPdf = string.Join(" ", pagina.GetWords().Select(palabra => palabra.Text));
        textoPdf.Split("Carné válido hasta el ").Should().HaveCount(4, "hay una fecha firmada por Centro y ninguna para el carné entero");
        textoPdf.Should().Contain($"Centros: {string.Join(", ", enPapel)}");
        textoPdf.Split("Portería comprueba los documentos en cada entrada.").Should().HaveCount(2, "el aviso sale una vez por página");
        pagina.Text.Should().Contain("Emitido el 23/11/2026", "la tarjeta lleva la fecha de emisión");

        var centrosEnPantalla = cut.Find("tbody td:nth-child(3)").TextContent.Trim();
        centrosEnPantalla.Should().Be(string.Join(" · ", enPantalla));
        cut.Find("tbody td:nth-child(5)").TextContent.Should().NotContain("vale hasta el");
    }

    private static CarneTecDto CarneConDistintasFechas(params string[] tokens) =>
        Carne("Luis Gómez Ara", "Logística Delta Sur", true, tokens) with
        {
            Centros =
            [
                new("Planta Norte", new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 23)),
                new("Almacén Plaza", new DateOnly(2027, 1, 31), FechaMaximaQr),
                new("Taller Central", null, FechaMaximaQr),
            ],
        };

    private static string[] LeerTextoDelPdf(CarneTecDto carne)
    {
        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(carne, TextosPdf));
        return documento.GetPages().Select(pagina => string.Join(" ", pagina.GetWords().Select(palabra => palabra.Text))).ToArray();
    }

    [Fact]
    public void Una_linea_que_no_cabe_se_reparte_sin_perder_texto_y_ninguna_supera_el_ancho()
    {
        using var documento = new PdfSharp.Pdf.PdfDocument();
        using var graficos = PdfSharp.Drawing.XGraphics.FromPdfPage(documento.AddPage());
        var fuente = new PdfSharp.Drawing.XFont(EmbeddedFontResolver.NombreFuente, 10, PdfSharp.Drawing.XFontStyleEx.Regular);
        const double ancho = 483;
        var centros = string.Join(", ", Enumerable.Range(1, 8).Select(i => $"Planta de tratamiento de aguas residuales número {i} de la comarca"));
        var sinEspacios = new string('P', 400);

        var lineasCentros = GeneradorPdfCarne.Ajustar(graficos, $"Centros: {centros}", fuente, ancho);
        var lineasLargas = GeneradorPdfCarne.Ajustar(graficos, sinEspacios, fuente, ancho);

        lineasCentros.Should().HaveCountGreaterThan(1, "ocho Centros con nombre real no caben en una línea de A4");
        string.Join(" ", lineasCentros).Should().Be($"Centros: {centros}", "repartir no pierde ningún Centro");
        lineasLargas.Should().HaveCountGreaterThan(1);
        string.Concat(lineasLargas).Should().Be(sinEspacios);
        lineasCentros.Concat(lineasLargas).Should().OnlyContain(l => graficos.MeasureString(l, fuente).Width <= ancho);
    }

    [Fact]
    public void Con_nombres_largos_las_fechas_el_QR_y_el_aviso_quedan_dentro_de_una_pagina()
    {
        var carne = CarneDeNombresLargos() with
        {
            Centros = Enumerable.Range(1, 3).Select(i => new CentroCarneTecDto(
                $"Tratamiento de aguas Planta {i}", new DateOnly(2027, 1, i), i == 1 ? FechaMaximaQr.AddDays(-1) : FechaMaximaQr))
                .ToArray(),
        };

        var pdf = GeneradorPdfCarne.Generar(carne, TextosPdf);
        using var documento = PdfPigDocument.Open(pdf, new UglyToad.PdfPig.ParsingOptions { ClipPaths = false });
        var pagina = documento.GetPages().Should().ContainSingle().Subject;
        ComprobarQueTodoQuedaDentro(pagina);

        var texto = string.Join(" ", pagina.GetWords().Select(palabra => palabra.Text));
        for (var i = 1; i <= 3; i++)
        {
            var validoHasta = i == 1 ? "23/11/2026" : "24/11/2026";
            texto.Should().Contain($"Planta {i} (Carné válido hasta el {validoHasta})");
        }
        texto.Should().Contain(TextosPdf.FechaDatos).And.Contain(TextosPdf.Aviso);
    }

    [Fact]
    public void Con_ocho_Centros_de_nombres_larguisimos_sale_una_tarjeta_por_Centro_y_nada_queda_fuera_de_la_pagina()
    {
        var carne = CarneDeNombresLargos() with
        {
            Centros = Enumerable.Range(1, 8).Select(i => new CentroCarneTecDto(
                $"{new string('W', 180)} Planta {i}", new DateOnly(2027, 1, i), i == 1 ? FechaMaximaQr.AddDays(-1) : FechaMaximaQr))
                .ToArray(),
        };

        var pdf = GeneradorPdfCarne.Generar(carne, TextosPdf);
        using var documento = PdfPigDocument.Open(pdf, new UglyToad.PdfPig.ParsingOptions { ClipPaths = false });
        documento.NumberOfPages.Should().Be(8);
        for (var i = 1; i <= 8; i++)
        {
            var pagina = documento.GetPage(i);
            ComprobarQueTodoQuedaDentro(pagina);
            var hoja = TextoDeLaHoja(pagina);
            hoja.Should().Contain($"{new string('W', 180)}Planta{i}", "la hoja lleva el nombre entero").And.NotContain("…");
            hoja.Should().Contain(SinEspacios($"Carné válido hasta el {(i == 1 ? "23/11/2026" : "24/11/2026")}"));
        }
    }

    [Fact]
    public void Una_hoja_con_mas_texto_del_que_cabe_en_un_A4_crece_y_no_pierde_nada()
    {
        var nombre = string.Join(' ', Enumerable.Repeat("Planta", 500));
        var carne = CarneFirmado(1);
        carne = carne with { Centros = [carne.Centros[0] with { Nombre = nombre }] };

        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(carne, TextosPdf), new UglyToad.PdfPig.ParsingOptions { ClipPaths = false });
        var pagina = documento.GetPages().Should().ContainSingle().Subject;

        using var documentoVacio = new PdfSharp.Pdf.PdfDocument();
        pagina.CropBox.Bounds.Height.Should().BeGreaterThan(documentoVacio.AddPage().Height.Point);
        ComprobarQueTodoQuedaDentro(pagina);
        TextoDeLaHoja(pagina).Should().Contain(SinEspacios(nombre)).And.Contain(SinEspacios(TextosPdf.Aviso));
    }

    public static TheoryData<string> NombresDe200 => new() { "Centro", "Cliente empresarial", "los dos" };

    [Theory]
    [MemberData(nameof(NombresDe200))]
    public void Un_nombre_de_200_caracteres_no_impide_el_carne_se_corta_en_la_tarjeta_y_sale_entero_en_la_hoja(string caso)
    {
        var largo = string.Concat(Enumerable.Repeat("Planta de tratamiento de aguas ", 7))[..200];
        var carne = CarneFirmado(1);
        if (caso != "Centro")
            carne = carne with { ClienteNombre = largo };
        if (caso != "Cliente empresarial")
            carne = carne with { Centros = [carne.Centros[0] with { Nombre = largo }] };

        var pdf = GeneradorPdfCarne.Generar(carne, TextosPdf with { Titulo = $"Carné de acceso · {carne.ClienteNombre}" });

        CaeManager.E2ETests.LectorQrDeCarnePdf.LeerToken(pdf).Should().Be(carne.Tokens[0]);
        using var documento = PdfPigDocument.Open(pdf);
        var pagina = documento.GetPages().Should().ContainSingle().Subject;
        var caras = Caras(pagina).Select(c => LetrasDe(pagina, c)).ToArray();
        caras.Should().OnlyContain(letras => TextoDe(letras).Contains("…"), "la tarjeta avisa de que el nombre sigue");
        TextoDe(caras[0]).Should().Contain(SinEspacios(carne.TrabajadorNombre)).And.Contain("Accesohasta24/11/2026").And.Contain("Plantadetratamiento");
        TextoDe(caras[1]).Should().Contain("24/11/2026").And.Contain("Plantadetratamiento");
        caras.SelectMany(letras => letras).Min(l => l.FontSize).Should().BeGreaterThan((2.5 * PuntosPorMm) - 0.05);
        TextoDeLaHoja(pagina).Should().Contain(SinEspacios(carne.ClienteNombre)).And.Contain(SinEspacios(carne.Centros[0].Nombre)).And.NotContain("…");
    }

    [Fact]
    public void Tres_Centros_que_no_caben_juntos_dan_una_tarjeta_por_Centro_con_el_mismo_codigo_y_sin_cortar_su_nombre()
    {
        var carne = CarneFirmado(3);
        carne = carne with
        {
            Centros = [.. Enumerable.Range(1, 3).Select(i => new CentroCarneTecDto(
                $"Centro logístico de tratamiento y distribución de residuos {i}", FechaMaximaQr.AddYears(2), FechaMaximaQr.AddDays(i)))],
        };
        carne.Centros.Should().OnlyContain(c => c.Nombre.Length == 60);

        var pdf = GeneradorPdfCarne.Generar(carne, TextosPdf);

        carne.Tokens.Should().ContainSingle("un código firma los tres Centros");
        using var documento = PdfPigDocument.Open(pdf);
        documento.NumberOfPages.Should().Be(3);
        for (var i = 0; i < 3; i++)
        {
            CaeManager.E2ETests.LectorQrDeCarnePdf.LeerToken(PaginaSuelta(pdf, i)).Should().Be(carne.Tokens[0]);
            var pagina = documento.GetPage(i + 1);
            var caras = Caras(pagina).Select(c => TextoDe(LetrasDe(pagina, c))).ToArray();
            var fecha = PresentacionTenantTec.Fecha(carne.Centros[i].ValidoHastaQr!.Value);
            caras[0].Should().Contain($"Accesohasta{fecha}", "delante va la fecha del Centro de esa tarjeta").And.NotContain("3Centros");
            caras[1].Should().Contain(SinEspacios(carne.Centros[i].Nombre)).And.Contain(fecha).And.NotContain("…");
            foreach (var otro in carne.Centros.Where(c => c != carne.Centros[i]))
                pagina.Text.Should().NotContain(PresentacionTenantTec.Fecha(otro.ValidoHastaQr!.Value));
        }
    }

    private static string Texto(string semilla, int longitud) => string.Concat(Enumerable.Repeat(semilla, longitud))[..(longitud - 1)] + "z";

    private static readonly string NombreMaximo =
        $"{Texto("María de los Ángeles Magdalena ", Trabajador.LongitudMaximaNombre)} {Texto("Etxeberria Goikoetxea Fernández de Córdoba ", Trabajador.LongitudMaximaApellidos)}";

    private static readonly string NombreMaximoAncho =
        $"{new string('W', Trabajador.LongitudMaximaNombre)} {new string('M', Trabajador.LongitudMaximaApellidos)}";

    private static readonly string NombreMaximoMinusculasAnchas =
        $"{new string('m', Trabajador.LongitudMaximaNombre)} {new string('m', Trabajador.LongitudMaximaApellidos)}";

    // Palabras que dejan las líneas a medio llenar: el que pide la letra más pequeña.
    private static readonly string NombreMaximoPalabrasAnchas =
        $"{Texto(new string('W', 24) + " ", Trabajador.LongitudMaximaNombre)} {Texto(new string('W', 24) + " ", Trabajador.LongitudMaximaApellidos)}";

    // Fuera del dominio y en palabras cortas: una sola palabra de miles de letras se parte letra a letra y tarda minutos.
    private static readonly string NombreQueNoCabe = string.Join(' ', Enumerable.Repeat(new string('W', 10), 300));

    private static readonly string EmpresaMaxima = Texto("Montajes e Instalaciones Frigoríficas del Moncayo ", Empresa.LongitudMaximaRazonSocial);
    private static readonly string PuestoMaximo = Texto("Técnica de mantenimiento eléctrico ", Trabajador.LongitudMaximaPuesto);

    /// <summary>Cada caso, con la letra mínima en milímetros con la que sale el nombre de la persona.</summary>
    public static TheoryData<string, double> MaximosDelDominio => new()
    {
        { "Empresa contratista", 2.5 },
        { "Empresa contratista en mayúsculas anchas", 2.5 },
        { "puesto", 2.5 },
        { "puesto en mayúsculas anchas", 2.5 },
        { "persona", 1.7 },
        { "persona en mayúsculas", 1.7 },
        { "persona en mayúsculas anchas", 1.45 },
        { "persona en minúsculas anchas", 1.4 },
        { "persona en palabras anchas", 1 },
        { "todos", 1.7 },
        { "todos en mayúsculas anchas", 1.45 },
    };

    [Theory]
    [MemberData(nameof(MaximosDelDominio))]
    public void Con_los_maximos_del_dominio_siempre_hay_carne_con_la_persona_y_la_fecha_enteras(string caso, double letraDelNombre)
    {
        var anchas = caso.EndsWith("anchas", StringComparison.Ordinal);
        var carne = CarneFirmado(1);
        if (caso.StartsWith("Empresa", StringComparison.Ordinal) || caso.StartsWith("todos", StringComparison.Ordinal))
            carne = carne with { EmpresaNombre = anchas ? new string('W', Empresa.LongitudMaximaRazonSocial) : EmpresaMaxima };
        if (caso.StartsWith("puesto", StringComparison.Ordinal) || caso.StartsWith("todos", StringComparison.Ordinal))
            carne = carne with { Puesto = anchas ? new string('W', Trabajador.LongitudMaximaPuesto) : PuestoMaximo };
        if (caso.StartsWith("persona", StringComparison.Ordinal) || caso.StartsWith("todos", StringComparison.Ordinal))
            carne = carne with
            {
                TrabajadorNombre = caso.EndsWith("minúsculas anchas", StringComparison.Ordinal) ? NombreMaximoMinusculasAnchas
                    : caso.EndsWith("palabras anchas", StringComparison.Ordinal) ? NombreMaximoPalabrasAnchas
                    : anchas ? NombreMaximoAncho
                    : caso.EndsWith("mayúsculas", StringComparison.Ordinal) ? NombreMaximo.ToUpperInvariant() : NombreMaximo,
            };
        if (caso.StartsWith("todos", StringComparison.Ordinal))
        {
            var largo = anchas ? new string('W', 200) : Texto("Plataforma logística del Ebro ", 200);
            carne = carne with { ClienteNombre = largo, Centros = [carne.Centros[0] with { Nombre = largo }] };
        }

        var pdf = GeneradorPdfCarne.Generar(carne, TextosPdf with { Titulo = $"Carné de acceso · {carne.ClienteNombre}" });

        CaeManager.E2ETests.LectorQrDeCarnePdf.LeerToken(pdf).Should().Be(carne.Tokens[0]);
        using var documento = PdfPigDocument.Open(pdf, new UglyToad.PdfPig.ParsingOptions { ClipPaths = false });
        var pagina = documento.GetPages().Should().ContainSingle().Subject;
        ComprobarQueTodoQuedaDentro(pagina);
        var caras = Caras(pagina);
        var (delante, detras) = (LetrasDe(pagina, caras[0]), LetrasDe(pagina, caras[1]));

        TextoDe(delante).Should().Contain(SinEspacios(carne.TrabajadorNombre), "el nombre de la persona nunca se corta")
            .And.Contain("Accesohasta24/11/2026");
        TextoDe(detras).Should().Contain("24/11/2026");
        TextoDe(delante).Contains('…').Should().Be(!caso.StartsWith("persona", StringComparison.Ordinal) && !caso.StartsWith("Empresa", StringComparison.Ordinal));
        TextoDe(detras).Contains('…').Should().Be(caso.StartsWith("Empresa", StringComparison.Ordinal) || caso.StartsWith("todos", StringComparison.Ordinal));
        if (caso.StartsWith("persona", StringComparison.Ordinal))
        {
            TextoDe(delante).Should().NotContain(SinEspacios(carne.EmpresaNombre), "le deja el sitio al nombre");
            TextoDe(detras).Should().Contain(SinEspacios(carne.EmpresaNombre));
        }

        var hoja = TextoDeLaHoja(pagina);
        foreach (var dato in new[] { carne.TrabajadorNombre, carne.EmpresaNombre, carne.Puesto!, carne.ClienteNombre, carne.Centros[0].Nombre })
            hoja.Should().Contain(SinEspacios(dato), "la hoja lleva cada dato completo");
        hoja.Should().NotContain("…");
        delante.Min(l => l.FontSize).Should().BeGreaterThan((letraDelNombre * PuntosPorMm) - 0.05);
        detras.Min(l => l.FontSize).Should().BeGreaterThan((2.5 * PuntosPorMm) - 0.05);
        ComprobarQueNadaSolapa(delante, caras[0]);
        ComprobarQueNadaSolapa(detras, caras[1]);
    }

    private static string Concepcion(int veces) => string.Join(' ', Enumerable.Repeat("Concepción", veces));

    /// <summary>
    /// Con el puesto más largo y una Empresa contratista que cabe en una línea: letra del nombre en milímetros, líneas del puesto
    /// delante y si la Empresa sigue delante. Cada fila es un paso del orden en que los demás datos ceden el sitio al nombre.
    /// </summary>
    public static TheoryData<string, double, int, bool> PasosDelReparto => new()
    {
        { "Ana Ruiz Calvo", 4.2, 2, true },
        { "MARCO GÓMEZ MUÑOZ MORA", 4, 2, false },
        { Concepcion(5), 2.6, 2, true },
        { Concepcion(6), 2.6, 2, false },
        { Concepcion(8), 2.3, 1, false },
        { Concepcion(17), 2.05, 1, false },
        { Concepcion(21), 1.9, 0, false },
    };

    [Theory]
    [MemberData(nameof(PasosDelReparto))]
    public void El_puesto_y_la_Empresa_contratista_ceden_el_sitio_al_nombre_por_orden(
        string nombre, double letraDelNombre, int lineasDelPuesto, bool empresaDelante)
    {
        var carne = CarneFirmado(1) with { TrabajadorNombre = nombre, Puesto = PuestoMaximo };

        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(carne, TextosPdf));
        var pagina = documento.GetPage(1);
        var caras = Caras(pagina);
        var letras = LetrasDe(pagina, caras[0]);
        var (delante, detras) = (TextoDe(letras), TextoDe(LetrasDe(pagina, caras[1])));
        var (persona, empresa) = (SinEspacios(nombre), SinEspacios(carne.EmpresaNombre));

        delante.Should().HaveLength(letras.Length, "cada letra es un solo carácter y las posiciones coinciden").And.Contain(persona);
        var inicio = delante.IndexOf(persona, StringComparison.Ordinal);
        foreach (var letra in letras.Skip(inicio).Take(persona.Length))
            letra.FontSize.Should().BeApproximately(letraDelNombre * PuntosPorMm, 0.2);

        // El puesto se escribe justo después del nombre y, como no cabe entero, acaba en puntos suspensivos.
        var trasElNombre = inicio + persona.Length;
        delante.Contains('…').Should().Be(lineasDelPuesto > 0);
        delante[trasElNombre..].StartsWith("Técnica", StringComparison.Ordinal).Should().Be(lineasDelPuesto > 0);
        letras[trasElNombre..Math.Max(trasElNombre, delante.IndexOf('…') + 1)]
            .Select(l => Math.Round(l.StartBaseLine.Y, 1)).Distinct().Should().HaveCount(lineasDelPuesto);

        delante.Contains(empresa).Should().Be(empresaDelante);
        detras.Contains(empresa).Should().Be(!empresaDelante, "la Empresa contratista sale en una de las dos caras y solo en una");
        TextoDeLaHoja(pagina).Should().Contain(SinEspacios(PuestoMaximo)).And.Contain(empresa).And.Contain(persona);
        ComprobarQueNadaSolapa(letras, caras[0]);
    }

    [Theory]
    [InlineData("persona")]
    [InlineData("puesto")]
    [InlineData("Empresa contratista")]
    public void Un_nombre_un_puesto_o_una_Empresa_contratista_de_la_longitud_maxima_se_descargan_sin_aviso(string caso)
    {
        var carne = CarneFirmado(1);
        carne = caso switch
        {
            "persona" => carne with { TrabajadorNombre = NombreMaximoPalabrasAnchas },
            "puesto" => carne with { Puesto = PuestoMaximo },
            _ => carne with { EmpresaNombre = EmpresaMaxima },
        };
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([carne]));
        var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
        modulo.SetupVoid("descargarPdf", _ => true).SetVoidResult();

        var cut = Render<Credenciales>();
        cut.WaitForElement("tbody tr button").Click();

        cut.WaitForAssertion(() => modulo.Invocations["descargarPdf"].Should().ContainSingle());
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "No se ha generado el carné porque el nombre de la persona no cabe en la tarjeta.", false)]
    [InlineData("ca-ES", "No s'ha generat el carnet perquè el nom de la persona no cap a la targeta.", false)]
    [InlineData("es-ES", "No se ha generado el carné porque el nombre de la persona no cabe en la tarjeta.", true)]
    public void Si_un_nombre_mas_largo_de_lo_que_admite_el_dominio_no_cabe_la_pantalla_lo_dice_y_no_descarga_nada(string cultura, string aviso, bool palabraLarga)
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo(cultura);
            // Una palabra que requiere cortes y un exceso de líneas. Evita medir 3.000 prefijos en cada tamaño de letra.
            var nombre = palabraLarga ? new string('W', 400) + " " + NombreQueNoCabe : NombreQueNoCabe;
            var carne = CarneFirmado(1) with { TrabajadorNombre = nombre };
            Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([carne]));
            var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");

            var cut = Render<Credenciales>();
            cut.WaitForElement("tbody tr button").Click();

            cut.WaitForElement("[role=alert]").TextContent.Should().StartWith(aviso);
            modulo.Invocations.Where(i => i.Identifier == "descargarPdf").Should().BeEmpty();
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    [Fact]
    public async Task El_error_de_un_carne_dice_de_quien_es_aunque_se_mire_a_otra_persona()
    {
        var conError = CarneFirmado(1) with { CredencialId = Guid.NewGuid(), TrabajadorNombre = "Ana Torres" };
        var otra = CarneFirmado(1) with { CredencialId = Guid.NewGuid(), TrabajadorNombre = "Berta Ruiz" };
        Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([conError, otra]));
        JSInterop.SetupModule("./js/descarga-pdf-unido.js").SetupVoid("descargarPdf", _ => true)
            .SetException(new InvalidOperationException());
        var cut = Render<Credenciales>();
        cut.WaitForElement($"tr[data-credencial='{conError.CredencialId}'] button").Click();
        cut.WaitForElement("[role=alert]");

        async Task BuscarAsync(string texto, int filas)
        {
            await cut.Find("input[type=search]").InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = texto });
            cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(filas));
        }

        cut.Find("[role=alert]").TextContent.Should().Contain("Ana Torres");
        await BuscarAsync("Berta", 1);
        cut.Find("[role=alert]").TextContent.Should().Contain("Ana Torres").And.NotContain("Berta");
    }

    [Theory]
    [InlineData("es-ES", "Empresa empleadora", "Lleva siempre tu documento de identidad.", "Si lo pierdes, avisa a tu empresa.")]
    [InlineData("ca-ES", "Empresa ocupadora", "Porta sempre el teu document d'identitat.", "Si el perds, avisa la teva empresa.")]
    public void Los_textos_reales_de_cada_idioma_caben_en_la_tarjeta_con_tres_Centros_y_la_Empresa_detras(
        string cultura, string empresa, string documento, string pie)
    {
        var anterior = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo(cultura);
            var carne = CarneFirmado(3) with { EmpresaNombre = EmpresaMaxima };
            Services.AddScoped<ICarnesTenantTec>(_ => new CarnesDoble([carne]));
            using var pdf = new MemoryStream();
            var modulo = JSInterop.SetupModule("./js/descarga-pdf-unido.js");
            modulo.SetupVoid("descargarPdf", invocacion =>
            {
                ((DotNetStreamReference)invocacion.Arguments[1]!).Stream.CopyTo(pdf);
                return true;
            }).SetVoidResult();

            var cut = Render<Credenciales>();
            cut.WaitForElement("tbody tr button").Click();

            cut.WaitForAssertion(() => modulo.Invocations["descargarPdf"].Should().ContainSingle());
            cut.FindAll("[role=alert]").Should().BeEmpty();
            using var abierto = PdfPigDocument.Open(pdf.ToArray());
            var pagina = abierto.GetPages().Should().ContainSingle().Subject;
            ComprobarQueTodoQuedaDentro(pagina);
            foreach (var cara in Caras(pagina))
                ComprobarQueNadaSolapa(LetrasDe(pagina, cara), cara);
            TextoDe(LetrasDe(pagina, Caras(pagina)[0])).Should().Contain("3Centr", "el número de Centros sale entero").And.NotContain("…");
            TextoDe(LetrasDe(pagina, Caras(pagina)[1])).Should().Contain(SinEspacios(empresa)).And.Contain(SinEspacios(documento)).And.Contain(SinEspacios(pie));
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = anterior;
        }
    }

    private static byte[] PaginaSuelta(byte[] pdf, int indice)
    {
        using var origen = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        using var suelta = new PdfSharp.Pdf.PdfDocument();
        suelta.AddPage(origen.Pages[indice]);
        using var flujo = new MemoryStream();
        suelta.Save(flujo, false);
        return flujo.ToArray();
    }

    private static string TextoDeLaHoja(UglyToad.PdfPig.Content.Page pagina)
    {
        var enTarjeta = Caras(pagina).SelectMany(c => LetrasDe(pagina, c)).ToHashSet(ReferenceEqualityComparer.Instance);
        return TextoDe(pagina.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value) && !enTarjeta.Contains(l)));
    }

    private static void ComprobarQueTodoQuedaDentro(UglyToad.PdfPig.Content.Page pagina)
    {
        var areaVisible = pagina.CropBox.Bounds;
        foreach (var letra in pagina.Letters.Where(letra => !string.IsNullOrWhiteSpace(letra.Value)))
            ComprobarDentro(letra.BoundingBox);

        var tramosQr = pagina.Paths.Where(trazado => trazado.IsFilled).ToArray();
        tramosQr.Should().NotBeEmpty("el QR vectorial está dibujado");
        foreach (var tramo in tramosQr)
            ComprobarDentro(Assert.IsType<PdfRectangle>(tramo.GetBoundingRectangle()));

        void ComprobarDentro(PdfRectangle limites)
        {
            limites.Left.Should().BeGreaterThan(areaVisible.Left);
            limites.Right.Should().BeLessThan(areaVisible.Right);
            limites.Bottom.Should().BeGreaterThan(areaVisible.Bottom);
            limites.Top.Should().BeLessThan(areaVisible.Top);
        }
    }

    private static CarneTecDto CarneDeNombresLargos() =>
        Carne("María de los Ángeles Etxeberria Goikoetxea", "Compañía Aragonesa de Logística y Distribución S.A.", true, TokenSecreto) with
        {
            EmpresaNombre = "Montajes e Instalaciones Frigoríficas del Moncayo S.L.",
            Puesto = "Técnica de mantenimiento eléctrico",
        };

    [Fact]
    public void Una_Empresa_que_no_cabe_en_una_linea_sale_entera_detras_y_no_delante()
    {
        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(CarneDeNombresLargos(), TextosPdf));
        var pagina = documento.GetPage(1);
        var caras = Caras(pagina).Select(c => TextoDe(LetrasDe(pagina, c))).ToArray();

        caras[0].Should().NotContain("Montajes").And.NotContain("Empresaempleadora");
        caras[1].Should().Contain("EmpresaempleadoraMontajeseInstalacionesFrigoríficasdelMoncayoS.L.");

        using var corta = PdfPigDocument.Open(GeneradorPdfCarne.Generar(CarneFirmado(1), TextosPdf));
        var paginaCorta = corta.GetPage(1);
        var carasCorta = Caras(paginaCorta).Select(c => TextoDe(LetrasDe(paginaCorta, c))).ToArray();
        carasCorta[0].Should().Contain("MontajesMoncayoS.L.");
        carasCorta[1].Should().NotContain("Empresaempleadora", "si cabe delante, detrás no se repite");
    }

    private const double PuntosPorMm = 72 / 25.4;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void La_tarjeta_mide_CR80_y_su_QR_se_lee_completo_con_modulos_de_medio_milimetro_o_mas(int centros)
    {
        var carne = CarneFirmado(centros);
        carne.Tokens.Should().ContainSingle("hasta tres Centros caben en una tarjeta");
        var pdf = GeneradorPdfCarne.Generar(carne, TextosPdf);

        CaeManager.E2ETests.LectorQrDeCarnePdf.LeerToken(pdf).Should().Be(carne.Tokens[0]);

        using var documento = PdfPigDocument.Open(pdf);
        var pagina = documento.GetPage(1);
        var caras = Caras(pagina);
        caras.Should().HaveCount(2).And.OnlyContain(c =>
            Math.Abs(c.Width - (53.98 * PuntosPorMm)) < 0.1 && Math.Abs(c.Height - (85.6 * PuntosPorMm)) < 0.1);
        // Se mide lo dibujado: cada tramo negro del QR tiene un módulo de alto.
        var tramos = pagina.Paths
            .Where(t => t.IsFilled && t.FillColor?.ToRGBValues() is (0, 0, 0))
            .Select(t => Assert.IsType<PdfRectangle>(t.GetBoundingRectangle())).ToArray();
        tramos.Should().NotBeEmpty();
        tramos.Min(t => t.Height).Should().BeGreaterThanOrEqualTo(0.498 * PuntosPorMm);
        tramos.Should().OnlyContain(t => t.Left > caras[0].Left && t.Right < caras[0].Right && t.Bottom > caras[0].Bottom);
    }

    [Fact]
    public void Con_cuatro_Centros_sale_una_tarjeta_por_Centro()
    {
        var carne = CarneFirmado(4);

        carne.Tokens.Should().HaveCount(4);
        LeerTextoDelPdf(carne).Should().HaveCount(4);
    }

    [Fact]
    public void Un_carne_ya_emitido_con_ocho_Centros_se_sigue_verificando_con_el_tope_de_hoy()
    {
        ConFirmante((llavero, hoy) =>
        {
            var centros = Enumerable.Range(1, 8)
                .Select(_ => new CaeManager.Application.Inbound.CredencialesAcceso.CentroConFechaMaxima(Guid.NewGuid(), FechaMaximaQr)).ToList();
            // El firmante ya no puede emitir ocho: se compone como los de antes, con la misma clave.
            var (kid, privada) = llavero.ActivaParaFirmar(FechaMaximaQr);
            using (privada)
            {
                var cuerpo = CaeManager.Infrastructure.Inbound.FormatoTokenCredencial.Cuerpo(kid, Guid.NewGuid(), 12, centros);
                var emitido = CaeManager.Infrastructure.Inbound.FormatoTokenCredencial.Componer(cuerpo,
                    CaeManager.Infrastructure.Inbound.FormatoTokenCredencial.NormalizarSBaja(privada.SignData(
                        CaeManager.Infrastructure.Inbound.FormatoTokenCredencial.Bytes(cuerpo),
                        System.Security.Cryptography.HashAlgorithmName.SHA256,
                        System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));

                hoy.Verificar(emitido)!.Centros.Should().BeEquivalentTo(centros);
            }
        });
    }

    [Theory]
    [InlineData(1, 3, 3)]
    [InlineData(3, 3, 1)]
    [InlineData(3, 4, 4)]
    [InlineData(8, 3, 1)]
    [InlineData(8, 4, 4)]
    [InlineData(100_000, 8, 8)]
    public void Ningun_codigo_nuevo_lleva_mas_de_tres_Centros_diga_lo_que_diga_la_configuracion(int configurado, int centros, int codigos)
    {
        ConFirmante((llavero, _) =>
        {
            var firmante = new CaeManager.Infrastructure.Inbound.FirmanteCredencialAcceso(llavero, Microsoft.Extensions.Options.Options.Create(
                new CaeManager.Infrastructure.Inbound.OpcionesFirmaCredencialAcceso { MaxCentrosPorToken = configurado }));

            var emitidos = firmante.Firmar(new(Guid.NewGuid(), 12, Enumerable.Range(1, centros)
                .Select(_ => new CaeManager.Application.Inbound.CredencialesAcceso.CentroConFechaMaxima(Guid.NewGuid(), FechaMaximaQr)).ToList()));

            emitidos.Should().HaveCount(codigos);
            emitidos.Should().OnlyContain(t => firmante.Verificar(t)!.Centros.Count <= 3);
        });
    }

    [Fact]
    public void La_tarjeta_lleva_la_fecha_y_la_emision_y_ni_el_documento_de_identidad_ni_ningun_estado()
    {
        var carne = CarneFirmado(1);

        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(carne, TextosPdf));
        var texto = documento.GetPage(1).Text;

        texto.Should().Contain("Acceso hasta").And.Contain("24/11/2026").And.Contain("Emitido el 23/11/2026")
            .And.Contain("Centros y fin de acceso").And.Contain("Lleva siempre tu");
        texto.Should().NotContainAny("DNI", "NIE", "Vigente", "Disponible", "Emitida", "Revocada", "Apto", "Tenant", "TCE", "TEC");
    }

    [Fact]
    public void Delante_sale_la_fecha_mas_proxima_y_detras_los_Centros_empiezan_por_ella()
    {
        var carne = CarneConDistintasFechas(TokenSecreto);
        carne = carne with { Centros = [.. carne.Centros.Reverse()] };

        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(carne, TextosPdf));
        var pagina = documento.GetPage(1);
        var caras = Caras(pagina).Select(c => TextoDe(LetrasDe(pagina, c))).ToArray();

        caras[0].Should().Contain("Accesohasta23/11/2026").And.NotContain("24/11/2026").And.Contain("3Centros");
        caras[1].Should().Contain("PlantaNorte23/11/2026AlmacénPlaza24/11/2026TallerCentral24/11/2026");
    }

    public static TheoryData<string> DatosQueFaltanOSobran => new()
    {
        "completo", "sin puesto", "sin Empresa", "sin fecha", "nombre largo", "Cliente empresarial largo", "Centros largos", "todo largo",
    };

    [Theory]
    [MemberData(nameof(DatosQueFaltanOSobran))]
    public void La_tarjeta_no_corta_ni_solapa_ningun_texto_falte_o_sobre_lo_que_sea(string caso)
    {
        var completo = CarneFirmado(3);
        var carne = caso switch
        {
            "sin puesto" => completo with { Puesto = null },
            "sin Empresa" => completo with { EmpresaNombre = string.Empty },
            "sin fecha" => completo with { Centros = [.. completo.Centros.Select(c => c with { ValidoHastaQr = null })] },
            "todo largo" => CarneDeNombresLargos(),
            "nombre largo" => completo with { TrabajadorNombre = "María de los Ángeles Fernández de Córdoba y Martínez de Irujo" },
            "Cliente empresarial largo" => completo with { ClienteNombre = "Compañía Logística Internacional del Delta del Sur S.A." },
            "Centros largos" => completo with
            {
                Centros = [.. completo.Centros.Select(c => c with { Nombre = $"{c.Nombre}, tratamiento de aguas residuales" })],
            },
            _ => completo,
        };

        using var documento = PdfPigDocument.Open(GeneradorPdfCarne.Generar(carne, TextosPdf));
        var pagina = documento.GetPage(1);
        var caras = Caras(pagina);
        var (delante, detras) = (LetrasDe(pagina, caras[0]), LetrasDe(pagina, caras[1]));

        TextoDe(delante).Should().Contain(SinEspacios(carne.TrabajadorNombre)).And.Contain(SinEspacios(carne.ClienteNombre)).And.NotContain("…");
        if (carne.Puesto is { } puesto)
            TextoDe(delante).Should().Contain(SinEspacios(puesto));
        if (carne.EmpresaNombre.Length > 0)
            TextoDe([.. delante, .. detras]).Should().Contain(SinEspacios(carne.EmpresaNombre));
        TextoDe(detras).Should().Contain(SinEspacios(carne.ClienteNombre)).And.Contain(SinEspacios(TextosPdf.Tarjeta.Pie)).And.NotContain("…");
        foreach (var centro in carne.Centros)
            TextoDe(detras).Should().Contain(SinEspacios(centro.Nombre));

        foreach (var (letras, cara) in new[] { (delante, caras[0]), (detras, caras[1]) })
        {
            letras.Min(l => l.FontSize).Should().BeGreaterThan((2.5 * PuntosPorMm) - 0.05, "el diseño fija 2,5 mm como letra mínima");
            ComprobarQueNadaSolapa(letras, cara);
        }
    }

    private static void ComprobarQueNadaSolapa(UglyToad.PdfPig.Content.Letter[] letras, PdfRectangle cara)
    {
        letras.Should().OnlyContain(l => l.BoundingBox.Left >= cara.Left && l.BoundingBox.Right <= cara.Right
            && l.BoundingBox.Bottom >= cara.Bottom && l.BoundingBox.Top <= cara.Top);
        var horizontales = letras.Where(l => l.TextOrientation == UglyToad.PdfPig.Content.TextOrientation.Horizontal).ToArray();
        foreach (var a in horizontales)
            horizontales.Where(b => b.StartBaseLine.Y < a.StartBaseLine.Y - 1).Should().NotContain(b => Solapan(a.BoundingBox, b.BoundingBox));
    }

    // El borde de cada cara es el único trazado del PDF con el alto de la tarjeta; de izquierda a derecha, delante y detrás.
    private static PdfRectangle[] Caras(UglyToad.PdfPig.Content.Page pagina) =>
        [.. pagina.Paths.Where(t => t.IsStroked).Select(t => t.GetBoundingRectangle()).OfType<PdfRectangle>()
            .Where(r => r.Height > 80 * PuntosPorMm).OrderBy(r => r.Left)];

    private static UglyToad.PdfPig.Content.Letter[] LetrasDe(UglyToad.PdfPig.Content.Page pagina, PdfRectangle cara) =>
        [.. pagina.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)
            && l.StartBaseLine.X > cara.Left && l.StartBaseLine.X < cara.Right && l.StartBaseLine.Y > cara.Bottom && l.StartBaseLine.Y < cara.Top)];

    private static string TextoDe(IEnumerable<UglyToad.PdfPig.Content.Letter> letras) => string.Concat(letras.Select(l => l.Value));

    private static string SinEspacios(string texto) => texto.Replace(" ", string.Empty);

    private static bool Solapan(PdfRectangle a, PdfRectangle b) =>
        Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left) > 0.5 && Math.Min(a.Top, b.Top) - Math.Max(a.Bottom, b.Bottom) > 0.5;

    /// <summary>Un carné con los códigos del firmante real, para que un cambio en su longitud se note en la medida del QR.</summary>
    private static CarneTecDto CarneFirmado(int centros)
    {
        IReadOnlyList<string> tokens = [];
        ConFirmante((_, hoy) => tokens = hoy.Firmar(new(Guid.NewGuid(), 12, Enumerable.Range(1, centros)
            .Select(_ => new CaeManager.Application.Inbound.CredencialesAcceso.CentroConFechaMaxima(Guid.NewGuid(), FechaMaximaQr)).ToList())));
        return Carne("Ana Ruiz Calvo", "Logística Delta Sur S.A.", true, [.. tokens]) with
        {
            Centros = [.. Enumerable.Range(1, centros).Select(i => new CentroCarneTecDto($"Planta {i}", FechaMaximaQr, FechaMaximaQr))],
        };
    }

    /// <summary>El firmante real con el tope por omisión, y su llavero.</summary>
    private static void ConFirmante(
        Action<CaeManager.Infrastructure.Inbound.LlaveroCredencialAcceso, CaeManager.Infrastructure.Inbound.FirmanteCredencialAcceso> accion)
    {
        var directorio = Path.Combine(Path.GetTempPath(), $"carne-{Guid.NewGuid():N}");
        try
        {
            var llavero = new CaeManager.Infrastructure.Inbound.LlaveroCredencialAcceso(Path.Combine(directorio, "llavero.json"),
                new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
            accion(llavero, new(llavero, Microsoft.Extensions.Options.Options.Create(new CaeManager.Infrastructure.Inbound.OpcionesFirmaCredencialAcceso())));
        }
        finally
        {
            if (Directory.Exists(directorio))
                Directory.Delete(directorio, recursive: true);
        }
    }

    [Fact]
    public void No_genera_el_PDF_de_un_carne_no_disponible()
    {
        var generar = () => GeneradorPdfCarne.Generar(Carne("Luis Gómez Ara", "Logística Delta Sur", false), TextosPdf);

        generar.Should().Throw<InvalidOperationException>();
    }
}
