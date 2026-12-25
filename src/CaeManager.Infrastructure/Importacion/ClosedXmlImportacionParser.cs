using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Importacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static CaeManager.Infrastructure.Importacion.FilasDeHoja;

namespace CaeManager.Infrastructure.Importacion;

/// <summary>
/// Lee el archivo Excel de importación CAE multi-hoja (ver Project-Hydra-Negocio/tecnico/ROADMAP.md,
/// Fase 5). El formato de origen es deliberadamente heterogéneo (columnas
/// agrupadas por tipo de documento, texto libre fusionando Cliente+Centro,
/// bloques de notas incrustados debajo de tablas) — este parser no intenta
/// "adivinar" lo ambiguo: lo importa de forma segura con una simplificación
/// documentada, o lo excluye con un motivo explícito en
/// <see cref="PlanImportacionDto.Advertencias"/>/<see cref="PlanImportacionDto.Omitidos"/>.
/// Nunca lanza una excepción por una fila individual mal formada — solo por
/// un archivo que no tiene ninguna de las hojas esperadas.
///
/// Invariante «nada se descarta en silencio» (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis,
/// ratificada por DCR-12 decisión B, propietario 2026-08-24): toda fila o
/// celda con datos que este análisis decida no importar debe quedar en
/// <see cref="PlanImportacionDto.Omitidos"/> con hoja, fila, descripción y
/// motivo concreto de su causal. La misma decisión instruye no uniformizar
/// las ramas de descarte con un motivo genérico, y distingue explícitamente
/// el caso legítimo y silencioso (fila de plantilla totalmente vacía, celda
/// de fecha vacía, columna de centro sin marca) del que sí pierde un dato: en
/// esos tres el `continue` sigue mudo a propósito, verificado por test.
///
/// Una fila en blanco no termina ninguna hoja. Los pies, totales y notas de debajo de las tablas tampoco se importan ni se
/// callan: en Trabajadores y Asignaciones son las filas sin número en la columna A; en Centros_Plataformas, que no tiene
/// número, las que sobran una vez hay un Centro por cada columna de Asignaciones (ver <see cref="FilasDeLaTablaDeCentros"/>).
///
/// Las hojas de Trabajadores y la Empresa de cada una no están en el código: las declara
/// <see cref="OpcionesPlantillaCaeCompleta"/>. Sin ninguna configurada, el análisis lo dice en
/// <see cref="PlanImportacionDto.Omitidos"/> y no lee Trabajadores, en vez de suponer una Empresa.
///
/// La fecha de nacimiento (columna 5 de las hojas de Trabajadores) es dato
/// opcional de una fila que sí se importa: si la celda está vacía, el
/// trabajador se crea sin fecha de nacimiento, legítimo y silencioso; si la
/// celda trae un valor que no se pudo interpretar, el trabajador se crea
/// igual (éxito parcial, DCR-12 B) y la pérdida del dato concreto queda
/// en <see cref="PlanImportacionDto.Advertencias"/> nombrando el valor bruto
/// (REC-128, cerrado dentro de REC-129 con el mismo ayudante que también
/// usan <see cref="ClosedXmlPlantillaDocumentosService"/> y
/// <see cref="ClosedXmlPlantillaCombinadaService"/>). Es un aviso, no un
/// omitido, porque la fila no se descarta: lo mismo que hace la Combinada
/// (rescate de pantallas 2026-09-25, ítem 9). Antes iba a Omitidos y el
/// reporte contaba como omitido a un trabajador que sí se importaba.
/// </summary>
public class ClosedXmlImportacionParser(IAsignacionesQueryContext asignacionesContext, ICentrosQueryContext centrosContext, IDocumentosQueryContext documentosContext, IEmpresasQueryContext empresasContext, ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext, IOptions<OpcionesPlantillaCaeCompleta> opciones, IOptions<OpcionesLimitesImportacion>? limites = null) : IExcelImportacionParser
{
    private const string HojaCentros = "Centros_Plataformas";
    private const string HojaAsignaciones = "Asignaciones";

    // Columna del "Fecha" de cada grupo de documento en las hojas de Trabajadores
    // → nombre exacto del TipoDocumento semilla (ver Fase 0 / TipoDocumentoSeedData).
    private static readonly (int Columna, string TipoDocumento)[] ColumnasDocumentos =
    [
        (7, "Certificado de aptitud médica"), // G: Fecha
        (10, "Entrega de EPI"),                // J: Fecha firma
        (13, "Formación PRL de convenio"),     // M: Fecha (antes «Formación 60h (base convenio)»)
        (14, "Formación PRL de convenio por oficio"), // N: Fecha (antes «Formación 20h»)
        (15, "Formación PRL de convenio por oficio, módulo específico"), // O: Fecha (antes «Formación 6h»)
        (16, "Reciclaje PRL"),                 // P: Fecha (antes «Reciclaje 4h»)
        (19, "Información de riesgos del puesto"), // S: Fecha (antes «Información Art. 18»)
        (20, "Formación PRL del puesto"),      // T: Fecha (antes «Formación Art. 19»)
        (23, "Carretillas elevadoras"),       // W: Fecha
        (24, "PEMP (plataformas elevadoras)"),// X: Fecha
        (25, "Bloqueo y etiquetado (LOTO)"),   // Y: Fecha (antes «LOTO (4h)»)
        (26, "Seguridad alimentaria"),        // Z: Fecha
        (27, "Primeros auxilios"),            // AA: Fecha
        (28, "Espacios confinados"),          // AB: Fecha
        (29, "Trabajos en altura"),           // AC: Fecha (antes «Trabajos en altura (8h)»)
    ];

    // Las columnas que dicen si una fila trae datos; en Asignaciones se añaden las de centro. De Centros_Plataformas solo se
    // importan cuatro, y solo esas describen una fila omitida: las demás son los accesos a las plataformas.
    private static readonly int[] ColumnasCentros = [1, 2, 3, 4, 5, 6, 7, 8, 9];
    private static readonly int[] ColumnasImportadasCentros = [1, 2, 7, 9];
    private static readonly int[] ColumnasDatosDeCentro = [3, 4, 5, 6, 7, 8, 9];
    private static readonly int[] ColumnasTrabajadores = [1, 2, 3, 4, 5, 6, .. ColumnasDocumentos.Select(c => c.Columna)];
    private static readonly int[] ColumnasQueDescriben = [1, 2, 3];
    private const int FilaCabeceraAsignaciones = 4;

    private const string MotivoSinNumero =
        "La fila no tiene número en la columna A: se tomó por un pie, un total o una nota y no se importó.";

    private static readonly string[] MarcadoresRevisionManual = ["genérico", "sin confirmar", "todos los centros"];

    public async Task<PlanImportacionDto> AnalizarAsync(Stream archivo, CancellationToken cancellationToken = default)
    {
        // S-C-4: un .xlsx es un .zip; se inspecciona antes de que ClosedXML lo cargue entero.
        InspectorXlsxSeguro.Verificar(archivo, limites?.Value);
        using var libro = new XLWorkbook(archivo);

        // F3b — Empresas, no la tabla legacy Clientes. Cliente empresarial
        // específicamente (EsCritico != null, igual que
        // EjecutarImportacionCommandHandler y ObtenerClientesQuery) — no
        // cualquier Empresa con ese nombre. A diferencia de
        // razonesSocialesExistentes (de abajo, para las hojas de Trabajadores,
        // donde cualquier Empresa sí es la respuesta correcta), aquí
        // "cliente" tiene un significado específico y una Subcontrata u otra
        // Empresa homónima no lo satisface.
        var nombresClientesExistentes = new HashSet<string>(
            await empresasContext.Empresas.Where(e => e.EsCritico != null).Select(c => c.RazonSocial).ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase);
        var nombresCentrosExistentes = new HashSet<string>(
            await centrosContext.Centros.Select(c => c.Nombre).ToListAsync(cancellationToken), StringComparer.OrdinalIgnoreCase);
        var razonesSocialesExistentes = new HashSet<string>(
            await empresasContext.Empresas.Select(e => e.RazonSocial).ToListAsync(cancellationToken), StringComparer.OrdinalIgnoreCase);
        var dnisExistentes = new HashSet<string>(
            await trabajadoresContext.Trabajadores.Where(t => t.Dni != null).Select(t => t.Dni!).ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase);
        var nombresTiposDocumentoValidos = new HashSet<string>(
            await tiposDocumentoContext.TiposDocumento.Select(t => t.Nombre).ToListAsync(cancellationToken), StringComparer.OrdinalIgnoreCase);

        // Pares (DNI, tipo de documento) / (DNI, centro) que ya existen en la base
        // de datos — solo para que la vista previa muestre "nuevos" con precisión;
        // EjecutarImportacionCommand vuelve a comprobar esto de forma autoritativa
        // en el momento de escribir, por si el estado cambió entre analizar y confirmar.
        var documentosExistentes = (await (
            from documento in documentosContext.Documentos.Operativos()
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            select new { trabajador.Dni, tipoDocumento.Nombre })
            .ToListAsync(cancellationToken))
            .Select(x => (x.Dni, x.Nombre))
            .ToHashSet();

        var asignacionesActivasExistentes = (await (
            from asignacion in asignacionesContext.Asignaciones
            join trabajador in trabajadoresContext.Trabajadores on asignacion.TrabajadorId equals trabajador.Id
            join centro in centrosContext.Centros on asignacion.CentroId equals centro.Id
            where asignacion.FechaBaja == null
            select new { trabajador.Dni, centro.Nombre })
            .ToListAsync(cancellationToken))
            .Select(x => (x.Dni, x.Nombre))
            .ToHashSet();

        var advertencias = new List<ItemImportacionDto>();
        var omitidos = new List<ItemImportacionDto>();

        var columnasCentro = ColumnasDeCentro(libro);
        var clientesCentros = AnalizarCentros(libro, columnasCentro, nombresClientesExistentes, nombresCentrosExistentes, advertencias, omitidos);
        var nombresCentrosOrdenados = clientesCentros.Select(c => c.Nombre).ToList();

        var empresas = new List<EmpresaImportadaDto>();
        var trabajadores = new List<TrabajadorImportadoDto>();
        var documentos = new List<DocumentoImportadoDto>();
        var dnisVistosEnArchivo = new HashSet<string>();
        // Asignaciones solo trae el nombre: si en el archivo lo llevan varios DNI, no identifica a nadie. Cuentan también las
        // filas de Trabajadores omitidas: la persona está en el archivo aunque no se importe.
        var dnisPorNombreCompleto = new CatalogoPorNombre<string>();

        var hojasTrabajadores = HojasTrabajadoresConfiguradas();
        if (hojasTrabajadores.Count == 0)
        {
            // Sin Empresa declarada no se puede dar de alta a nadie: se dice, no se calla ni se inventa una.
            omitidos.Add(new ItemImportacionDto(
                "Configuración", 0, "Hojas de Trabajadores",
                "La plantilla CAE completa no tiene configuradas en este entorno las hojas de Trabajadores ni la Empresa de cada una; " +
                "no se leyó ningún Trabajador ni Documento. Avisa a Soporte TALVEG para configurarlas."));
        }

        foreach (var hojaTrabajadores in hojasTrabajadores)
        {
            AnalizarHojaTrabajadores(
                libro, hojaTrabajadores.Hoja, hojaTrabajadores.RazonSocialEmpresa, razonesSocialesExistentes, dnisExistentes, dnisVistosEnArchivo,
                nombresTiposDocumentoValidos, documentosExistentes, dnisPorNombreCompleto, empresas, trabajadores, documentos, advertencias, omitidos);
        }

        var asignaciones = AnalizarAsignaciones(
            libro, columnasCentro, dnisPorNombreCompleto, trabajadores, nombresCentrosOrdenados, asignacionesActivasExistentes, advertencias, omitidos);

        return new PlanImportacionDto(Guid.NewGuid(), clientesCentros, empresas, trabajadores, documentos, asignaciones, advertencias, omitidos);
    }

    /// <summary>
    /// Las hojas de Trabajadores válidas de la configuración (con nombre de hoja y razón social), sin repetir hoja.
    /// Una entrada a medias no se lee: sin Empresa declarada no hay a quién asignar los Trabajadores.
    /// </summary>
    private List<HojaTrabajadoresCae> HojasTrabajadoresConfiguradas() => opciones.Value.HojasConfiguradas();

    /// <summary>Las columnas de centro de la cabecera de Asignaciones, hasta «TOTAL CENTROS»; vacía si no está la hoja.</summary>
    private static List<int> ColumnasDeCentro(XLWorkbook libro)
    {
        var columnas = new List<int>();
        if (!libro.Worksheets.TryGetWorksheet(HojaAsignaciones, out var hoja)) return columnas;

        for (var columna = 4; ; columna++)
        {
            var encabezado = TextoCelda(hoja.Cell(FilaCabeceraAsignaciones, columna));
            if (encabezado is null || encabezado.Equals("TOTAL CENTROS", StringComparison.OrdinalIgnoreCase))
                return columnas;
            columnas.Add(columna);
        }
    }

    /// <summary>
    /// Cuántas de las <paramref name="filas"/> con datos son la tabla de Centros. La tabla llega, como mínimo, hasta la
    /// primera fila en blanco o sin nombre (las seguidas). Lo de debajo puede ser su continuación o un pie, y
    /// Asignaciones se empareja por posición: solo se toma como tabla si así hay exactamente una fila por columna de centro y
    /// todas las de debajo traen, además del nombre, algún dato de Centro. Sin esto último, una nota podría ocupar el lugar
    /// de un Centro borrado y correr las columnas; un texto en la columna A no cuenta, porque también lo lleva un pie.
    /// </summary>
    private static (int Seguidas, int Tabla) FilasDeLaTablaDeCentros(IXLWorksheet hoja, List<int> filas, int primeraFila, int columnasCentro)
    {
        bool TieneNombre(int fila) => TextoCelda(hoja.Cell(fila, 2)) is not null;

        var seguidas = filas.TakeWhile((fila, indice) => fila == primeraFila + indice && TieneNombre(fila)).Count();
        var hastaElUltimoNombre = filas.FindLastIndex(TieneNombre) + 1;
        var continua = seguidas != columnasCentro && hastaElUltimoNombre == columnasCentro
            && filas.Skip(seguidas).Take(hastaElUltimoNombre - seguidas).Where(TieneNombre)
                .All(fila => ColumnasDatosDeCentro.Any(c => TextoCelda(hoja.Cell(fila, c)) is not null));
        return (seguidas, continua ? hastaElUltimoNombre : seguidas);
    }

    private static List<ClienteCentroImportadoDto> AnalizarCentros(
        XLWorkbook libro,
        List<int> columnasCentro,
        HashSet<string> nombresClientesExistentes,
        HashSet<string> nombresCentrosExistentes,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        var resultado = new List<ClienteCentroImportadoDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaCentros, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaCentros, 0, "Hoja completa", "No se encontró la hoja en el archivo."));
            return resultado;
        }

        var nombresVistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        const int primeraFila = 5;
        var filas = ConContenido(hoja, primeraFila, ColumnasCentros).ToList();
        var (seguidas, tabla) = FilasDeLaTablaDeCentros(hoja, filas, primeraFila, columnasCentro.Count);

        for (var indice = 0; indice < filas.Count; indice++)
        {
            var fila = filas[indice];
            var nombre = TextoCelda(hoja.Cell(fila, 2));
            if (nombre is null)
            {
                omitidos.Add(new ItemImportacionDto(HojaCentros, fila, Texto(hoja, fila, ColumnasImportadasCentros),
                    "Falta el nombre del Cliente/centro: la fila no se importó. Si es un pie o un total, no hay nada que corregir."));
                continue;
            }

            if (indice >= tabla)
            {
                omitidos.Add(new ItemImportacionDto(HojaCentros, fila, Resumir(nombre),
                    "Está debajo de una fila en blanco o sin nombre y no se pudo confirmar que sea un Centro: se tomó por un pie o " +
                    "una nota y no se importó. Si es un Centro, quita la fila en blanco."));
                continue;
            }

            if (indice >= seguidas)
            {
                advertencias.Add(new ItemImportacionDto(HojaCentros, fila, Resumir(nombre),
                    "Está debajo de una fila en blanco o sin nombre. Se tomó como un Centro más porque la hoja Asignaciones " +
                    "tiene una columna para él; revisa que no sea una nota, porque las Asignaciones van al Centro de su misma posición."));
            }

            if (!nombresVistos.Add(nombre))
            {
                omitidos.Add(new ItemImportacionDto(HojaCentros, fila, nombre, "Nombre de Cliente/centro duplicado dentro del propio archivo."));
                continue;
            }

            var esCritico = string.Equals(TextoCelda(hoja.Cell(fila, 1)), "C", StringComparison.OrdinalIgnoreCase);
            var contacto = TextoCelda(hoja.Cell(fila, 7));
            var direccion = TextoCelda(hoja.Cell(fila, 9));

            if (MarcadoresRevisionManual.Any(m => nombre.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                advertencias.Add(new ItemImportacionDto(
                    HojaCentros, fila, nombre,
                    "El nombre indica un centro genérico, sin confirmar, o que fusiona varios centros reales. " +
                    "Se importó tal cual (un Cliente y un Centro con este mismo nombre) — revisa manualmente si conviene " +
                    "desglosarlo en varios Centros después de importar."));
            }

            resultado.Add(new ClienteCentroImportadoDto(
                nombre, esCritico, direccion, contacto,
                nombresClientesExistentes.Contains(nombre), nombresCentrosExistentes.Contains(nombre), HojaCentros, fila));
        }

        return resultado;
    }

    private static void AnalizarHojaTrabajadores(
        XLWorkbook libro,
        string nombreHoja,
        string nombreEmpresa,
        HashSet<string> razonesSocialesExistentes,
        HashSet<string> dnisExistentes,
        HashSet<string> dnisVistosEnArchivo,
        HashSet<string> nombresTiposDocumentoValidos,
        HashSet<(string Dni, string TipoDocumento)> documentosExistentes,
        CatalogoPorNombre<string> dnisPorNombreCompleto,
        List<EmpresaImportadaDto> empresas,
        List<TrabajadorImportadoDto> trabajadores,
        List<DocumentoImportadoDto> documentos,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        if (!libro.Worksheets.TryGetWorksheet(nombreHoja, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(nombreHoja, 0, "Hoja completa", "No se encontró la hoja en el archivo."));
            return;
        }

        var hoy = DiaDeNegocio.Hoy();
        var huboAlMenosUnTrabajador = false;

        foreach (var fila in ConContenido(hoja, primeraFila: 4, ColumnasTrabajadores))
        {
            RegistrarNombre(hoja, nombreHoja, fila, dnisPorNombreCompleto);

            if (!TieneNumero(hoja, fila))
            {
                omitidos.Add(new ItemImportacionDto(nombreHoja, fila, Texto(hoja, fila, ColumnasQueDescriben), MotivoSinNumero));
                continue;
            }

            var nombre = TextoCelda(hoja.Cell(fila, 2));
            var apellidos = TextoCelda(hoja.Cell(fila, 3));
            var dni = TextoCelda(hoja.Cell(fila, 4))?.Trim().ToUpperInvariant();

            // DCR-12 B: sin nombre ni apellidos es plantilla vacía SOLO si la fila
            // no trae ningún otro dato (DNI, fecha de nacimiento, email, fecha de
            // algún documento) — si trae algo, es una fila incompleta y debe
            // quedar en Omitidos, no callarse (antes el `continue` mudo de aquí
            // hacía inalcanzable ese caso para la rama de abajo).
            if (string.IsNullOrWhiteSpace(nombre) && string.IsNullOrWhiteSpace(apellidos)
                && FilaTrabajadorSinNingunOtroDato(hoja, fila, dni))
                continue; // Fila de plantilla sin datos todavía (p. ej. una hoja todavía vacía).

            if (string.IsNullOrWhiteSpace(nombre) || string.IsNullOrWhiteSpace(apellidos) || string.IsNullOrWhiteSpace(dni))
            {
                omitidos.Add(new ItemImportacionDto(nombreHoja, fila, $"{nombre} {apellidos}".Trim(), "Faltan datos obligatorios (nombre, apellidos o DNI)."));
                continue;
            }

            // Criterio único del documento del Trabajador: los marcadores («PENDIENTE», «SIN DNI»...) se omiten con su motivo.
            var documento = CriterioDocumentoIdentidadTrabajador.Clasificar(dni);
            if (!documento.EsValido)
            {
                omitidos.Add(new ItemImportacionDto(nombreHoja, fila, $"{nombre} {apellidos} ({dni})", documento.Error!));
                continue;
            }

            dni = documento.Normalizado!;

            if (!dnisVistosEnArchivo.Add(dni))
            {
                omitidos.Add(new ItemImportacionDto(nombreHoja, fila, $"{nombre} {apellidos} ({dni})", "DNI duplicado dentro del propio archivo."));
                continue;
            }

            // Aviso, no omisión: el Trabajador entra, con su documento guardado como Pasaporte.
            if (documento.SeGuardaComoPasaporte)
                advertencias.Add(new ItemImportacionDto(nombreHoja, fila, $"{nombre} {apellidos} ({dni})",
                    CriterioDocumentoIdentidadTrabajador.AvisoPasaporte + "."));

            // Dos hojas de la misma Empresa darían una sola alta: la segunda no la repite.
            if (!huboAlMenosUnTrabajador)
            {
                if (!empresas.Any(e => string.Equals(e.RazonSocial, nombreEmpresa, StringComparison.OrdinalIgnoreCase)))
                    empresas.Add(new EmpresaImportadaDto(nombreEmpresa, razonesSocialesExistentes.Contains(nombreEmpresa), nombreHoja, fila));
                huboAlMenosUnTrabajador = true;
            }

            var resultadoNacimiento = FechaCeldaAyudante.Leer(hoja.Cell(fila, 5));
            if (resultadoNacimiento.Estado == EstadoCeldaFecha.Ilegible)
            {
                // Aviso, no omisión: el trabajador sí se crea, solo sin ese dato
                // (igual que «Contrato vigente hasta» en la plantilla combinada).
                advertencias.Add(new ItemImportacionDto(
                    nombreHoja, fila, $"{nombre} {apellidos} ({dni})",
                    $"La fecha de nacimiento «{resultadoNacimiento.ValorBruto}» no se pudo interpretar; el trabajador se importó sin ese dato."));
            }
            var email = TextoCelda(hoja.Cell(fila, 6));

            trabajadores.Add(new TrabajadorImportadoDto(
                nombreEmpresa, nombre.Trim(), apellidos.Trim(), dni, resultadoNacimiento.Fecha, email, dnisExistentes.Contains(dni), nombreHoja, fila));

            foreach (var (columna, tipoDocumento) in ColumnasDocumentos)
            {
                var resultadoFecha = FechaCeldaAyudante.Leer(hoja.Cell(fila, columna));
                if (resultadoFecha.Estado == EstadoCeldaFecha.Vacia)
                    continue; // Legítimo: no hay documento de este tipo para este trabajador.

                if (resultadoFecha.Estado == EstadoCeldaFecha.Ilegible)
                {
                    omitidos.Add(new ItemImportacionDto(
                        nombreHoja, fila, $"{nombre} {apellidos} — {tipoDocumento}",
                        $"La fecha «{resultadoFecha.ValorBruto}» no se pudo interpretar como una fecha válida; no se importó este documento."));
                    continue;
                }

                if (!nombresTiposDocumentoValidos.Contains(tipoDocumento))
                {
                    omitidos.Add(new ItemImportacionDto(
                        nombreHoja, fila, $"{nombre} {apellidos} — {tipoDocumento}",
                        "No existe este tipo de documento en el catálogo del sistema."));
                    continue;
                }

                var fechaEmision = resultadoFecha.Fecha!.Value;
                if (fechaEmision > hoy)
                {
                    omitidos.Add(new ItemImportacionDto(
                        nombreHoja, fila, $"{nombre} {apellidos} — {tipoDocumento}",
                        $"La fecha de emisión ({fechaEmision:dd/MM/yyyy}) es futura; no se puede importar."));
                    continue;
                }

                documentos.Add(new DocumentoImportadoDto(
                    dni, tipoDocumento, fechaEmision, documentosExistentes.Contains((dni, tipoDocumento)), nombreHoja, fila));
            }
        }
    }

    /// <summary>
    /// Anota de quién es el nombre de la fila, se importe o no. Sin un DNI válido no consta que sea la misma persona que otra
    /// fila con ese nombre, así que se anota la propia fila, que no es el DNI de nadie.
    /// </summary>
    private static void RegistrarNombre(IXLWorksheet hoja, string nombreHoja, int fila, CatalogoPorNombre<string> dnisPorNombreCompleto)
    {
        if (TextoCelda(hoja.Cell(fila, 2)) is not { } nombre || TextoCelda(hoja.Cell(fila, 3)) is not { } apellidos) return;

        var dni = TextoCelda(hoja.Cell(fila, 4))?.ToUpperInvariant();
        var documento = dni is null ? null : CriterioDocumentoIdentidadTrabajador.Clasificar(dni);
        dnisPorNombreCompleto.Agregar($"{nombre} {apellidos}",
            documento is { EsValido: true } ? documento.Normalizado! : $"{nombreHoja}, fila {fila}");
    }

    private static bool TieneNumero(IXLWorksheet hoja, int fila)
    {
        var numero = hoja.Cell(fila, 1);
        return !numero.IsEmpty() && numero.TryGetValue<int>(out _);
    }

    private static List<AsignacionImportadaDto> AnalizarAsignaciones(
        XLWorkbook libro,
        List<int> columnasCentro,
        CatalogoPorNombre<string> dnisPorNombreCompleto,
        List<TrabajadorImportadoDto> trabajadores,
        IReadOnlyList<string> nombresCentrosOrdenados,
        HashSet<(string Dni, string Centro)> asignacionesActivasExistentes,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        var resultado = new List<AsignacionImportadaDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaAsignaciones, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaAsignaciones, 0, "Hoja completa", "No se encontró la hoja en el archivo."));
            return resultado;
        }


        // La hoja Asignaciones usa nombres abreviados de centro en su cabecera,
        // distintos del nombre completo de Centros_Plataformas (p. ej. "Cadena Iberia"
        // vs "Cadena Industrial Iberia S.A. - Planta Norte").
        // La propia hoja documenta la correspondencia por POSICIÓN, no por texto
        // ("Las columnas corresponden al mismo orden que la hoja
        // Centros_Plataformas") — la correspondencia se valida por conteo.
        if (columnasCentro.Count != nombresCentrosOrdenados.Count)
        {
            omitidos.Add(new ItemImportacionDto(
                HojaAsignaciones, FilaCabeceraAsignaciones, "Todas las columnas de centro",
                $"Asignaciones tiene {columnasCentro.Count} columnas de centro pero Centros_Plataformas tiene " +
                $"{nombresCentrosOrdenados.Count} filas — no se puede emparejar por posición con seguridad. No se importó ninguna asignación."));
            return resultado;
        }

        var columnaANombreCentroReal = columnasCentro
            .Select((columna, indice) => (columna, nombreReal: nombresCentrosOrdenados[indice]))
            .ToDictionary(x => x.columna, x => x.nombreReal);

        var nombresPorDni = trabajadores.ToDictionary(t => t.Dni, t => $"{t.Nombre} {t.Apellidos}");

        foreach (var fila in ConContenido(hoja, FilaCabeceraAsignaciones + 1, [.. ColumnasQueDescriben, .. columnasCentro]))
        {
            if (!TieneNumero(hoja, fila))
            {
                omitidos.Add(new ItemImportacionDto(HojaAsignaciones, fila, Texto(hoja, fila, ColumnasQueDescriben), MotivoSinNumero));
                continue;
            }

            var nombre = TextoCelda(hoja.Cell(fila, 2))?.Trim();
            var apellidos = TextoCelda(hoja.Cell(fila, 3))?.Trim();

            if (string.IsNullOrWhiteSpace(nombre) || string.IsNullOrWhiteSpace(apellidos))
            {
                // DCR-12 B: sin nombre/apellidos y sin ninguna marca de centro es
                // plantilla vacía, legítimo y silencioso. Si trae marcas, el archivo
                // sí pretendía una asignación en esta fila y no se puede identificar
                // al trabajador para ella — eso es una asignación perdida.
                var tieneMarcasDeCentro = columnasCentro.Any(c => !string.IsNullOrWhiteSpace(TextoCelda(hoja.Cell(fila, c))));
                if (tieneMarcasDeCentro)
                {
                    omitidos.Add(new ItemImportacionDto(
                        HojaAsignaciones, fila, $"{nombre} {apellidos}".Trim(),
                        "Faltan nombre o apellidos; no se pudo identificar al trabajador para las asignaciones marcadas en esta fila."));
                }
                continue;
            }

            var nombreCompleto = $"{nombre} {apellidos}";
            var busqueda = dnisPorNombreCompleto.Buscar(nombreCompleto, out var dni);
            if (busqueda == ResultadoBusquedaPorNombre.Ambiguo)
            {
                omitidos.Add(new ItemImportacionDto(
                    HojaAsignaciones, fila, nombreCompleto,
                    "Hay varios Trabajadores con este nombre en el archivo y no consta que sean la misma persona: no se puede saber a " +
                    "cuál corresponde la fila. No se importó ninguna de sus asignaciones."));
                continue;
            }

            // El DNI tiene que ser el de un Trabajador que se importa y con ese nombre: pudo anotarlo una fila omitida.
            if (busqueda != ResultadoBusquedaPorNombre.Unico || dni is null
                || !nombresPorDni.TryGetValue(dni, out var importado)
                || !string.Equals(importado, nombreCompleto, StringComparison.OrdinalIgnoreCase))
            {
                omitidos.Add(new ItemImportacionDto(
                    HojaAsignaciones, fila, nombreCompleto, "No se encontró este trabajador en las hojas de Trabajadores del archivo."));
                continue;
            }

            foreach (var columna in columnasCentro)
            {
                var marcado = TextoCelda(hoja.Cell(fila, columna));
                if (string.IsNullOrWhiteSpace(marcado)) continue;

                var nombreCentro = columnaANombreCentroReal[columna];
                resultado.Add(new AsignacionImportadaDto(
                    dni, nombreCentro, asignacionesActivasExistentes.Contains((dni, nombreCentro)), HojaAsignaciones, fila));
            }
        }

        return resultado;
    }

    /// <summary>
    /// DCR-12 B: una fila de una hoja de Trabajadores sin nombre ni apellidos es
    /// plantilla vacía solo si tampoco trae DNI, fecha de nacimiento, email ni
    /// ninguna fecha de documento — si trae algo, es una fila con datos
    /// incompletos y debe registrarse en Omitidos, no callarse.
    /// </summary>
    private static bool FilaTrabajadorSinNingunOtroDato(IXLWorksheet hoja, int fila, string? dni)
    {
        if (!string.IsNullOrWhiteSpace(dni)) return false;
        if (!hoja.Cell(fila, 5).IsEmpty() || !hoja.Cell(fila, 6).IsEmpty()) return false;
        return ColumnasDocumentos.All(c => hoja.Cell(fila, c.Columna).IsEmpty());
    }
}
