using System.Globalization;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Validacion.Recursos;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>Criterios de filtro de la cola. Un valor vacío (o <c>null</c>) no filtra.</summary>
public sealed record FiltrosCola(
    string Texto = "",
    string Requerimiento = "",
    EntidadValidable? Entidad = null,
    string Empresa = "",
    string Centro = "",
    ResultadoLectura? Lectura = null,
    TramoAntiguedad? Tramo = null,
    FiltroPersonaEnCentro? Persona = null)
{
    public bool Hay => !string.IsNullOrWhiteSpace(Texto) || Requerimiento != "" || Entidad is not null || Empresa != ""
        || Centro != "" || Lectura is not null || Tramo is not null || Persona is not null;
}

/// <summary>
/// Reglas de presentación de la cola y de la validación que las dos pantallas comparten: el orden, la antigüedad, el texto
/// de la lectura y qué filas entran en un lote. Sin estado ni acceso a datos, para probarlas sin renderizar.
/// </summary>
public static class LogicaValidacionInbound
{
    private static readonly CultureInfo Es = new("es-ES");

    /// <summary>El rol con el que llega casi toda Empresa de la cola: el que ya dice el rótulo de su columna y de su campo.</summary>
    public const string RolHabitualEmpresa = "Empresa contratista";

    /// <summary>El rol que se escribe bajo el nombre de la Empresa: ninguno si solo repetiría el rótulo.</summary>
    public static string? RolQueAporta(DocumentoPorValidar documento) =>
        documento.RolEmpresaContratista == RolHabitualEmpresa ? null : documento.RolEmpresaContratista;

    /// <summary>
    /// Orden de la cola (decisión de Chris, 2026-11-13): por requerimiento, para revisar seguidos todos los del mismo tipo;
    /// después por Empresa contratista y, dentro, lo que se subió antes.
    /// </summary>
    public static IReadOnlyList<DocumentoPorValidar> Ordenar(IEnumerable<DocumentoPorValidar> documentos) =>
        [.. documentos
            .OrderBy(d => d.Requerimiento, StringComparer.Create(Es, ignoreCase: true))
            .ThenBy(d => d.EmpresaContratista, StringComparer.Create(Es, ignoreCase: true))
            .ThenBy(d => d.SubidoUtc)
            .ThenBy(d => d.Id)];

    // Se filtra y agrupa antes del corte. El grupo que cruza la página conserva su recuento y su recorrido.
    public static ColaValidacion Paginar(ColaValidacion cola, ConsultaCola consulta, DateTimeOffset ahora)
    {
        cola = cola.LecturaAutorizada ?? cola;
        var filtros = consulta.Filtros ?? new();
        var sinTramo = cola.Documentos.Where(d => Pasa(d, filtros, ahora, conTramo: false)).ToList();
        var grupos = Agrupar(sinTramo.Where(d => filtros.Tramo is null || Tramo(d, ahora) == filtros.Tramo), consulta.Agrupacion);
        var filas = grupos.SelectMany(g => g.Documentos).ToList();
        var tamano = Math.Clamp(consulta.Tamano, 1, 100);
        var paginas = Math.Max(1, (int)Math.Ceiling(filas.Count / (double)tamano));
        var numero = Math.Clamp(consulta.Numero, 1, paginas);
        if (consulta.Localizar is { } id)
        {
            var indice = filas.FindIndex(d => d.Id == id);
            if (indice >= 0) numero = indice / tamano + 1;
        }

        static string[] Opciones(IEnumerable<string> valores) =>
            valores.Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

        return cola with
        {
            LecturaAutorizada = cola,
            Documentos = filas.Skip((numero - 1) * tamano).Take(tamano).ToList(),
            Numero = numero,
            TotalPaginas = paginas,
            Ids = filas.Select(d => d.Id).ToArray(),
            IdsSinFiltroDelSelector = consulta.DocumentoAbierto is not null && filtros.Hay
                ? Ordenar(cola.Documentos).Select(d => d.Id).ToArray() : null,
            Grupos = grupos.ToDictionary(g => g.Titulo, g => g.Documentos.Select(d => d.Id).ToArray()),
            RecuentosTramo = Enum.GetValues<TramoAntiguedad>().ToDictionary(t => t.ToString(), t => sinTramo.Count(d => Tramo(d, ahora) == t)),
            Requerimientos = Opciones(cola.Documentos.Select(d => d.Requerimiento)),
            Empresas = Opciones(cola.Documentos.Select(d => d.EmpresaContratista)),
            Centros = Opciones(cola.Documentos.SelectMany(d => d.Centros)),
            Ahora = ahora
        };
    }

    /// <summary>La hora de subida a TALVEG como la ve el Gestor CAE: hora peninsular, «15/11/2026 09:30».</summary>
    public static string TextoSubido(DateTime subidoUtc) =>
        DateTime.SpecifyKind(subidoUtc, DateTimeKind.Utc).EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm", Es);

    /// <summary>Con segundos, para distinguir dos decisiones seguidas sobre el mismo tipo de documento y el mismo Centro.</summary>
    public static string TextoDecidida(DateTime decididaUtc) =>
        DateTime.SpecifyKind(decididaUtc, DateTimeKind.Utc).EnHoraPeninsular().ToString("dd/MM/yyyy HH:mm:ss", Es);

    public static string TextoFecha(DateOnly? fecha) => fecha?.ToString("dd/MM/yyyy", Es) ?? "—";

    public static string Subtitulo(AgrupacionCola agrupacion, IStringLocalizer<TextosValidacionInbound> textos) => agrupacion switch
    {
        AgrupacionCola.Requerimiento => textos["OrdenRequerimiento"],
        AgrupacionCola.EmpresaContratista => textos["OrdenEmpresaContratista"],
        AgrupacionCola.Centro => textos["OrdenCentro"],
        AgrupacionCola.Entidad => textos["OrdenEntidad"],
        _ => textos["OrdenSinAgrupar"]
    };

    public static string Texto(AgrupacionCola agrupacion, IStringLocalizer<TextosValidacionInbound> textos) => agrupacion switch
    {
        AgrupacionCola.Requerimiento => textos["Requerimiento"],
        AgrupacionCola.EmpresaContratista => textos["EmpresaContratista"],
        AgrupacionCola.Centro => textos["Centro"],
        AgrupacionCola.Entidad => textos["Entidad"],
        _ => textos["SinAgrupar"]
    };

    /// <summary>
    /// Parte la cola en grupos. El grupo manda en el orden; dentro de él se mantiene el orden de la cola (requerimiento,
    /// Empresa contratista, subida). Sin agrupar es un único grupo sin título.
    /// </summary>
    public static IReadOnlyList<(string Titulo, IReadOnlyList<DocumentoPorValidar> Documentos)> Agrupar(
        IEnumerable<DocumentoPorValidar> documentos, AgrupacionCola agrupacion)
    {
        var ordenados = Ordenar(documentos);
        if (agrupacion == AgrupacionCola.SinAgrupar)
            return ordenados.Count == 0 ? [] : [(string.Empty, ordenados)];

        string Clave(DocumentoPorValidar d) => agrupacion switch
        {
            AgrupacionCola.Requerimiento => d.Requerimiento,
            AgrupacionCola.EmpresaContratista => d.EmpresaContratista,
            AgrupacionCola.Centro => TextoCentros(d.Centros),
            _ => TextoPlural(d.Entidad)
        };

        return [.. ordenados
            .GroupBy(Clave)
            .OrderBy(g => g.Key, StringComparer.Create(Es, ignoreCase: true))
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, (IReadOnlyList<DocumentoPorValidar>)[.. g]))];
    }

    public static TramoAntiguedad Tramo(DocumentoPorValidar documento, DateTimeOffset ahora)
    {
        var horas = (ahora - new DateTimeOffset(DateTime.SpecifyKind(documento.SubidoUtc, DateTimeKind.Utc))).TotalHours;
        return horas < 24 ? TramoAntiguedad.MenosDe24h : horas <= 72 ? TramoAntiguedad.UnoATresDias : TramoAntiguedad.MasDeTresDias;
    }

    public static string Texto(TramoAntiguedad tramo, IStringLocalizer<TextosValidacionInbound> textos) => tramo switch
    {
        TramoAntiguedad.MenosDe24h => textos["MenosDe24h"],
        TramoAntiguedad.UnoATresDias => textos["UnoATresDias"],
        _ => textos["MasDeTresDias"]
    };

    public static string Texto(EntidadValidable entidad, IStringLocalizer<TextosValidacionInbound> textos, bool plural = false) => entidad switch
    {
        EntidadValidable.Empresa => textos["EtiquetaEmpresa"],
        EntidadValidable.Trabajador => plural ? textos["Trabajadores"] : textos["EtiquetaTrabajador"],
        _ => plural ? textos["Vehiculos"] : textos["Vehiculo"]
    };

    // Clave de agrupación y ordenación en español. El rótulo se localiza después de agrupar.
    public static string TextoPlural(EntidadValidable entidad) => entidad switch
    {
        EntidadValidable.Empresa => "Empresa",
        EntidadValidable.Trabajador => "Trabajadores",
        _ => "Vehículos"
    };

    public static string TextoLecturaGeneral(ResultadoLectura resultado, IStringLocalizer<TextosValidacionInbound> textos) => resultado switch
    {
        ResultadoLectura.Correcto => textos["FiltroCorrecto"],
        ResultadoLectura.ConError => textos["FiltroConErrores"],
        _ => textos["FiltroSinDetectar"]
    };

    public static string TextoIa(ResultadoLectura resultado, IStringLocalizer<TextosValidacionInbound> textos) => resultado switch
    {
        ResultadoLectura.Correcto => textos["Correcto"],
        ResultadoLectura.ConError => textos["ConError"],
        _ => textos["NoDetectado"]
    };

    /// <summary>La lectura de una fila de la cola: «Todo correcto», «2 datos con error» o «1 sin detectar».</summary>
    public static string TextoLectura(DocumentoPorValidar documento, IStringLocalizer<TextosValidacionInbound> textos) =>
        TextoLectura(documento.Lectura, documento.DatosAfectados, textos);

    /// <summary>El mismo rótulo a partir del peor resultado y de cuántos datos lo tienen: lo usan la cola y la ficha.</summary>
    public static string TextoLectura(ResultadoLectura lectura, int afectados, IStringLocalizer<TextosValidacionInbound> textos) => lectura switch
    {
        ResultadoLectura.Correcto => textos["LecturaCorrecta"],
        ResultadoLectura.ConError when afectados == 1 => textos["LecturaUnError"],
        ResultadoLectura.ConError => textos["LecturaVariosErrores", afectados],
        // Sin ningún dato leído, la lectura con IA no corrió: no hay «0 sin detectar», hay «sin lectura».
        _ when afectados == 0 => textos["SinLecturaIa"],
        _ when afectados == 1 => textos["LecturaUnoSinDetectar"],
        _ => textos["LecturaSinDetectar", afectados]
    };

    /// <summary>Tono de la lectura en la cola. Sin lectura con IA es neutro: no es un fallo del documento.</summary>
    public static TonoBadge TonoLectura(DocumentoPorValidar documento) => TonoLectura(documento.Lectura, documento.DatosAfectados);

    public static TonoBadge TonoLectura(ResultadoLectura lectura, int afectados) => lectura switch
    {
        ResultadoLectura.Correcto => TonoBadge.Exito,
        ResultadoLectura.ConError => TonoBadge.Peligro,
        _ when afectados == 0 => TonoBadge.Neutro,
        _ => TonoBadge.Advertencia
    };

    public static string ClaseResultado(ResultadoLectura resultado) => resultado switch
    {
        ResultadoLectura.Correcto => "ok",
        ResultadoLectura.ConError => "error",
        _ => "aviso"
    };

    /// <summary>«Planta Zaragoza Norte» o, con más de uno, «Los 2 Centros».</summary>
    public static string TextoCentros(IReadOnlyList<string> centros) => centros.Count switch
    {
        0 => "—",
        1 => centros[0],
        _ => "Los " + centros.Count + " Centros"
    };

    public static string TextoCentrosLargo(IReadOnlyList<string> centros) =>
        centros.Count == 0 ? "—" : string.Join(" y ", centros.Count > 2 ? [string.Join(", ", centros.Take(centros.Count - 1)), centros[^1]] : centros);

    /// <summary>
    /// Por qué una fila no entra en un lote, o <c>null</c> si entra (R-2): solo entra lo que sale «Todo correcto» en la lectura
    /// y no es de un tipo excluido. Un tipo excluido se abre siempre, aunque la lectura sea correcta.
    /// </summary>
    public static string? MotivoNoLote(DocumentoPorValidar documento, IStringLocalizer<TextosValidacionInbound> textos)
    {
        if (!string.IsNullOrWhiteSpace(documento.ExclusionLote))
            return textos["LoteExcluidoPorTipo", documento.ExclusionLote];
        if (documento.Lectura != ResultadoLectura.Correcto)
            return textos["LoteRequiereLecturaCorrecta"];
        if (documento.Propio)
            return textos["LoteDocumentoPropio"];
        return null;
    }

    /// <summary>1 de cada N para revisión, redondeando hacia arriba.</summary>
    public static int MuestraParaRevision(int seleccionados, int unoDeCada) =>
        seleccionados <= 0 ? 0 : (int)Math.Ceiling(seleccionados / (double)Math.Max(1, unoDeCada));

    public static bool Pasa(DocumentoPorValidar documento, FiltrosCola filtros, DateTimeOffset ahora, bool conTramo = true)
    {
        if (filtros.Persona is { } persona && !persona.Incluye(documento))
            return false;
        if (!string.IsNullOrWhiteSpace(filtros.Texto)
            && !Contiene($"{documento.Requerimiento} {documento.Titular} {documento.Identificador} {documento.EmpresaContratista}", filtros.Texto.Trim()))
            return false;
        if (filtros.Requerimiento != "" && documento.Requerimiento != filtros.Requerimiento)
            return false;
        if (filtros.Entidad is { } entidad && documento.Entidad != entidad)
            return false;
        if (filtros.Empresa != "" && documento.EmpresaContratista != filtros.Empresa)
            return false;
        if (filtros.Centro != "" && !documento.Centros.Contains(filtros.Centro))
            return false;
        if (filtros.Lectura is { } lectura && documento.Lectura != lectura)
            return false;
        if (conTramo && filtros.Tramo is { } tramo && Tramo(documento, ahora) != tramo)
            return false;
        return true;
    }

    /// <summary>Coincidencia sin mayúsculas ni tildes, como el buscador de las pastillas de la maqueta.</summary>
    public static bool Contiene(string texto, string buscado) =>
        Es.CompareInfo.IndexOf(texto, buscado, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    /// <summary>El peor resultado de una lista de datos leídos: con error si alguno lo es; si no, sin detectar si alguno lo es.</summary>
    public static ResultadoLectura Peor(IEnumerable<ResultadoLectura> resultados)
    {
        var lista = resultados.ToList();
        // Sin ninguna lectura (la IA no corrió o falló) no hay nada «correcto»: se trata como sin detectar, y pide confirmación.
        if (lista.Count == 0) return ResultadoLectura.SinDetectar;
        return lista.Contains(ResultadoLectura.ConError) ? ResultadoLectura.ConError
            : lista.Contains(ResultadoLectura.SinDetectar) ? ResultadoLectura.SinDetectar
            : ResultadoLectura.Correcto;
    }

    public static string TextoVigencia(int? meses, IStringLocalizer<TextosValidacionInbound> textos) => meses switch
    {
        null => string.Empty,
        1 => textos["VigenciaUnMes"],
        12 => textos["VigenciaUnAnio"],
        { } n when n % 12 == 0 => textos["VigenciaAnios", n / 12],
        { } n => textos["VigenciaMeses", n]
    };
}
