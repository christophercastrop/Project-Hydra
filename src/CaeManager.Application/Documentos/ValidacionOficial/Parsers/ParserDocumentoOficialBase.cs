using System.Globalization;
using System.Text.RegularExpressions;
using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos.ValidacionOficial.Parsers;

/// <summary>
/// Base de los parsers de documento oficial: cada perfil define su tabla de
/// anclas (campo → regex con grupo <c>valor</c> → obligatorio) y esta base
/// aplica la mecánica común. Diseñado para calibrarse con PDFs reales en
/// sesión (plan, PR-6): ajustar un parser es editar los literales de su
/// tabla, sin tocar flujo ni tests de orquestación. Las anclas actuales
/// salen de la redacción pública conocida de cada documento — hasta la
/// calibración, un desajuste cae a "campos faltantes" ⇒ revisión humana,
/// nunca a un falso auto-validado.
/// </summary>
public abstract class ParserDocumentoOficialBase : IParserDocumentoOficial
{
    public abstract PerfilDocumentoOficial Perfil { get; }

    /// <summary>Calibrado con muestras reales por defecto; los perfiles pendientes de calibración lo sobrescriben a <c>false</c>.</summary>
    public virtual bool Calibrado => true;

    /// <summary>Regex con un grupo nombrado <c>valor</c>; si el campo es obligatorio y no matchea, el documento cae a revisión.</summary>
    protected sealed record CampoAncla(Regex Patron, bool Obligatorio);

    /// <summary>
    /// Identificación fiscal de la Empresa, común a todos los perfiles.
    /// Calibrado con muestras reales y las aclaraciones del usuario: la TGSS
    /// lo presenta como "Código de Empresario" con un prefijo numérico
    /// pegado ("90" en ITA/RLC/RNT, "0" en el certificado de corriente) — el
    /// prefijo se admite y NO se captura (el grupo «valor» es solo el
    /// identificador). Dos ramas:
    /// <list type="bullet">
    /// <item>Con etiqueta (CIF/NIF/Código de Empresario): admite CIF de
    /// entidad, DNI o NIE — un autónomo puede recibir estos documentos
    /// identificado por su DNI o, si es extranjero residente, por su NIE
    /// (mismo criterio de <see cref="Domain.Common.ValidadorIdentificacion.EsIdentificacionFiscalValida"/>
    /// que ya rige el alta de la Empresa).</item>
    /// <item>Por forma, sin etiqueta (para los documentos tabulares donde la
    /// etiqueta va lejos del valor): admite <b>solo</b> CIF de entidad, nunca
    /// DNI ni NIE. Es a propósito, no una laguna: RNT y RLC son listados de
    /// trabajadores, y sin una etiqueta cerca que ancle el valor a "esto es
    /// la empresa", un DNI o un NIE sueltos en el texto extraído tienen más
    /// probabilidad de ser el documento de un trabajador de la lista que el
    /// de la propia empresa — el shape de CIF de entidad (letra de
    /// organización inicial) es más discriminante. Sigue siendo una
    /// <b>hipótesis prudente</b>, no una propiedad demostrada con una
    /// muestra real de un autónomo en un documento tabular: si aparece una,
    /// hay que recalibrar esta rama con ella, no extrapolar desde aquí.</item>
    /// </list>
    /// Los lookarounds evitan capturar dentro de un token mayor (huella,
    /// CCC, u otro carácter alfanumérico pegado al identificador).
    /// <para>
    /// Solo valida el <b>shape</b>, nunca el dígito de control (ni aquí ni
    /// para CIF ni para DNI — no es una laguna nueva del NIE). No hace
    /// falta: <see cref="ValidacionOficial.ValidacionDocumentoOficialService"/>
    /// coteja el valor extraído por IGUALDAD exacta contra el <c>Cif</c> ya
    /// guardado en la Empresa, que sí pasó por <c>Empresa.EstablecerCif</c>
    /// y su checksum SÍ es válido — un identificador mal transcrito en el
    /// documento nunca coincide letra a letra con el bueno, así que nunca se
    /// auto-valida a ciegas: cae a discrepancia igual que cualquier CIF que
    /// no coincide con el propietario.
    /// </para>
    /// </summary>
    protected static readonly Regex RegexCifComun = new(
        @"(?:(?:C\.?I\.?F\.?|N\.?I\.?F\.?|C.digo\s+de\s+Empresario)\s*[:\.]?\s*\d{0,4}[\-\.\s]?(?<valor>(?:[A-HJNP-SUVW]\d{7}[0-9A-J]|\d{8}[A-Z]|[XYZ]\d{7}[A-Z]))(?![A-Z0-9]))" +
        @"|(?:(?<![A-Z0-9])\d{0,4}(?<valor>[A-HJNP-SUVW]\d{7}[0-9A-J])(?![A-Z0-9]))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Periodo de liquidación por FORMA del valor (MM/yyyy), no por etiqueta:
    /// calibrado con RNT/RLC reales — son documentos tabulares donde las
    /// etiquetas van agrupadas y los valores en otra zona del texto extraído,
    /// así que la adyacencia etiqueta→valor no existe. Los lookarounds evitan
    /// pescar el "07/2026" de dentro de una fecha dd/MM/yyyy.
    /// </summary>
    protected static readonly Regex RegexPeriodoPorForma = new(
        @"(?<![\d/])(?<valor>(?:0?[1-9]|1[0-2])/20\d{2})(?![\d/])",
        RegexOptions.Compiled);

    protected virtual CampoAncla? AnclaCodigoVerificacion => null;
    protected virtual CampoAncla? AnclaCif => null;
    protected virtual CampoAncla? AnclaRazonSocial => null;
    protected virtual CampoAncla? AnclaFechaEmision => null;
    protected virtual CampoAncla? AnclaPeriodo => null;

    /// <summary>
    /// RNT/RLC (confirmado por el usuario): el documento no imprime una
    /// fecha de emisión propia — la fecha de emisión es siempre el día 1 del
    /// mes que indica el "Periodo de liquidación" (el periodo 06/2026 emite
    /// el 01/06/2026). La vigencia la calcula <c>CalculadoraEstadoDocumento</c>
    /// a partir de <c>TipoDocumento.VigenciaMeses</c> (3 meses para RLC/RNT en
    /// el seed — periodo 06/2026 vigente hasta ~31/08/2026), genérico y sin
    /// tocar aquí. Se deriva solo si no hay una fecha extraída por ancla.
    /// </summary>
    protected virtual bool FechaEmisionEsPrimerDiaDelPeriodo => false;

    /// <summary>
    /// El RLC/TC1 combinado con recibo de pago puede traer varias
    /// liquidaciones en un único archivo (confirmado por el usuario). Sin
    /// una muestra real para calibrar cómo se repiten los bloques, no se
    /// intenta emparejar RLC↔recibo — solo se detecta la ambigüedad (más de
    /// un periodo distinto en el texto) para mandar a revisión en vez de
    /// auto-validar a ciegas contra el primer periodo que matchee.
    /// </summary>
    protected virtual bool AdvertirSiMultiplesPeriodos => false;

    /// <summary>Solo certificados de estar al corriente: regex del literal positivo y regex del negativo explícito.</summary>
    protected virtual Regex? PatronResultadoPositivo => null;
    protected virtual Regex? PatronResultadoNegativo => null;

    public DatosDocumentoOficialExtraidos Extraer(string textoNormalizado)
    {
        var faltantes = new List<string>();

        var anclaCodigo = AnclaCodigoVerificacion;
        var codigo = ExtraerCampo(textoNormalizado, anclaCodigo, "código de verificación", faltantes);
        // Los guiones delimitan palabras dentro del código etiquetado. Sus segmentos
        // pueden parecer tanto identificadores fiscales como declaraciones de resultado.
        var textoSinCodigo = anclaCodigo?.Patron.Replace(textoNormalizado, "#") ?? textoNormalizado;
        var cif = ExtraerCifUnico(textoSinCodigo, AnclaCif, faltantes);
        var razonSocial = ExtraerCampo(textoNormalizado, AnclaRazonSocial, "razón social", faltantes);
        var fechaTexto = ExtraerCampo(textoNormalizado, AnclaFechaEmision, "fecha de emisión", faltantes);
        var periodoTexto = ExtraerCampo(textoNormalizado, AnclaPeriodo, "periodo de liquidación", faltantes);

        var fecha = NormalizarFecha(fechaTexto);
        if (fechaTexto is not null && fecha is null && AnclaFechaEmision!.Obligatorio)
            faltantes.Add("fecha de emisión (formato no reconocido)");

        var periodoNormalizado = NormalizarPeriodo(periodoTexto);
        // Mismo criterio que la fecha de emisión (arriba): un valor que la
        // ancla capturó pero que no se pudo normalizar es un campo obligatorio
        // sin reconocer, no un periodo ausente — debe bloquear la
        // auto-validación igual que si no se hubiera encontrado nada.
        if (periodoTexto is not null && periodoNormalizado is null && AnclaPeriodo!.Obligatorio)
            faltantes.Add("periodo de liquidación (formato no reconocido)");
        // En el RNT dos periodos distintos impiden deducir la fecha. No prueban por sí solos
        // que se hayan combinado liquidaciones como en el RLC con justificante bancario.
        if (Perfil == PerfilDocumentoOficial.Rnt && HayPeriodosDistintos(textoNormalizado))
        {
            periodoNormalizado = null;
            faltantes.Add("periodo de liquidación ambiguo en el RNT");
        }

        if (fecha is null && FechaEmisionEsPrimerDiaDelPeriodo && periodoNormalizado is not null)
        {
            var partes = periodoNormalizado.Split('-');
            fecha = new DateOnly(int.Parse(partes[0]), int.Parse(partes[1]), 1);
        }

        // Distintos valores de periodo en el documento (no solo repeticiones
        // del mismo, típicas de cabeceras por página) delatan varias
        // liquidaciones bundladas en un único archivo.
        var multiplesLiquidaciones = AdvertirSiMultiplesPeriodos && HayPeriodosDistintos(textoNormalizado);
        if (multiplesLiquidaciones)
            faltantes.Add("el archivo contiene varias liquidaciones (periodos distintos) — sube un documento por periodo");

        bool? positivo = null;
        if (PatronResultadoPositivo is not null)
        {
            // El negativo se comprueba primero: la redacción negativa contiene
            // a veces la positiva como subcadena ("NO se encuentra al corriente...").
            positivo = PatronResultadoNegativo?.IsMatch(textoSinCodigo) == true
                ? false
                : PatronResultadoPositivo.IsMatch(textoSinCodigo)
                    ? true
                    : null;
            if (positivo is null)
                faltantes.Add("declaración de resultado (ni positivo ni negativo reconocibles)");
        }

        return new DatosDocumentoOficialExtraidos(
            NormalizarCodigo(codigo), cif, razonSocial, fecha, periodoNormalizado,
            positivo, faltantes, multiplesLiquidaciones);
    }

    private static bool HayPeriodosDistintos(string texto) =>
        RegexPeriodoPorForma.Matches(texto)
            .Select(m => NormalizarPeriodo(m.Groups["valor"].Value))
            .Distinct().Skip(1).Any();

    private static string? ExtraerCifUnico(string texto, CampoAncla? ancla, List<string> faltantes)
    {
        if (ancla is null) return null;
        var identificadores = ancla.Patron.Matches(texto)
            .Select(m => NormalizarCif(m.Groups["valor"].Value))
            .Where(c => c is not null).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (identificadores.Length == 1) return identificadores[0];
        if (identificadores.Length > 1)
            faltantes.Add(MotivosRevisionIa.IdentidadFiscalAmbiguaEnLista);
        else if (ancla.Obligatorio)
            faltantes.Add("CIF");
        return null;
    }

    private static string? ExtraerCampo(string texto, CampoAncla? ancla, string nombre, List<string> faltantes)
    {
        if (ancla is null) return null;
        var match = ancla.Patron.Match(texto);
        if (match.Success) return match.Groups["valor"].Value.Trim();
        if (ancla.Obligatorio) faltantes.Add(nombre);
        return null;
    }

    /// <summary>Colapsa espacios y saltos: mitiga la fidelidad no garantizada del extractor de texto de PDFsharp y hace las anclas insensibles a la maquetación.</summary>
    public static string NormalizarTexto(IEnumerable<string> paginas) =>
        Regex.Replace(string.Join(" ", paginas), @"\s+", " ").Trim();

    private static string? NormalizarCodigo(string? codigo) =>
        string.IsNullOrWhiteSpace(codigo) ? null : Regex.Replace(codigo, @"\s", "").ToUpperInvariant();

    public static string? NormalizarCif(string? cif) =>
        string.IsNullOrWhiteSpace(cif) ? null : Regex.Replace(cif, @"[\s\.\-]", "").ToUpperInvariant();

    private static readonly string[] MesesEs =
    [
        "enero", "febrero", "marzo", "abril", "mayo", "junio",
        "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre",
    ];

    /// <summary>Acepta "04/08/2026", "04-08-2026", "04 08 2026" (formato confirmado del ITA) y "a 4 de agosto de 2026".</summary>
    public static DateOnly? NormalizarFecha(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;

        if (DateOnly.TryParseExact(texto.Trim(), ["dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "dd MM yyyy", "d M yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var fecha))
            return fecha;

        var literal = Regex.Match(texto, @"(?<!\d)(?<dia>\d{1,2})\s+de\s+(?<mes>\p{L}+)\s+de\s+(?<anio>\d{4})(?!\d)",
            RegexOptions.IgnoreCase);
        if (!literal.Success) return null;

        var mes = Array.FindIndex(MesesEs, m => m.Equals(literal.Groups["mes"].Value, StringComparison.OrdinalIgnoreCase)) + 1;
        if (mes == 0) return null;

        // Auditoría de seguridad del módulo (2026-08-30): una fecha imposible
        // (31 de febrero) se rechaza — no se corrige al último día del mes.
        // Corregirla en silencio inventaría una fecha de emisión que el
        // documento no dice, y ese valor puede acabar cotejándose contra la
        // fecha que el usuario introdujo como si fuera un hecho fiable.
        return int.TryParse(literal.Groups["dia"].Value, out var dia) && int.TryParse(literal.Groups["anio"].Value, out var anio)
            && anio is >= 1 and <= 9999 && dia is >= 1 and <= 31 && dia <= DateTime.DaysInMonth(anio, mes)
            ? new DateOnly(anio, mes, dia)
            : null;
    }

    /// <summary>"07/2026" o "2026-07" → "2026-07" (el formato de VerificacionDocumentoOficial.PeriodoDetectado).</summary>
    public static string? NormalizarPeriodo(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;

        var periodo = Regex.Match(texto,
            @"^(?:(?<mes>[0-9]{1,2})\s*/\s*(?<anio>[0-9]{4})|(?<anio>[0-9]{4})-(?<mes>[0-9]{1,2}))$");
        if (!periodo.Success || periodo.Groups["anio"].Value == "0000"
            || !int.TryParse(periodo.Groups["mes"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mes)
            || mes is < 1 or > 12)
            return null;

        return FormattableString.Invariant($"{periodo.Groups["anio"].Value}-{mes:00}");
    }
}
