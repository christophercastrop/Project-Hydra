using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Documentos.AgenteExtension;

/// <summary>El veredicto sobre una propuesta: una acción o el motivo por el que se rechaza.</summary>
public sealed record EvaluacionAgente(AccionAgente? Accion, string? Rechazo, ConfirmacionPendienteAgente? Pendiente = null);

/// <summary>
/// Las reglas del agente que no dependen del modelo. Clase pura: recibe la lectura de la página, los datos vigentes de la
/// tarea y la propuesta del decisor, y dice qué acción se ejecuta. El modelo propone; aquí se decide.
///
/// <para>
/// También prepara lo que ve el modelo: los valores de los campos se sustituyen por «vacío», «relleno correcto» o
/// «relleno distinto», los documentos de identidad se tapan y el texto de la página va delimitado como dato no fiable.
/// </para>
/// </summary>
public static partial class ReglasAgenteExtension
{
    public const int TopePasos = 40;
    public const int MaximoRechazosSeguidos = 2;

    public const int LongitudMaximaTexto = 6000;
    public const int LongitudMaximaFormulario = 1500;
    public const int MaximoElementos = 150;

    private const int LongitudMaximaUrl = 2000;
    private const int LongitudMaximaCampo = 1000;
    private const int MaximoOpciones = 60;

    public const string MarcaInicio = "<pagina_no_fiable>";
    public const string MarcaFin = "</pagina_no_fiable>";

    private const string DniDelTrabajador = "[DNI del Trabajador]";
    private const string DocumentoTapado = "[documento tapado]";
    private const string SaludTapada = "[dato de salud]";

    private static readonly string[] TiposElemento = ["texto", "fecha", "lista", "casilla", "archivo", "boton", "enlace"];

    [GeneratedRegex(
        @"(?<![A-Z0-9])(?:[XYZ][ .\-]?(?:[0-9]{7}|[0-9][. ][0-9]{3}[. ][0-9]{3})|[0-9]{8}|[0-9]{2}[. ][0-9]{3}[. ][0-9]{3})[ .\-]?[A-Z](?![A-Z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocumentoIdentidad();

    [GeneratedRegex(@"(?<![A-Z0-9])[0-9]{8}(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OchoCifras();

    // Los nombres con los que un portal pide el reconocimiento médico: el modelo no necesita saber cómo está ese requisito.
    [GeneratedRegex(
        @"\b(?:(?:reconocimientos?|certificados?|informes?|ex[aá]men(?:es)?|revisi[oó]n(?:es)?)(?: de aptitud)? m[eé]dic[oa]s?(?: de aptitud| laboral(?:es)?)?|(?:no )?apt(?:o|a|itud) m[eé]dic[oa]|certificados? de aptitud|vigilancia de la salud)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocumentoDeSalud();

    // Sobre texto sin tildes, en minúsculas y con las palabras separadas por un espacio.
    [GeneratedRegex(
        @"\b(?:bajas?|desasign\w*|desvincul\w*|elimin\w*|borr(?:ar|a|e|ado)|quit(?:ar|a|e)|anul\w*|sustitu\w*|reemplaz\w*|retir(?:ar|a|e|ada)|suprim\w*|revoc\w*|desactiv\w*|delete|remove|replace|unassign\w*|cancel\w* (?:la |el )?(?:asignacion|alta|acreditacion|relacion|validacion))\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex OperacionProhibida();

    /// <summary>Si la lectura cumple los límites del contrato. Una lectura inválida no se interpreta: responde 400.</summary>
    public static bool EsLecturaValida(LecturaAgente? lectura)
    {
        if (lectura is null || Origen(lectura.Url) is null || lectura.Url.Length > LongitudMaximaUrl
            || Largo(lectura.Titulo) > LongitudMaximaCampo || Largo(lectura.Texto) > LongitudMaximaTexto)
            return false;

        var formularios = lectura.Formularios ?? [];
        var elementos = lectura.Elementos ?? [];
        if (elementos.Count > MaximoElementos || formularios.Count > MaximoElementos)
            return false;

        return formularios.All(f => f is not null && EsRef(f.Ref) && Largo(f.Texto) <= LongitudMaximaFormulario && Largo(f.Huella) <= LongitudMaximaCampo)
            && elementos.All(e => e is not null && EsRef(e.Ref) && TiposElemento.Contains(e.Tipo)
                && Largo(e.Etiqueta) <= LongitudMaximaCampo && Largo(e.Valor) <= LongitudMaximaFormulario
                && (e.Opciones ?? []).All(o => o is not null && EsRef(o.Ref) && Largo(o.Texto) <= LongitudMaximaCampo))
            && formularios.Select(f => f.Ref).Distinct(StringComparer.Ordinal).Count() == formularios.Count
            && elementos.Select(e => e.Ref).Distinct(StringComparer.Ordinal).Count() == elementos.Count;
    }

    /// <summary>Convierte la propuesta del decisor en una acción permitida, o la rechaza.</summary>
    public static EvaluacionAgente Evaluar(LecturaAgente lectura, PropuestaDecisorAgente propuesta, DatosTareaAgente datos)
    {
        switch (propuesta.Tipo)
        {
            case TiposAccionAgente.Leer:
                return Accion(new AccionAgente(TiposAccionAgente.Leer));
            case TiposAccionAgente.Terminar:
            case TiposAccionAgente.PedirAyuda:
                return Accion(new AccionAgente(propuesta.Tipo, Motivo: Motivo(propuesta.Motivo)));
            case TiposAccionAgente.IrA:
                return IrA(lectura, propuesta.Url);
        }

        if (!TiposAccionAgente.Todos.Contains(propuesta.Tipo))
            return Rechazo("la acción no está en el catálogo");

        // Regla 4: solo se actúa sobre lo que está en la última lectura.
        var elemento = (lectura.Elementos ?? []).FirstOrDefault(e => string.Equals(e.Ref, propuesta.Ref, StringComparison.Ordinal));
        if (elemento is null)
            return Rechazo("la referencia no está en la última lectura");
        if (elemento.Deshabilitado)
            return Rechazo("el elemento está deshabilitado");

        // Regla 8: ni bajas, ni desasignaciones, ni sustituciones, venga de donde venga la propuesta.
        if (IndicaOperacionProhibida(elemento.Etiqueta))
            return Rechazo("la operación no está permitida");

        return propuesta.Tipo switch
        {
            TiposAccionAgente.Rellenar => Rellenar(elemento, propuesta.Dato, datos),
            TiposAccionAgente.Elegir => Elegir(elemento, propuesta.OpcionRef),
            TiposAccionAgente.Adjuntar => Adjuntar(elemento, propuesta.Documento, datos),
            _ => Pulsar(lectura, elemento, propuesta, datos),
        };
    }

    /// <summary>
    /// Regla 2: en lo que se va a enviar está el documento de identidad del Trabajador de la tarea y ningún otro. Se comprueba
    /// antes de pedir la confirmación y otra vez al aceptarla, contra el dato que TALVEG tenga en ese momento.
    /// </summary>
    public static bool SoloContieneAlTrabajador(IReadOnlyList<string> documentosIdentidad, string? dniTrabajador) =>
        NormalizarDocumento(dniTrabajador) is { Length: > 0 } propio
        && documentosIdentidad.Count > 0
        && documentosIdentidad.All(d => string.Equals(d, propio, StringComparison.Ordinal));

    /// <summary>Regla 8, sobre una etiqueta, un texto o la ruta de una dirección.</summary>
    public static bool IndicaOperacionProhibida(string? texto) =>
        OperacionProhibida().IsMatch(string.Join(' ', Regex.Split(
            SinTildesEnMinusculas(texto), "[^a-z0-9]+").Where(p => p.Length > 0)));

    /// <summary>Los DNI y NIE del texto, sin separadores y en mayúsculas.</summary>
    public static IReadOnlyList<string> DocumentosDeIdentidad(string? texto) =>
        DocumentoIdentidad().Matches(Limpiar(texto)).Select(m => NormalizarDocumento(m.Value)!).Distinct().ToList();

    /// <summary>
    /// Regla 6: la página para el modelo, dentro de sus marcas. El contenido no puede cerrarlas, porque se le quitan los
    /// ángulos, y no lleva valores de campos ni parámetros de la dirección.
    /// </summary>
    public static string DescribirPagina(LecturaAgente lectura, ResultadoAnteriorAgente? anterior, DatosTareaAgente datos)
    {
        string Seguro(string? texto, int tope) => TextoParaModelo(texto, datos.Dni, tope);

        var pagina = new StringBuilder().AppendLine(MarcaInicio);
        var uri = new Uri(lectura.Url);
        pagina.AppendLine($"Dirección: {uri.GetLeftPart(UriPartial.Authority)}{Seguro(Uri.UnescapeDataString(uri.AbsolutePath), 300)}");
        pagina.AppendLine($"Título: {Seguro(lectura.Titulo, 200)}");
        if (anterior is not null)
            pagina.AppendLine($"Resultado de la acción anterior: {(anterior.Ok ? "hecha" : "fallida")}. {Seguro(anterior.Detalle, 300)}");
        pagina.AppendLine($"Texto: {Seguro(lectura.Texto, LongitudMaximaTexto)}").AppendLine("Elementos:");

        foreach (var elemento in lectura.Elementos ?? [])
        {
            pagina.Append($"- {Seguro(elemento.Ref, 40)} | {elemento.Tipo} | {Seguro(elemento.Etiqueta, 200)}");
            if (elemento.Formulario is not null)
                pagina.Append($" | formulario {Seguro(elemento.Formulario, 40)}");
            if (elemento.Tipo is not ("boton" or "enlace"))
                pagina.Append($" | {ClasificarValor(elemento, datos)}");
            if (elemento.Deshabilitado)
                pagina.Append(" | deshabilitado");
            if (IndicaOperacionProhibida(elemento.Etiqueta))
                pagina.Append(" | no permitido");
            if (elemento.Opciones is { Count: > 0 } opciones)
                pagina.Append(" | opciones: ").Append(string.Join("; ",
                    opciones.Take(MaximoOpciones).Select(o => $"{Seguro(o.Ref, 40)}={Seguro(o.Texto, 100)}")));
            pagina.AppendLine();
        }

        return pagina.Append(MarcaFin).ToString();
    }

    /// <summary>El objetivo de la tarea, con los nombres de los datos disponibles y sin sus valores.</summary>
    public static string DescribirObjetivo(DatosTareaAgente datos)
    {
        var documentos = string.Join("; ", datos.Documentos.Select(d =>
            $"{d.Alias}: {TextoParaModelo(d.Nombre, datos.Dni, 200)}{(d.Adjuntado ? " (ya adjuntado)" : string.Empty)}"));

        return $"""
            Deja al Trabajador dado de alta en la plataforma y asignado al Centro «{TextoParaModelo(datos.Centro, datos.Dni, 200)}», y sube sus documentos pendientes.
            Documentos: {documentos}
            Datos que puedes rellenar, por su nombre: {string.Join(", ", datos.Valores.Keys)}
            """;
    }

    /// <summary>«vacío», «relleno correcto» o «relleno distinto»: lo único que el modelo sabe del contenido de un campo.</summary>
    public static string ClasificarValor(ElementoLeido elemento, DatosTareaAgente datos)
    {
        var valor = Comparable(ValorVisible(elemento));
        if (valor.Length == 0)
            return "vacío";

        return datos.Valores.Values.Any(v => Comparable(v) == valor) ? "relleno correcto" : "relleno distinto";
    }

    /// <summary>Si dos direcciones comparten esquema, host y puerto.</summary>
    public static bool MismoOrigen(string? url, string? otra) =>
        Origen(url) is { } origen && string.Equals(origen, Origen(otra), StringComparison.OrdinalIgnoreCase);

    private static EvaluacionAgente IrA(LecturaAgente lectura, string? url)
    {
        if (url is not { Length: <= LongitudMaximaUrl } || !MismoOrigen(url, lectura.Url))
            return Rechazo("la dirección no es del mismo origen que la página");

        var destino = new Uri(url);
        return IndicaOperacionProhibida(Uri.UnescapeDataString(destino.PathAndQuery))
            ? Rechazo("la operación no está permitida")
            : Accion(new AccionAgente(TiposAccionAgente.IrA, Url: destino.AbsoluteUri));
    }

    private static EvaluacionAgente Rellenar(ElementoLeido elemento, string? dato, DatosTareaAgente datos)
    {
        if (elemento.Tipo != "texto")
            return Rechazo("el elemento no es un campo de texto");

        // El modelo elige el nombre; el valor lo pone TALVEG.
        return dato is not null && datos.Valores.TryGetValue(dato, out var valor)
            ? Accion(new AccionAgente(TiposAccionAgente.Rellenar, elemento.Ref, Valor: valor))
            : Rechazo("el dato no está disponible");
    }

    private static EvaluacionAgente Elegir(ElementoLeido elemento, string? opcionRef)
    {
        var opcion = elemento.Tipo == "lista"
            ? (elemento.Opciones ?? []).FirstOrDefault(o => string.Equals(o.Ref, opcionRef, StringComparison.Ordinal))
            : null;
        if (opcion is null)
            return Rechazo("la opción no está en la última lectura");

        return IndicaOperacionProhibida(opcion.Texto)
            ? Rechazo("la operación no está permitida")
            : Accion(new AccionAgente(TiposAccionAgente.Elegir, elemento.Ref, opcion.Ref));
    }

    private static EvaluacionAgente Adjuntar(ElementoLeido elemento, string? alias, DatosTareaAgente datos)
    {
        if (elemento.Tipo != "archivo")
            return Rechazo("el elemento no admite archivos");

        var documento = datos.Documentos.FirstOrDefault(d => string.Equals(d.Alias, alias, StringComparison.Ordinal));
        return documento is null
            ? Rechazo("el documento no es de esta tarea")
            : Accion(new AccionAgente(TiposAccionAgente.Adjuntar, elemento.Ref, AcreditacionId: documento.AcreditacionId));
    }

    private static EvaluacionAgente Pulsar(
        LecturaAgente lectura, ElementoLeido elemento, PropuestaDecisorAgente propuesta, DatosTareaAgente datos)
    {
        if (elemento.Tipo is not ("boton" or "enlace" or "casilla"))
            return Rechazo("el elemento no se puede pulsar");
        if (elemento.Tipo != "casilla" && Limpiar(elemento.Etiqueta).Trim().Length == 0)
            return Rechazo("no se sabe qué hace el elemento");

        var formulario = (lectura.Formularios ?? []).FirstOrDefault(f => string.Equals(f.Ref, elemento.Formulario, StringComparison.Ordinal));

        // Regla 1: lo decide el servidor. Un botón solo se libra si envía un formulario GET, aunque la lectura diga otra cosa.
        var exige = propuesta.Tipo == TiposAccionAgente.PedirConfirmacion
            || elemento.ExigeConfirmacion != false
            || (elemento.Tipo == "boton" && !string.Equals(formulario?.Metodo, "get", StringComparison.OrdinalIgnoreCase));
        if (!exige)
            return Accion(new AccionAgente(TiposAccionAgente.Pulsar, elemento.Ref));

        // Regla 2. Un formulario que llega al tope puede estar recortado: entonces no se sabe qué más lleva.
        if (formulario is null || string.IsNullOrWhiteSpace(formulario.Huella))
            return Ayuda("No he podido identificar el formulario que se enviaría. Revísalo y continúa tú.");
        if (Largo(formulario.Texto) >= LongitudMaximaFormulario || (lectura.Elementos?.Count ?? 0) >= MaximoElementos)
            return Ayuda("El formulario es demasiado largo para comprobarlo entero. Revísalo y continúa tú.");

        var delFormulario = lectura.Elementos!.Where(e => string.Equals(e.Formulario, formulario.Ref, StringComparison.Ordinal)).ToList();
        var documentos = DocumentosDeIdentidad(formulario.Texto)
            .Concat(delFormulario.SelectMany(e => DocumentosDeIdentidad(e.Etiqueta).Concat(DocumentosDeIdentidad(ValorVisible(e)))))
            .Distinct().ToList();
        if (!SoloContieneAlTrabajador(documentos, datos.Dni))
            return Ayuda("El DNI del formulario no coincide solo con el del Trabajador de la tarea. Revísalo antes de seguir.");

        var clase = Clase(elemento, delFormulario, propuesta.Clase);
        if (!CentroEsElDeLaTarea(clase, delFormulario, datos.Centro))
            return Ayuda($"El Centro del formulario no es «{datos.Centro}», el de la tarea. Revísalo antes de seguir.");

        var titulo = clase switch
        {
            ClasesConfirmacionAgente.Alta => $"Dar de alta a {datos.Trabajador} en {datos.Plataforma}",
            ClasesConfirmacionAgente.Asignacion => $"Asignar a {datos.Trabajador} al Centro «{datos.Centro}»",
            _ => $"Enviar la documentación de {datos.Trabajador} a {datos.Plataforma}",
        };
        // El detalle cita el botón tal cual está en la página: la persona decide sobre lo que se va a pulsar, no sobre un resumen.
        var pendiente = new ConfirmacionPendienteAgente(Guid.NewGuid(), elemento.Ref, formulario.Huella, clase, documentos);
        var detalle = $"Se pulsará «{Recortar(EnUnaLinea(elemento.Etiqueta), 200)}» en {new Uri(lectura.Url).Host}.";
        return new EvaluacionAgente(
            new AccionAgente(TiposAccionAgente.PedirConfirmacion, elemento.Ref, Huella: formulario.Huella,
                Confirmacion: new ConfirmacionAgente(pendiente.Id, clase, titulo, detalle)),
            null, pendiente);
    }

    // El Centro que se envía es el de la tarea, diga lo que diga la página o la propuesta. Una asignación tiene que llevarlo
    // elegido y a la vista; en los demás envíos, un campo de Centro puede ir vacío, pero no con otro valor.
    private static bool CentroEsElDeLaTarea(string clase, List<ElementoLeido> delFormulario, string? centro)
    {
        var elegidos = delFormulario
            .Where(e => e.Tipo is "lista" or "texto" && Regex.IsMatch(SinTildesEnMinusculas(e.Etiqueta), @"\bcentro\b"))
            .Select(e => Comparable(ValorVisible(e)))
            .Where(v => v.Length > 0)
            .ToList();

        return (elegidos.Count > 0 || clase != ClasesConfirmacionAgente.Asignacion)
            && elegidos.All(v => v == Comparable(centro));
    }

    // Lo que dice la página pesa más que la clase propuesta: el título es lo que lee quien confirma.
    private static string Clase(ElementoLeido boton, List<ElementoLeido> delFormulario, string? propuesta)
    {
        if (delFormulario.Any(e => e.Tipo == "archivo"))
            return ClasesConfirmacionAgente.Envio;

        var etiqueta = SinTildesEnMinusculas(boton.Etiqueta);
        if (etiqueta.Contains("asign", StringComparison.Ordinal))
            return ClasesConfirmacionAgente.Asignacion;
        if (Regex.IsMatch(etiqueta, @"\balta\b"))
            return ClasesConfirmacionAgente.Alta;

        return ClasesConfirmacionAgente.Todas.FirstOrDefault(c => c == propuesta) ?? ClasesConfirmacionAgente.Envio;
    }

    private static string TextoParaModelo(string? texto, string? dniTrabajador, int tope)
    {
        var propio = NormalizarDocumento(dniTrabajador);
        var tapado = DocumentoIdentidad().Replace(EnUnaLinea(texto),
            m => propio is not null && NormalizarDocumento(m.Value) == propio ? DniDelTrabajador : DocumentoTapado);
        tapado = OchoCifras().Replace(tapado, DocumentoTapado);
        tapado = DocumentoDeSalud().Replace(tapado, SaludTapada);

        return Recortar(tapado.Replace('<', '‹').Replace('>', '›'), tope);
    }

    // En una lista, el valor puede venir como la referencia de la opción elegida.
    private static string? ValorVisible(ElementoLeido elemento) =>
        elemento.Opciones?.FirstOrDefault(o => string.Equals(o.Ref, elemento.Valor, StringComparison.Ordinal))?.Texto ?? elemento.Valor;

    private static string Motivo(string? motivo) =>
        EnUnaLinea(motivo) is { Length: > 0 } texto ? Recortar(texto, 300) : "El agente no ha dado más detalle.";

    private static string? NormalizarDocumento(string? documento) =>
        string.IsNullOrWhiteSpace(documento)
            ? null
            : new string(Limpiar(documento).Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();

    // TextoDeBusqueda.Normalizar devuelve mayúsculas; los patrones de esta clase están en minúsculas.
    private static string SinTildesEnMinusculas(string? texto) =>
        TextoDeBusqueda.Normalizar(Limpiar(texto)).ToLowerInvariant();

    private static string Comparable(string? texto) =>
        new(TextoDeBusqueda.Normalizar(Limpiar(texto)).Where(char.IsLetterOrDigit).ToArray());

    private static string EnUnaLinea(string? texto) =>
        string.Join(' ', Limpiar(texto).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Sin invisibles y con las formas de anchura completa unificadas, para que no escondan un documento de identidad.
    private static string Limpiar(string? texto)
    {
        if (string.IsNullOrEmpty(texto))
            return string.Empty;

        // Un sustituto suelto no se puede normalizar: se cambia por el carácter de reemplazo.
        var valido = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(texto));
        return new string(valido.Normalize(NormalizationForm.FormKC)
            .Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray());
    }

    private static string Recortar(string texto, int tope) => texto.Length <= tope ? texto : texto[..tope];

    private static string? Origen(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https") && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;

    private static bool EsRef(string? referencia) => referencia is { Length: > 0 and <= 40 };

    private static int Largo(string? texto) => texto?.Length ?? 0;

    private static EvaluacionAgente Accion(AccionAgente accion) => new(accion, null);

    private static EvaluacionAgente Ayuda(string motivo) => Accion(new AccionAgente(TiposAccionAgente.PedirAyuda, Motivo: motivo));

    private static EvaluacionAgente Rechazo(string motivo) => new(null, motivo);
}