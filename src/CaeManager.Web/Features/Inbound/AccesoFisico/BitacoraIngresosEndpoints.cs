using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Web.Exportacion;
using CaeManager.Web.Features.Inbound.AccesoFisico.Recursos;
using ClosedXML.Excel;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.AccesoFisico;

/// <summary>
/// Descarga de la bitácora de ingresos (AF-08) en CSV o Excel, con los filtros de la pantalla, y del informe de permanencia en PDF
/// (AF-11b, <see cref="ExportarResumenPdfAsync"/>). Lee con la misma consulta que la
/// pantalla, <see cref="ObtenerBitacoraIngresosQuery"/>, página a página y sin el recuento de entradas sin salida, hasta el techo
/// de <see cref="PaginadorExportacion"/>; así el número de filas del fichero es el total que enseña la pantalla. Todas las páginas
/// llevan el mismo corte <see cref="ObtenerBitacoraIngresosQuery.RegistradoHastaUtc"/>, tomado al empezar: lo que la portería
/// registre durante la descarga queda acotado al corte. No es una instantánea estricta: una entrada sellada antes del corte y
/// confirmada después de leída una página desplaza el OFFSET, y el fichero puede repetir una fila en el salto de página sin incluir
/// la nueva. Los roles son los
/// de la página (<see cref="RolesDeListados"/>): el rol de control de acceso y el rol Cliente no descargan, y la consulta pide
/// además <c>LeerInbound</c> y la Asignación de Cartera. Columnas: las de la maqueta salvo «Portería», que la bitácora todavía no
/// guarda (los puntos de acceso son de AF-13a). El CSV escapa fórmulas como la liquidación del Operador CAE externo
/// (<see cref="TextoCsv"/>), con su propio separador y sin depender de Facturación. El rastro de exportación anota los filtros,
/// salvo el texto del filtro de Trabajador, que es un dato personal: de él solo queda que lo hubo.
/// </summary>
public static class BitacoraIngresosEndpoints
{
    public const string RutaCsv = "/inbound/bitacora/exportar.csv";
    public const string RutaExcel = "/inbound/bitacora/exportar.xlsx";

    public const string RutaResumenPdf = "/inbound/bitacora/resumen.pdf";

    public static IEndpointRouteBuilder MapBitacoraIngresosEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(RutaCsv, ExportarCsvAsync).SoloRolesDelListado();
        endpoints.MapGet(RutaExcel, ExportarExcelAsync).SoloRolesDelListado();
        endpoints.MapGet(RutaResumenPdf, ExportarResumenPdfAsync).SoloRolesDelListado();
        return endpoints;
    }

    /// <summary>
    /// Informe de permanencia en PDF (AF-11b): el resumen de la pantalla con sus filtros y su agrupación. Lee con
    /// <see cref="ObtenerInformePermanenciaQuery"/>, la misma consulta que la pantalla, así que la cifra del PDF es la de la tabla;
    /// la autorización es la de esa consulta (<c>LeerInbound</c> y Asignación de Cartera; sin ella el informe sale vacío) y los roles
    /// son los de la página. Sin las dos fechas no hay informe (400). El rastro de exportación anota los filtros.
    /// </summary>
    public static async Task<IResult> ExportarResumenPdfAsync(
        IMediator mediator, IRegistroExportacionService registroExportacion, IStringLocalizer<TextosBitacoraIngresos> textos,
        CancellationToken cancellationToken,
        string? centro = null, string? empresa = null, string? desde = null, string? hasta = null, string? agrupar = null)
    {
        if (ConsultaInforme(centro, empresa, desde, hasta) is not { } consulta || consulta.Desde > consulta.Hasta)
            return Results.BadRequest();

        var informe = await mediator.Send(consulta, cancellationToken);
        var agrupacion = BitacoraIngresosUi.LeerAgrupacion(agrupar);
        var pdf = ComponerPdf(consulta, informe, agrupacion, textos, GeneradorPdfResumenPermanencia.Generar);

        await registroExportacion.RegistrarAsync(
            nameof(RegistroAcceso), BitacoraIngresosUi.Resumenes(informe, agrupacion).Count,
            CriteriosExportacion.Desde(
                ("listado", "informe-permanencia"), ("formato", "pdf"), ("agrupar", agrupacion.ToString().ToLowerInvariant()),
                ("centro", consulta.CentroId?.ToString()), ("empresa", consulta.EmpresaContratistaId?.ToString()),
                ("desde", BitacoraIngresosUi.Dia(informe.Desde)), ("hasta", BitacoraIngresosUi.Dia(informe.Hasta))),
            cancellationToken);
        return Results.File(pdf, "application/pdf", "informe-permanencia.pdf");
    }

    /// <summary>
    /// La consulta del informe de unos filtros en texto: la usan la pantalla y el PDF. El informe necesita las dos fechas; sin ellas
    /// (o con un texto que no es una fecha) no hay consulta y devuelve nulo. El filtro de Trabajador no existe en el informe.
    /// </summary>
    public static ObtenerInformePermanenciaQuery? ConsultaInforme(string? centro, string? empresa, string? desde, string? hasta) =>
        BitacoraIngresosUi.LeerDia(desde) is { } d && BitacoraIngresosUi.LeerDia(hasta) is { } h
            ? new ObtenerInformePermanenciaQuery(
                d, h, Guid.TryParse(centro, out var centroId) ? centroId : null, Guid.TryParse(empresa, out var empresaId) ? empresaId : null)
            : null;

    /// <summary>
    /// Compone el PDF del resumen: título, subtítulo, cabeceras, una fila por grupo (con la media solo por Trabajador) y las notas, y
    /// se lo pasa a <paramref name="generar"/> (el generador real, o uno de prueba que captura lo que recibe: el texto de un PDF no se
    /// lee sin abrir el binario). Pública para poder probarla (sin <c>InternalsVisibleTo</c> en CaeManager.Web).
    /// </summary>
    public static byte[] ComponerPdf(
        ObtenerInformePermanenciaQuery consulta, InformePermanenciaDto informe, BitacoraIngresosUi.Agrupacion agrupacion,
        IStringLocalizer<TextosBitacoraIngresos> textos,
        Func<string, string, string[], double[], IReadOnlyList<string[]>, IReadOnlyList<string>, byte[]> generar)
    {
        var filas = BitacoraIngresosUi.Resumenes(informe, agrupacion).Select(r => FilaResumen(r, agrupacion, textos)).ToList();
        var columna = textos[BitacoraIngresosUi.ClaveColumna(agrupacion)].Value;
        var subtitulo = textos["PdfSubtitulo", BitacoraIngresosUi.DiaLegible(informe.Desde), BitacoraIngresosUi.DiaLegible(informe.Hasta),
            informe.DiasLaborables, columna].Value;
        return generar(
            textos["PdfTitulo"].Value, subtitulo,
            [columna, textos["ResColDias"].Value, textos["ResColFrecuencia"].Value, textos["ResColHoras"].Value, textos["ResColMedia"].Value, textos["SinSalida"].Value],
            [125, 100, 65, 70, 75, 80], filas, NotasPdf(consulta, informe, agrupacion, textos));
    }

    /// <summary>
    /// Las notas bajo la tabla del PDF: las definiciones de horas y de frecuencia, la de la media (solo cuando la agrupación no es por
    /// Trabajador, donde la columna es «—») y, si el informe está filtrado, qué Centro o qué Empresa contratista se filtró, por su
    /// nombre. El nombre sale del propio informe: con un filtro de Centro la agrupación por Centro tiene a lo sumo ese Centro, y con
    /// uno de Empresa contratista, a lo sumo esa Empresa. Si el filtro no deja ninguna fila no hay nombre que dar y va «—». Pública
    /// para poder probarla (sin <c>InternalsVisibleTo</c> en CaeManager.Web).
    /// </summary>
    public static IReadOnlyList<string> NotasPdf(
        ObtenerInformePermanenciaQuery consulta, InformePermanenciaDto informe, BitacoraIngresosUi.Agrupacion agrupacion,
        IStringLocalizer<TextosBitacoraIngresos> textos)
    {
        var notas = new List<string> { textos["PieHoras"].Value, textos["ResPieFrecuencia"].Value };
        if (agrupacion != BitacoraIngresosUi.Agrupacion.Trabajador)
            notas.Add(textos["ResPieMedia"].Value);
        if (consulta.CentroId is not null)
            notas.Add(textos["PdfFiltradoCentro", NombreFiltrado(informe.PorCentro, textos["CentroNoDisponible"].Value)].Value);
        if (consulta.EmpresaContratistaId is not null)
            notas.Add(textos["PdfFiltradoEmpresa", NombreFiltrado(informe.PorEmpresaContratista, textos["EmpresaNoDisponible"].Value)].Value);
        return notas;
    }

    private static string NombreFiltrado(IReadOnlyList<ResumenPermanenciaDto> grupos, string noDisponible) =>
        grupos.Count == 0 ? "—" : grupos[0].Nombre ?? noDisponible;

    /// <summary>Una fila del PDF: el valor de cada celda, en el orden de las cabeceras. Pública para probar las celdas sin abrir el binario.</summary>
    public static string[] FilaResumen(ResumenPermanenciaDto r, BitacoraIngresosUi.Agrupacion agrupacion, IStringLocalizer<TextosBitacoraIngresos> textos) =>
    [
        Recortar(r.Nombre ?? agrupacion switch
        {
            BitacoraIngresosUi.Agrupacion.Empresa => textos["EmpresaNoDisponible"].Value,
            BitacoraIngresosUi.Agrupacion.Centro => textos["CentroNoDisponible"].Value,
            _ => "—",
        }, 22),
        r.Dias.ToString(System.Globalization.CultureInfo.InvariantCulture), BitacoraIngresosUi.Frecuencia(r.Frecuencia),
        BitacoraIngresosUi.HorasTotales(r), BitacoraIngresosUi.MediaPorDia(r, agrupacion),
        r.IngresosSinSalida > 0 ? r.IngresosSinSalida.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—",
    ];

    // shortcut: el generador de tablas de PDF no recorta ni ajusta el texto de una celda; se corta el nombre a 22 caracteres, pensando en
    // la columna de 125 pt. Mejorar con un generador que parta líneas cuando haya más de un informe con nombres largos.
    // Si el corte cae entre las dos mitades de un par sustituto (un carácter fuera del plano básico), se corta un carácter antes.
    private static string Recortar(string texto, int maximo)
    {
        if (texto.Length <= maximo)
            return texto;
        var corte = char.IsHighSurrogate(texto[maximo - 2]) ? maximo - 2 : maximo - 1;
        return texto[..corte] + "…";
    }

    public static async Task<IResult> ExportarCsvAsync(
        IMediator mediator, IRegistroExportacionService registroExportacion, IStringLocalizer<TextosBitacoraIngresos> textos,
        TimeProvider reloj, CancellationToken cancellationToken,
        string? centro = null, string? empresa = null, string? trabajador = null, string? desde = null, string? hasta = null)
    {
        var consulta = Consulta(centro, empresa, trabajador, desde, hasta) with { RegistradoHastaUtc = reloj.GetUtcNow().UtcDateTime };
        var filas = await FilasAsync(mediator, consulta, textos, cancellationToken);

        var texto = new StringBuilder();
        foreach (var fila in filas.Prepend(Cabeceras(textos)))
            texto.Append(string.Join(SeparadorCsv, fila.Select(TextoCsv))).Append("\r\n");
        byte[] contenido = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(texto.ToString())];

        await registroExportacion.RegistrarAsync(nameof(RegistroAcceso), filas.Count, Criterios(consulta, "csv"), cancellationToken);
        return Results.File(contenido, TipoContenidoCsv, "bitacora-ingresos.csv");
    }

    public static async Task<IResult> ExportarExcelAsync(
        IMediator mediator, IRegistroExportacionService registroExportacion, IStringLocalizer<TextosBitacoraIngresos> textos,
        TimeProvider reloj, CancellationToken cancellationToken,
        string? centro = null, string? empresa = null, string? trabajador = null, string? desde = null, string? hasta = null)
    {
        var consulta = Consulta(centro, empresa, trabajador, desde, hasta) with { RegistradoHastaUtc = reloj.GetUtcNow().UtcDateTime };
        var filas = await FilasAsync(mediator, consulta, textos, cancellationToken);

        var (libro, escritas) = await LibroDeListado.EscribirAsync(
            textos["TituloPagina"].Value, Cabeceras(textos), Celdas(filas), cancellationToken);
        try
        {
            await registroExportacion.RegistrarAsync(nameof(RegistroAcceso), escritas, Criterios(consulta, "xlsx"), cancellationToken);
        }
        catch
        {
            await libro.DisposeAsync();
            throw;
        }

        return Results.File(libro, LibroDeListado.TipoContenido, "bitacora-ingresos.xlsx");
    }

    /// <summary>
    /// La consulta de unos filtros en texto: la usan la pantalla y las dos descargas, así que es el único punto que normaliza los
    /// filtros (el texto del Trabajador sale recortado, y en blanco no filtra). La página y el tamaño de página son los valores por
    /// omisión de la consulta: la pantalla pone los suyos y la descarga los del lote de <see cref="PaginadorExportacion"/>.
    /// </summary>
    public static ObtenerBitacoraIngresosQuery Consulta(string? centro, string? empresa, string? trabajador, string? desde, string? hasta) =>
        new(
            CentroId: Guid.TryParse(centro, out var centroId) ? centroId : null,
            EmpresaContratistaId: Guid.TryParse(empresa, out var empresaId) ? empresaId : null,
            Trabajador: string.IsNullOrWhiteSpace(trabajador) ? null : trabajador.Trim(),
            Desde: BitacoraIngresosUi.LeerDia(desde),
            Hasta: BitacoraIngresosUi.LeerDia(hasta),
            ConRecuentos: false);

    private static string[] Cabeceras(IStringLocalizer<TextosBitacoraIngresos> textos) =>
    [
        textos["ColFecha"].Value, textos["ExportColEntrada"].Value, textos["ExportColSalida"].Value, textos["ColHoras"].Value,
        textos["ColTrabajador"].Value, textos["ColEmpresa"].Value, textos["ColCentro"].Value,
    ];

    private static async Task<List<string[]>> FilasAsync(
        IMediator mediator, ObtenerBitacoraIngresosQuery consulta, IStringLocalizer<TextosBitacoraIngresos> textos,
        CancellationToken cancellationToken)
    {
        var sinSalida = textos["SinSalida"].Value;
        var empresaNoDisponible = textos["EmpresaNoDisponible"].Value;
        var centroNoDisponible = textos["CentroNoDisponible"].Value;
        var filas = new List<string[]>();
        await foreach (var ingreso in PaginadorExportacion.PaginarAsync(async (pagina, tamano) =>
                           (await mediator.Send(consulta with { Pagina = pagina, TamanoPagina = tamano }, cancellationToken)).Ingresos,
                           // El lote es el techo de página del handler: uno mayor se recortaría y el paginador pararía tras
                           // la primera página, con un fichero truncado sin error.
                           tamanoLote: ObtenerBitacoraIngresosQueryHandler.TamanoPaginaMaximo))
        {
            filas.Add(
            [
                BitacoraIngresosUi.Fecha(ingreso.EntradaUtc), BitacoraIngresosUi.Hora(ingreso.EntradaUtc),
                ingreso.SalidaUtc is { } salida ? BitacoraIngresosUi.Hora(salida) : sinSalida,
                BitacoraIngresosUi.Horas(ingreso) ?? string.Empty, ingreso.Trabajador,
                ingreso.EmpresaContratista ?? empresaNoDisponible, ingreso.Centro ?? centroNoDisponible,
            ]);
        }

        return filas;
    }

    private static async IAsyncEnumerable<IReadOnlyList<XLCellValue>> Celdas(List<string[]> filas)
    {
        await Task.CompletedTask;
        foreach (var fila in filas)
            yield return fila.Select(c => (XLCellValue)c).ToList();
    }

    // El texto del filtro de Trabajador es un nombre de persona: al rastro solo llega que lo hubo.
    private static IReadOnlyDictionary<string, string> Criterios(ObtenerBitacoraIngresosQuery consulta, string formato) =>
        CriteriosExportacion.Desde(
            ("listado", "bitacora-ingresos"),
            ("formato", formato),
            ("centro", consulta.CentroId?.ToString()),
            ("empresa", consulta.EmpresaContratistaId?.ToString()),
            ("trabajador", consulta.Trabajador is null ? null : "true"),
            ("desde", consulta.Desde is { } d ? BitacoraIngresosUi.Dia(d) : null),
            ("hasta", consulta.Hasta is { } h ? BitacoraIngresosUi.Dia(h) : null));

    public const char SeparadorCsv = ';';
    private const string TipoContenidoCsv = "text/csv; charset=utf-8";

    /// <summary>
    /// Una celda del CSV: la misma regla que el CSV de la liquidación del Operador CAE externo. Neutraliza fórmulas (CWE-1236)
    /// anteponiendo un apóstrofo si el texto empieza por <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, tabulador o retorno de carro, y
    /// entrecomilla si lleva separador, comillas o saltos de línea. Copia local para que Inbound no dependa del módulo de
    /// Facturación. Pública para poder probarla (sin <c>InternalsVisibleTo</c> en CaeManager.Web).
    /// </summary>
    public static string TextoCsv(string valor)
    {
        if (valor.Length > 0 && valor[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            valor = "'" + valor;
        return valor.IndexOfAny([SeparadorCsv, '"', '\r', '\n']) >= 0
            ? "\"" + valor.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : valor;
    }
}
