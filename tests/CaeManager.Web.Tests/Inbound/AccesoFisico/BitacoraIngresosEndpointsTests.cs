using System.Security.Claims;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Exportacion;
using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.AccesoFisico.Recursos;
using CaeManager.Web.Reportes;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests.Inbound.AccesoFisico;

/// <summary>
/// Descarga de la bitácora de ingresos (AF-08a): los roles de los listados en los metadatos reales de las dos rutas (el rol de
/// control de acceso y el rol Cliente reciben la denegación), y que el fichero lleva todas las filas del universo de la consulta,
/// más allá del lote de 500, con el mismo número que anota el rastro de exportación.
/// </summary>
public class BitacoraIngresosEndpointsTests
{
    [Theory]
    [InlineData(Roles.ControlAcceso, false)]
    [InlineData(Roles.Cliente, false)]
    [InlineData(Roles.GestorCae, true)]
    [InlineData(Roles.Consulta, true)]
    [InlineData(Roles.Administrador, true)]
    public async Task Las_tres_descargas_exigen_los_roles_de_los_listados(string rol, bool admitido)
    {
        var builder = WebApplication.CreateBuilder();
        // Con los servicios registrados, como en la aplicación: sin ellos, el enlace de parámetros los tomaría por el cuerpo.
        builder.Services.AddSingleton<IMediator>(new MediadorFalso(0));
        builder.Services.AddSingleton<IRegistroExportacionService>(new RegistroCapturador());
        builder.Services.AddSingleton<IStringLocalizer<TextosBitacoraIngresos>>(new TextosQueDevuelvenLaClave());
        await using var app = builder.Build();
        app.MapBitacoraIngresosEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        var autorizacion = new ServiceCollection().AddLogging().AddAuthorizationCore().BuildServiceProvider()
            .GetRequiredService<IAuthorizationService>();
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "Prueba"));

        endpoints.Select(e => e.RoutePattern.RawText).Should().BeEquivalentTo(
            [BitacoraIngresosEndpoints.RutaCsv, BitacoraIngresosEndpoints.RutaExcel, BitacoraIngresosEndpoints.RutaResumenPdf]);
        foreach (var endpoint in endpoints)
        {
            var politica = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>().Should().ContainSingle(endpoint.DisplayName).Subject;
            (await autorizacion.AuthorizeAsync(usuario, null, politica)).Succeeded.Should().Be(admitido, $"{rol} en {endpoint.RoutePattern.RawText}");
            endpoint.Metadata.Should().NotContain(m => m is IAllowAnonymous);
        }
    }

    [Fact]
    public async Task El_CSV_lleva_todas_las_filas_del_universo_mas_alla_del_lote_y_el_rastro_las_cuenta()
    {
        var mediador = new MediadorFalso(1_234);
        var registro = new RegistroCapturador();

        var resultado = await BitacoraIngresosEndpoints.ExportarCsvAsync(
            mediador, registro, new TextosQueDevuelvenLaClave(), CancellationToken.None,
            centro: Guid.Empty.ToString(), trabajador: "Ana", desde: "2026-11-01", hasta: "2026-11-30");

        var fichero = resultado.Should().BeOfType<FileContentHttpResult>().Subject;
        var lineas = Encoding.UTF8.GetString(fichero.FileContents.ToArray()).TrimStart('﻿')
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lineas.Should().HaveCount(1 + 1_234, "la cabecera y una línea por ingreso");
        lineas[0].Should().Be("ColFecha;ExportColEntrada;ExportColSalida;ColHoras;ColTrabajador;ColEmpresa;ColCentro;ExportColObservaciones");
        registro.Filas.Should().Be(1_234, "la cifra del rastro es la del fichero");
        mediador.Consultas.Should().ContainSingle("el fichero sale de una sola lectura").Which.MaximoSinPaginar
            .Should().Be(PaginadorExportacion.MaximoElementosPorDefecto);
        mediador.Consultas[0].Trabajador.Should().Be("Ana");
        mediador.Consultas[0].Desde.Should().Be(new DateOnly(2026, 11, 1));
        mediador.Consultas[0].Hasta.Should().Be(new DateOnly(2026, 11, 30));
        registro.Criterios!["trabajador"].Should().Be("true", "un nombre de persona no llega al rastro");
        registro.Criterios.Values.Should().NotContain("Ana");
    }

    [Fact]
    public async Task El_CSV_escribe_sin_salida_las_horas_y_neutraliza_una_formula_en_el_nombre()
    {
        var entrada = new DateTime(2026, 11, 10, 7, 0, 0, DateTimeKind.Utc);
        var mediador = new MediadorFalso(0,
        [
            new IngresoBitacoraDto
            {
                EntradaId = Guid.NewGuid(), EntradaUtc = entrada, SalidaUtc = entrada.AddHours(8).AddMinutes(5),
                SalidaSinCarne = true, Trabajador = "=HYPERLINK(\"x\")", EmpresaContratista = null, Centro = "Nave norte",
            },
            new IngresoBitacoraDto { EntradaId = Guid.NewGuid(), EntradaUtc = entrada, Trabajador = "Ana Pérez", EmpresaContratista = "Montajes", Centro = null },
        ]);

        var resultado = await BitacoraIngresosEndpoints.ExportarCsvAsync(
            mediador, new RegistroCapturador(), new TextosQueDevuelvenLaClave(), CancellationToken.None, desde: "2026-11-01", hasta: "2026-11-30");

        var lineas = Encoding.UTF8.GetString(((FileContentHttpResult)resultado).FileContents.ToArray()).TrimStart('﻿')
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lineas[1].Should().Be("10/11/2026;08:00;16:05;8 h 05;\"'=HYPERLINK(\"\"x\"\")\";EmpresaNoDisponible;Nave norte;SalidaSinCarne");
        lineas[2].Should().Be("10/11/2026;08:00;SinSalida;;Ana Pérez;Montajes;CentroNoDisponible;");
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+34 600", "'+34 600")]
    [InlineData("-2", "'-2")]
    [InlineData("@SUMA(A1)", "'@SUMA(A1)")]
    [InlineData("\tAna", "'\tAna")]
    [InlineData("\rAna", "\"'\rAna\"")]
    [InlineData("Ana=Pérez", "Ana=Pérez")]
    [InlineData("", "")]
    [InlineData("Montajes; S.L.", "\"Montajes; S.L.\"")]
    [InlineData("Nave \"norte\"", "\"Nave \"\"norte\"\"\"")]
    [InlineData("Línea\nsegunda", "\"Línea\nsegunda\"")]
    [InlineData("Montajes, S.L.", "Montajes, S.L.")]
    public void Una_celda_del_CSV_neutraliza_formulas_y_entrecomilla_con_el_separador_propio(string valor, string esperado)
    {
        BitacoraIngresosEndpoints.SeparadorCsv.Should().Be(';');
        BitacoraIngresosEndpoints.TextoCsv(valor).Should().Be(esperado);
    }

    [Theory]
    [InlineData("=HYPERLINK(\"x\")")]
    [InlineData("+1")]
    [InlineData("-1")]
    [InlineData("@x")]
    [InlineData("\tx")]
    [InlineData("\rx")]
    [InlineData("a;b")]
    [InlineData("a\"b")]
    [InlineData("a\r\nb")]
    [InlineData("Ana Pérez")]
    public void La_celda_del_CSV_escapa_igual_que_la_liquidacion_del_Operador_CAE_externo(string valor) =>
        BitacoraIngresosEndpoints.TextoCsv(valor).Should().Be(CaeManager.Web.Features.Facturacion.LiquidacionOperadorCsv.Texto(valor));

    [Fact]
    public async Task El_rastro_de_la_descarga_Excel_tampoco_lleva_el_texto_del_filtro_de_Trabajador()
    {
        var registro = new RegistroCapturador();

        var resultado = await BitacoraIngresosEndpoints.ExportarExcelAsync(
            new MediadorFalso(1), registro, new TextosQueDevuelvenLaClave(), CancellationToken.None, trabajador: "Marta López", desde: "2026-11-01", hasta: "2026-11-30");
        await ((FileStreamHttpResult)resultado).FileStream.DisposeAsync();

        registro.Criterios!["trabajador"].Should().Be("true");
        registro.Criterios.Values.Should().NotContain(v => v.Contains("Marta", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sin_filtro_de_Trabajador_el_rastro_no_anota_la_clave()
    {
        var registro = new RegistroCapturador();

        await BitacoraIngresosEndpoints.ExportarCsvAsync(
            new MediadorFalso(1), registro, new TextosQueDevuelvenLaClave(), CancellationToken.None, trabajador: "   ", desde: "2026-11-01", hasta: "2026-11-30");

        registro.Criterios!.Should().NotContainKey("trabajador");
    }

    [Theory]
    [InlineData(11, 20, 22, 59, 1, "20/11/2026", "23:59", "21/11/2026 00:00", "0 h 01")]
    [InlineData(7, 20, 22, 0, 60, "21/07/2026", "00:00", "01:00", "1 h 00")]
    [InlineData(3, 29, 0, 30, 60, "29/03/2026", "01:30", "03:30", "1 h 00")]
    [InlineData(10, 25, 0, 30, 60, "25/10/2026", "02:30 UTC+02:00", "02:30 UTC+01:00", "1 h 00")]
    public async Task El_CSV_y_el_Excel_conservan_el_dia_de_salida_y_la_duracion_real_en_hora_peninsular(
        int mes, int dia, int hora, int minuto, int minutos,
        string fecha, string entrada, string salida, string duracion)
    {
        var inicio = new DateTime(2026, mes, dia, hora, minuto, 0, DateTimeKind.Utc);
        var mediador = new MediadorFalso(1,
        [
            new IngresoBitacoraDto
            {
                EntradaId = Guid.NewGuid(),
                EntradaUtc = inicio,
                SalidaUtc = inicio.AddMinutes(minutos),
                Trabajador = "Ana Pérez",
            },
        ]);
        var textos = new TextosQueDevuelvenLaClave();
        var registro = new RegistroCapturador();
        var diaEntrada = DateOnly.ParseExact(fecha, "dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var filtro = BitacoraIngresosUi.Dia(diaEntrada);

        var csv = await BitacoraIngresosEndpoints.ExportarCsvAsync(mediador, registro, textos, CancellationToken.None,
            desde: filtro, hasta: filtro);
        var contenido = csv.Should().BeOfType<FileContentHttpResult>().Subject.FileContents;
        Encoding.UTF8.GetString(contenido.ToArray()).Split("\r\n")[1].Split(';').Take(4)
            .Should().Equal(fecha, entrada, salida, duracion);

        var excel = await BitacoraIngresosEndpoints.ExportarExcelAsync(
            mediador, registro, textos, CancellationToken.None, desde: filtro, hasta: filtro);
        using var libro = new XLWorkbook(((FileStreamHttpResult)excel).FileStream);
        Enumerable.Range(1, 4).Select(columna => libro.Worksheet(1).Cell(2, columna).GetString())
            .Should().Equal(fecha, entrada, salida, duracion);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("2026-11-01", null)]
    [InlineData(null, "2026-11-30")]
    [InlineData("2026-11-01", "30/11")]
    [InlineData("0001-01-01", "9999-12-31")]
    [InlineData("2025-11-29", "2026-11-30")]
    [InlineData("2026-11-30", "2026-11-29")]
    [InlineData("", "2026-11-29")]
    [InlineData("2026-11-29", "")]
    public async Task Sin_un_rango_admitido_ni_el_CSV_ni_el_Excel_leen_la_bitacora(string? desde, string? hasta)
    {
        var mediador = new MediadorFalso(1);
        var registro = new RegistroCapturador();

        (await BitacoraIngresosEndpoints.ExportarCsvAsync(mediador, registro, new TextosQueDevuelvenLaClave(),
            CancellationToken.None, desde: desde, hasta: hasta)).Should().BeOfType<BadRequest>();
        (await BitacoraIngresosEndpoints.ExportarExcelAsync(mediador, registro, new TextosQueDevuelvenLaClave(),
            CancellationToken.None, desde: desde, hasta: hasta)).Should().BeOfType<BadRequest>();

        mediador.Consultas.Should().BeEmpty();
        registro.Criterios.Should().BeNull("no hay descarga que anotar");
    }

    [Fact]
    public async Task El_Excel_marca_en_observaciones_la_salida_sin_carne()
    {
        var entrada = new DateTime(2026, 11, 10, 7, 0, 0, DateTimeKind.Utc);
        var mediador = new MediadorFalso(0,
        [
            new IngresoBitacoraDto
            {
                EntradaId = Guid.NewGuid(), EntradaUtc = entrada, SalidaUtc = entrada.AddHours(8), SalidaSinCarne = true,
                Trabajador = "Ana Pérez", EmpresaContratista = "Montajes", Centro = "Nave norte",
            },
        ]);

        var resultado = await BitacoraIngresosEndpoints.ExportarExcelAsync(
            mediador, new RegistroCapturador(), new TextosQueDevuelvenLaClave(), CancellationToken.None, desde: "2026-11-01", hasta: "2026-11-30");

        using var libro = new XLWorkbook(((FileStreamHttpResult)resultado).FileStream);
        libro.Worksheet(1).Cell(1, 8).GetString().Should().Be("ExportColObservaciones");
        libro.Worksheet(1).Cell(2, 8).GetString().Should().Be("SalidaSinCarne");
    }

    [Fact]
    public async Task El_Excel_lleva_todas_las_filas_del_universo_y_el_rastro_las_cuenta()
    {
        var mediador = new MediadorFalso(501);
        var registro = new RegistroCapturador();

        var resultado = await BitacoraIngresosEndpoints.ExportarExcelAsync(
            mediador, registro, new TextosQueDevuelvenLaClave(), CancellationToken.None, empresa: "no-es-un-guid", desde: "2026-11-01", hasta: "2026-11-30");

        var fichero = resultado.Should().BeOfType<FileStreamHttpResult>().Subject;
        using var libro = new XLWorkbook(fichero.FileStream);
        libro.Worksheet(1).RowsUsed().Count().Should().Be(1 + 501);
        registro.Filas.Should().Be(501);
        mediador.Consultas.Should().ContainSingle("el fichero sale de una sola lectura");
        mediador.Consultas[0].EmpresaContratistaId.Should().BeNull("un identificador que no es Guid no filtra");
        registro.Criterios!.Should().ContainKey("formato").WhoseValue.Should().Be("xlsx");
    }

    // ── Informe de permanencia en PDF (AF-11b) ────────────────────────────

    private static InformePermanenciaDto InformeDePrueba() => new(
        new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), 10,
        [new(null, "Ana Pérez", 4, 0.4m, TimeSpan.FromHours(32), 4, 1), new(null, "Luis Gil", 0, 0m, TimeSpan.Zero, 0, 2)],
        [new(Guid.NewGuid(), "Montajes Moncayo S.L.", 5, 0.5m, TimeSpan.FromHours(40), 5, 0)],
        []);

    [Fact]
    public async Task El_PDF_del_resumen_es_un_PDF_con_una_fila_por_grupo_y_el_rastro_cuenta_las_filas_sin_nombres()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        var mediador = new MediadorDeInforme(InformeDePrueba());
        var registro = new RegistroCapturador();
        var centro = Guid.NewGuid();

        var resultado = await BitacoraIngresosEndpoints.ExportarResumenPdfAsync(
            mediador, registro, new TextosQueDevuelvenLaClave(), CancellationToken.None,
            centro: centro.ToString(), desde: "2026-11-02", hasta: "2026-11-13", agrupar: "trabajador");

        var fichero = resultado.Should().BeOfType<FileContentHttpResult>().Subject;
        fichero.ContentType.Should().Be("application/pdf");
        fichero.FileDownloadName.Should().Be("informe-permanencia.pdf");
        Encoding.ASCII.GetString(fichero.FileContents.Span[..5]).Should().Be("%PDF-");
        mediador.Consulta.Should().Be(new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), centro));
        registro.Filas.Should().Be(2, "una fila por Trabajador del informe");
        registro.Criterios!["agrupar"].Should().Be("trabajador");
        registro.Criterios["formato"].Should().Be("pdf");
        registro.Criterios.Values.Should().NotContain(v => v.Contains("Ana") || v.Contains("Luis"), "un nombre de persona no llega al rastro");
    }

    [Theory]
    [InlineData("empresa", 1)]
    [InlineData("centro", 0)]
    [InlineData("algo-raro", 2)]
    public async Task El_PDF_agrupa_como_pide_el_criterio_y_lo_desconocido_es_por_Trabajador(string agrupar, int filasEsperadas)
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        var registro = new RegistroCapturador();

        await BitacoraIngresosEndpoints.ExportarResumenPdfAsync(
            new MediadorDeInforme(InformeDePrueba()), registro, new TextosQueDevuelvenLaClave(), CancellationToken.None,
            desde: "2026-11-02", hasta: "2026-11-13", agrupar: agrupar);

        registro.Filas.Should().Be(filasEsperadas);
    }

    [Fact]
    public void La_media_es_por_dia_con_presencia_y_no_por_ingreso()
    {
        // Un día con dos ingresos de 4 h: la media por día es 8 h (por ingreso saldría 4 h).
        var dosIngresosUnDia = new ResumenPermanenciaDto(null, "Ana", 1, 0.1m, TimeSpan.FromHours(8), 2, 0);
        var sinSalidas = dosIngresosUnDia with { Permanencia = TimeSpan.Zero, Ingresos = 0, IngresosSinSalida = 2 };

        BitacoraIngresosUi.MediaPorDia(dosIngresosUnDia, BitacoraIngresosUi.Agrupacion.Trabajador).Should().Be(BitacoraIngresosUi.Duracion(TimeSpan.FromHours(8)));
        BitacoraIngresosUi.MediaPorDia(sinSalidas, BitacoraIngresosUi.Agrupacion.Trabajador).Should().Be("—");
    }

    [Fact]
    public void En_el_PDF_dos_Trabajadores_con_el_mismo_nombre_llevan_su_Empresa_contratista_y_su_Centro()
    {
        var ana = new ResumenPermanenciaDto(null, "Ana Pérez", 1, 0.1m, TimeSpan.FromHours(2), 1, 0);
        var conProcedencia = ana with { Procedencia = new(["Montajes Moncayo S.L.", null], ["Nave norte"]) };

        string Nombre(ResumenPermanenciaDto r) =>
            BitacoraIngresosEndpoints.FilaResumen(r, BitacoraIngresosUi.Agrupacion.Trabajador, new TextosQueDevuelvenLaClave())[0];

        Nombre(ana).Should().Be("Ana Pérez");
        Nombre(conProcedencia).Should().Be("Ana Pérez\nMontajes Moncayo S.L., EmpresaNoDisponible · Nave norte");
        BitacoraIngresosUi.Procedencia(
                ana with { Procedencia = conProcedencia.Procedencia with { UltimasCifrasDocumento = "678" } }, new TextosConArgumentos())
            .Should().Be("Montajes Moncayo S.L., EmpresaNoDisponible · Nave norte · DocumentoAcabadoEn|678");
    }

    [Fact]
    public void El_PDF_dibuja_entera_la_procedencia_aunque_recorte_el_nombre()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        var filas = new[] { "Nave norte", "Nave sur" }.Select(centro => BitacoraIngresosEndpoints.FilaResumen(
            new ResumenPermanenciaDto(null, "José Antonio García Fernández", 1, 0.1m, TimeSpan.FromHours(2), 1, 0)
            {
                Procedencia = new(["Montajes Moncayo S.L."], [centro]),
            },
            BitacoraIngresosUi.Agrupacion.Trabajador, new TextosQueDevuelvenLaClave())).ToList();

        var pdf = GeneradorPdfResumenPermanencia.Generar("T", "S", ["A", "B", "C", "D", "E", "F"], [125, 100, 65, 70, 75, 80], filas);

        using var documento = UglyToad.PdfPig.PdfDocument.Open(pdf);
        var texto = string.Concat(documento.GetPages().SelectMany(p => p.GetWords()).Select(p => p.Text));
        texto.Should().Contain("…", "control: el nombre no cabe en su línea");
        texto.Split("MontajesMoncayoS.L.").Should().HaveCount(3, "una procedencia por fila");
        texto.Should().Contain("Navenorte").And.Contain("Navesur");
    }

    // Decisión del módulo: 240 h en 1 día es la suma de 30 Trabajadores, no la media de nadie; solo por Trabajador hay cifra.
    [Theory]
    [InlineData(BitacoraIngresosUi.Agrupacion.Trabajador, "8 h 00")]
    [InlineData(BitacoraIngresosUi.Agrupacion.Empresa, "—")]
    [InlineData(BitacoraIngresosUi.Agrupacion.Centro, "—")]
    public void La_media_solo_tiene_cifra_por_Trabajador_en_la_pantalla_y_en_la_celda_del_PDF(BitacoraIngresosUi.Agrupacion agrupacion, string media)
    {
        var grupo = new ResumenPermanenciaDto(null, "Grupo", 5, 0.5m, TimeSpan.FromHours(40), 5, 0);

        BitacoraIngresosUi.MediaPorDia(grupo, agrupacion).Should().Be(media);
        var fila = BitacoraIngresosEndpoints.FilaResumen(grupo, agrupacion, new TextosQueDevuelvenLaClave());
        fila.Should().Equal("Grupo", "5", "50 %", "40 h 00", media, "—");
    }

    [Theory]
    [InlineData(BitacoraIngresosUi.Agrupacion.Trabajador, false)]
    [InlineData(BitacoraIngresosUi.Agrupacion.Empresa, true)]
    [InlineData(BitacoraIngresosUi.Agrupacion.Centro, true)]
    public void Las_notas_del_PDF_llevan_las_definiciones_y_la_de_la_media_solo_si_no_es_por_Trabajador(BitacoraIngresosUi.Agrupacion agrupacion, bool conNotaDeMedia)
    {
        var consulta = new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13));

        var notas = BitacoraIngresosEndpoints.NotasPdf(consulta, InformeDePrueba(), agrupacion, new TextosConArgumentos());

        notas.Should().StartWith(["PieHoras", "ResPieFrecuencia"]);
        notas.Contains("ResPieMedia").Should().Be(conNotaDeMedia);
        notas.Should().HaveCount(conNotaDeMedia ? 3 : 2, "sin filtro de Centro ni de Empresa no hay nota de filtrado");
    }

    [Fact]
    public void La_nota_de_filtrado_del_PDF_nombra_el_Centro_y_la_Empresa_filtrados()
    {
        var centro = Guid.NewGuid();
        var empresa = Guid.NewGuid();
        var informe = InformeDePrueba() with
        {
            PorCentro = [new(centro, "Planta Zaragoza Norte", 6, 0.6m, TimeSpan.FromHours(48), 6, 0)],
            PorEmpresaContratista = [new(empresa, "Montajes Moncayo S.L.", 5, 0.5m, TimeSpan.FromHours(40), 5, 0)],
        };

        var soloCentro = BitacoraIngresosEndpoints.NotasPdf(
            new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), centro), informe,
            BitacoraIngresosUi.Agrupacion.Trabajador, new TextosConArgumentos());
        var soloEmpresa = BitacoraIngresosEndpoints.NotasPdf(
            new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), null, empresa), informe,
            BitacoraIngresosUi.Agrupacion.Trabajador, new TextosConArgumentos());
        var ambas = BitacoraIngresosEndpoints.NotasPdf(
            new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), centro, empresa), informe,
            BitacoraIngresosUi.Agrupacion.Trabajador, new TextosConArgumentos());

        soloCentro.Skip(2).Should().Equal("PdfFiltradoCentro|Planta Zaragoza Norte");
        soloEmpresa.Skip(2).Should().Equal("PdfFiltradoEmpresa|Montajes Moncayo S.L.");
        ambas.Skip(2).Should().Equal("PdfFiltradoCentro|Planta Zaragoza Norte", "PdfFiltradoEmpresa|Montajes Moncayo S.L.");
    }

    [Fact]
    public void La_nota_de_filtrado_sin_filas_o_sin_nombre_no_inventa_el_nombre()
    {
        var consulta = new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), Guid.NewGuid(), Guid.NewGuid());
        var sinNombre = InformeDePrueba() with
        {
            PorCentro = [new(Guid.NewGuid(), null, 1, 0.1m, TimeSpan.FromHours(1), 1, 0)],
            PorEmpresaContratista = [],
        };

        BitacoraIngresosEndpoints.NotasPdf(consulta, sinNombre, BitacoraIngresosUi.Agrupacion.Trabajador, new TextosConArgumentos())
            .Skip(2).Should().Equal("PdfFiltradoCentro|CentroNoDisponible", "PdfFiltradoEmpresa|—");
    }

    // El texto de un PDF no se lee sin abrir el binario: lo que el endpoint le da al generador se fija con ComponerPdf y un generador
    // que captura sus argumentos; que el generador dibuja las notas, por su efecto en el documento (ocupan líneas y, con muchas, páginas).
    private sealed record PdfCapturado(string Titulo, string Subtitulo, string[] Cabeceras, IReadOnlyList<string[]> Filas, IReadOnlyList<string> Notas);

    private static PdfCapturado Componer(ObtenerInformePermanenciaQuery consulta, InformePermanenciaDto informe, BitacoraIngresosUi.Agrupacion agrupacion)
    {
        PdfCapturado? capturado = null;
        BitacoraIngresosEndpoints.ComponerPdf(consulta, informe, agrupacion, new TextosConArgumentos(),
            (titulo, subtitulo, cabeceras, _, filas, notas) =>
            {
                capturado = new PdfCapturado(titulo, subtitulo, cabeceras, filas, notas);
                return [];
            });
        return capturado!;
    }

    [Fact]
    public void El_PDF_por_Empresa_contratista_con_filtro_lleva_la_media_en_blanco_las_notas_y_el_nombre_filtrado()
    {
        var empresa = Guid.NewGuid();
        var informe = InformeDePrueba();
        var consulta = new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13), null, empresa);

        var pdf = Componer(consulta, informe, BitacoraIngresosUi.Agrupacion.Empresa);

        pdf.Cabeceras[0].Should().Be("ColEmpresa");
        pdf.Filas.Should().ContainSingle().Which.Should().Equal("Montajes Moncayo S.L.", "5", "50 %", "40 h 00", "—", "—");
        pdf.Notas.Should().Equal("PieHoras", "ResPieFrecuencia", "ResPieMedia", "PdfFiltradoEmpresa|Montajes Moncayo S.L.");
    }

    [Fact]
    public void El_PDF_por_Trabajador_lleva_la_media_con_cifra_y_sin_la_nota_de_la_media()
    {
        var consulta = new ObtenerInformePermanenciaQuery(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 13));

        var pdf = Componer(consulta, InformeDePrueba(), BitacoraIngresosUi.Agrupacion.Trabajador);

        pdf.Filas[0].Should().Equal("Ana Pérez", "4", "40 %", "32 h 00", "8 h 00", "1");
        pdf.Notas.Should().Equal("PieHoras", "ResPieFrecuencia");
    }

    [Fact]
    public void El_PDF_ajusta_el_nombre_por_anchura_sin_partir_un_par_sustituto_ni_recortar_letras_estrechas()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        using var documento = new PdfSharp.Pdf.PdfDocument();
        using var graficos = XGraphics.FromPdfPage(documento.AddPage());
        var fuente = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Regular);
        var prefijo = new string('W', 12);
        var estrecho = new string('i', 40);
        var nombres = new[] { new string('W', 22), prefijo + "\U0001F600" + "bbbb", estrecho };
        var filas = nombres.Select(nombre => BitacoraIngresosEndpoints.FilaResumen(
            new ResumenPermanenciaDto(null, nombre, 1, 0.1m, TimeSpan.FromHours(1), 1, 0),
            BitacoraIngresosUi.Agrupacion.Trabajador, new TextosQueDevuelvenLaClave())).ToList();
        filas.Select(f => f[0]).Should().Equal(nombres, "el generador necesita los nombres completos para medirlos");

        const double disponible = 125 - 4;
        graficos.MeasureString(prefijo + "…", fuente).Width.Should().BeLessThanOrEqualTo(disponible);
        graficos.MeasureString(prefijo + "W…", fuente).Width.Should().BeGreaterThan(disponible);
        graficos.MeasureString(prefijo + "\U0001F600…", fuente).Width.Should().BeGreaterThan(disponible);
        graficos.MeasureString(estrecho, fuente).Width.Should().BeLessThanOrEqualTo(disponible);

        string[] cabeceras = ["A", "B", "C", "D", "E", "F"];
        double[] anchos = [125, 100, 65, 70, 75, 80];
        var real = GeneradorPdfResumenPermanencia.Generar("T", "S", cabeceras, anchos, filas);
        filas[0][0] = filas[1][0] = prefijo + "…";
        var referencia = PdfDeListado.Generar("T", "S", cabeceras, anchos, filas);
        Dibujo(real).Should().Equal(Dibujo(referencia));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void El_PDF_parte_las_notas_por_el_ancho_entre_margenes_sin_perder_texto(bool conEspacios)
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        using var documento = new PdfSharp.Pdf.PdfDocument();
        var pagina = documento.AddPage();
        using var graficos = XGraphics.FromPdfPage(pagina);
        var fuente = new XFont(EmbeddedFontResolver.NombreFuente, 9, XFontStyleEx.Regular);
        var disponible = pagina.Width.Point - 2 * 40;
        var capacidad = (int)(disponible / graficos.MeasureString("W", fuente).Width);
        var linea = new string('W', conEspacios ? capacidad * 2 / 3 : capacidad);
        var separador = conEspacios ? " " : "";
        var nota = linea + separador + linea + separador + linea;
        graficos.MeasureString(linea, fuente).Width.Should().BeLessThanOrEqualTo(disponible);
        graficos.MeasureString(linea + separador + (conEspacios ? linea : "W"), fuente).Width.Should().BeGreaterThan(disponible);

        var real = GeneradorPdfResumenPermanencia.Generar("T", "S", ["A"], [125], [], [nota]);
        var referencia = PdfDeListado.Generar("T", "S", ["A"], [125], [], [linea, linea, linea]);
        Dibujo(real).Should().Equal(Dibujo(referencia));
    }

    // Compara las instrucciones de dibujo con las de una tabla sin ajuste y con los cortes ya hechos.
    // Los metadatos del documento (identificador y fecha de creación) no forman parte de la comparación.
    private static byte[] Dibujo(byte[] pdf)
    {
        using var flujo = new MemoryStream(pdf);
        using var documento = PdfSharp.Pdf.IO.PdfReader.Open(flujo, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        documento.PageCount.Should().Be(1);
        return documento.Pages[0].Contents.CreateSingleContent().Stream!.Value;
    }

    [Fact]
    public void El_generador_del_PDF_dibuja_las_notas_bajo_la_tabla_y_las_pasa_a_otra_pagina_si_no_caben()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        string[] cabeceras = ["A", "B"];
        double[] anchos = [100, 100];
        IReadOnlyList<string[]> filas = [["x", "1"]];

        var sinNotas = GeneradorPdfResumenPermanencia.Generar("T", "S", cabeceras, anchos, filas);
        var conNotas = GeneradorPdfResumenPermanencia.Generar("T", "S", cabeceras, anchos, filas, ["Una nota breve.", "Otra nota breve."]);
        var conMuchasNotas = GeneradorPdfResumenPermanencia.Generar("T", "S", cabeceras, anchos, filas, Enumerable.Range(0, 120).Select(i => $"Nota {i}").ToList());

        Paginas(sinNotas).Should().Be(1);
        conNotas.Length.Should().BeGreaterThan(sinNotas.Length, "las notas añaden texto al documento");
        Paginas(conMuchasNotas).Should().BeGreaterThan(1, "las notas largas continúan en otra página");
    }

    private static int Paginas(byte[] pdf)
    {
        using var flujo = new MemoryStream(pdf);
        using var documento = PdfSharp.Pdf.IO.PdfReader.Open(flujo, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        return documento.PageCount;
    }

    [Theory]
    [InlineData(null, "2026-11-13")]
    [InlineData("2026-11-02", null)]
    [InlineData("02/11/2026", "2026-11-13")]
    [InlineData("2026-11-13", "2026-11-02")]
    [InlineData("0001-01-01", "2026-11-02")]
    [InlineData("2026-11-02", "9999-12-31")]
    public async Task El_PDF_sin_las_dos_fechas_validas_es_una_peticion_incorrecta_y_no_consulta_ni_deja_rastro(string? desde, string? hasta)
    {
        var mediador = new MediadorDeInforme(InformeDePrueba());
        var registro = new RegistroCapturador();

        var resultado = await BitacoraIngresosEndpoints.ExportarResumenPdfAsync(
            mediador, registro, new TextosQueDevuelvenLaClave(), CancellationToken.None, desde: desde, hasta: hasta);

        resultado.Should().BeOfType<BadRequest>();
        mediador.Consulta.Should().BeNull();
        registro.Filas.Should().BeNull();
    }

    private sealed class MediadorDeInforme(InformePermanenciaDto informe) : IMediator
    {
        public ObtenerInformePermanenciaQuery? Consulta { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Consulta = (ObtenerInformePermanenciaQuery)(object)request;
            return Task.FromResult((TResponse)(object)informe);
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────

    /// <summary>Hace de handler: un universo de <paramref name="total"/> ingresos (o los dados), servido entero si se pide sin paginar.</summary>
    private sealed class MediadorFalso(int total, IReadOnlyList<IngresoBitacoraDto>? ingresos = null) : IMediator
    {
        private readonly IReadOnlyList<IngresoBitacoraDto> _universo = ingresos ?? Enumerable.Range(0, total)
            .Select(i => new IngresoBitacoraDto
            {
                EntradaId = Guid.NewGuid(),
                EntradaUtc = new DateTime(2026, 11, 10, 7, 0, 0, DateTimeKind.Utc).AddMinutes(-i),
                Trabajador = $"Trabajador {i}",
            })
            .ToList();

        public List<ObtenerBitacoraIngresosQuery> Consultas { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var consulta = (ObtenerBitacoraIngresosQuery)(object)request;
            Consultas.Add(consulta);
            var pagina = consulta.MaximoSinPaginar is not null ? _universo : _universo.Skip((consulta.Pagina - 1) * consulta.TamanoPagina).Take(consulta.TamanoPagina).ToList();
            return Task.FromResult((TResponse)(object)new BitacoraIngresosDto(
                new ResultadoPaginado<IngresoBitacoraDto>(pagina, _universo.Count, consulta.Pagina, consulta.TamanoPagina), 0));
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }

    private sealed class RegistroCapturador : IRegistroExportacionService
    {
        public IReadOnlyDictionary<string, string>? Criterios { get; private set; }
        public int? Filas { get; private set; }

        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default)
        {
            Criterios = criterios;
            Filas = filas;
            return Task.CompletedTask;
        }
    }

    // Como TextosQueDevuelvenLaClave, pero deja ver los argumentos: «clave|argumento».
    private sealed class TextosConArgumentos : IStringLocalizer<TextosBitacoraIngresos>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, $"{name}|{string.Join("|", arguments)}");
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    /// <summary>Devuelve la clave: fija qué texto de <see cref="TextosBitacoraIngresos"/> elige el endpoint.</summary>
    private sealed class TextosQueDevuelvenLaClave : IStringLocalizer<TextosBitacoraIngresos>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
