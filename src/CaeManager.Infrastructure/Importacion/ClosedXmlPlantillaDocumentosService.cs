using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Importacion;
using ClosedXML.Excel;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using static CaeManager.Infrastructure.Importacion.FilasDeHoja;

namespace CaeManager.Infrastructure.Importacion;

/// <summary>
/// Plantilla simplificada de una sola hoja para subir en bloque fechas de
/// emisión de Documentos (ver Project-Hydra-Negocio/tecnico/ROADMAP.md) — a diferencia del formato completo
/// multi-hoja de importación CAE (ClosedXmlImportacionParser), no da de alta
/// Trabajadores ni Tipos de Documento: ambos deben existir ya, se rechaza
/// con motivo explícito si el DNI o el nombre del tipo no coinciden con el
/// catálogo actual.
///
/// Invariante «nada se descarta en silencio» (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis, DCR-12
/// B; auditada en REC-129): la única fila con datos que este analizador salta sin
/// registrar nada es la fila de ejemplo que <see cref="GenerarPlantilla"/>
/// escribe con el marcador <c>EJEMPLO</c> en el DNI — legítimo y silencioso
/// a propósito, verificado por test. La celda de fecha de emisión vacía y la
/// ilegible tienen motivo propio en <see cref="PlanImportacionDto.Omitidos"/>,
/// distinto entre sí y del de "falta el tipo de documento" — antes las tres
/// causales compartían un único motivo genérico ("Faltan datos
/// obligatorios"), que llegó a acusar de ausente una fecha que en realidad
/// estaba presente pero ilegible (REC-129). La fila con datos y sin DNI también se omite con su motivo, y una en blanco
/// se salta: ninguna de las dos termina la hoja.
/// </summary>
public class ClosedXmlPlantillaDocumentosService(IDocumentosQueryContext documentosContext, ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext, IOptions<OpcionesLimitesImportacion>? limites = null) : IPlantillaDocumentosService
{
    private const string NombreHoja = MotivosDeOmision.HojaDocumentos;
    private const int FilaCabecera = 1;
    private const int PrimeraFilaDatos = 2;
    private const string MarcadorEjemplo = "EJEMPLO";
    private static readonly int[] Columnas = [1, 2, 3];

    public byte[] GenerarPlantilla()
    {
        using var libro = new XLWorkbook();
        var hoja = libro.Worksheets.Add(NombreHoja);

        hoja.Cell(FilaCabecera, 1).Value = "DNI";
        hoja.Cell(FilaCabecera, 2).Value = "Tipo de documento";
        hoja.Cell(FilaCabecera, 3).Value = "Fecha de emisión";
        hoja.Row(FilaCabecera).Style.Font.Bold = true;

        hoja.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hoja.Cell(PrimeraFilaDatos, 2).Value = "Certificado de aptitud médica";
        hoja.Cell(PrimeraFilaDatos, 3).Value = "01/01/2026";

        hoja.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        libro.SaveAs(stream);
        return stream.ToArray();
    }

    public async Task<PlanImportacionDto> AnalizarAsync(Stream archivo, CancellationToken cancellationToken = default)
    {
        // S-C-4: un .xlsx es un .zip; se inspecciona antes de que ClosedXML lo cargue entero.
        InspectorXlsxSeguro.Verificar(archivo, limites?.Value);

        var trabajadoresPorDni = await trabajadoresContext.Trabajadores
            .Where(t => t.Dni != null)
            .Select(t => t.Dni!)
            .ToListAsync(cancellationToken);
        var dnisExistentes = new HashSet<string>(trabajadoresPorDni, StringComparer.OrdinalIgnoreCase);

        var tipos = await TiposDocumentoDeTrabajador.CargarAsync(tiposDocumentoContext, cancellationToken);

        var documentosExistentes = (await (
            from documento in documentosContext.Documentos.Operativos()
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            select new { trabajador.Dni, tipoDocumento.Nombre })
            .ToListAsync(cancellationToken))
            .Select(x => (x.Dni, x.Nombre))
            .ToHashSet(DocumentoExistenteComparer.Instancia);

        using var libro = new XLWorkbook(archivo);

        var documentos = new List<DocumentoImportadoDto>();
        var omitidos = new List<ItemImportacionDto>();

        if (!libro.Worksheets.TryGetWorksheet(NombreHoja, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(NombreHoja, 0, "Hoja completa", "No se encontró la hoja \"Documentos\" en el archivo."));
            return new PlanImportacionDto(Guid.NewGuid(), [], [], [], [], [], [], omitidos);
        }

        var hoy = DiaDeNegocio.Hoy();
        var clavesVistas = new HashSet<(string Dni, string Tipo)>(DocumentoExistenteComparer.Instancia);

        foreach (var fila in ConContenido(hoja, PrimeraFilaDatos, Columnas))
        {
            var dni = TextoCelda(hoja.Cell(fila, 1))?.ToUpperInvariant();
            if (dni is null)
            {
                omitidos.Add(new ItemImportacionDto(NombreHoja, fila, Texto(hoja, fila, [2]), "Falta el DNI."));
                continue;
            }

            if (dni.StartsWith(MarcadorEjemplo, StringComparison.OrdinalIgnoreCase))
                continue;

            var tipoDocumento = TextoCelda(hoja.Cell(fila, 2));

            if (string.IsNullOrWhiteSpace(tipoDocumento))
            {
                omitidos.Add(new ItemImportacionDto(NombreHoja, fila, dni, "Falta el tipo de documento."));
                continue;
            }

            var resultadoFecha = FechaCeldaAyudante.Leer(hoja.Cell(fila, 3));
            if (resultadoFecha.Estado == EstadoCeldaFecha.Vacia)
            {
                omitidos.Add(new ItemImportacionDto(NombreHoja, fila, $"{dni} — {tipoDocumento}", "Falta la fecha de emisión."));
                continue;
            }

            if (resultadoFecha.Estado == EstadoCeldaFecha.Ilegible)
            {
                omitidos.Add(new ItemImportacionDto(
                    NombreHoja, fila, $"{dni} — {tipoDocumento}",
                    $"La fecha «{resultadoFecha.ValorBruto}» no se pudo interpretar como una fecha válida; no se importó este documento."));
                continue;
            }

            var fechaEmision = resultadoFecha.Fecha!.Value;

            if (!dnisExistentes.Contains(dni))
            {
                omitidos.Add(new ItemImportacionDto(
                    NombreHoja, fila, dni, MotivosDeOmision.TrabajadorNoExiste));
                continue;
            }

            if (tipos.MotivoDeOmision(tipoDocumento) is { } motivo)
            {
                omitidos.Add(new ItemImportacionDto(NombreHoja, fila, $"{dni} — {tipoDocumento}", motivo));
                continue;
            }

            if (fechaEmision > hoy)
            {
                omitidos.Add(new ItemImportacionDto(
                    NombreHoja, fila, $"{dni} — {tipoDocumento}", $"{MotivosDeOmision.PrefijoFechaEmisionFutura}{fechaEmision:dd/MM/yyyy}) es futura; no se puede importar."));
                continue;
            }

            if (!clavesVistas.Add((dni, tipoDocumento)))
            {
                omitidos.Add(new ItemImportacionDto(NombreHoja, fila, $"{dni} — {tipoDocumento}", MotivosDeOmision.FilaDuplicadaEnElArchivo));
                continue;
            }

            documentos.Add(new DocumentoImportadoDto(
                dni, tipoDocumento, fechaEmision, documentosExistentes.Contains((dni, tipoDocumento)), NombreHoja, fila));
        }

        return new PlanImportacionDto(Guid.NewGuid(), [], [], [], documentos, [], [], omitidos);
    }

    private sealed class DocumentoExistenteComparer : IEqualityComparer<(string Dni, string Nombre)>
    {
        public static readonly DocumentoExistenteComparer Instancia = new();

        public bool Equals((string Dni, string Nombre) x, (string Dni, string Nombre) y) =>
            string.Equals(x.Dni, y.Dni, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Nombre, y.Nombre, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Dni, string Nombre) obj) =>
            HashCode.Combine(obj.Dni.ToUpperInvariant(), obj.Nombre.ToUpperInvariant());
    }
}
