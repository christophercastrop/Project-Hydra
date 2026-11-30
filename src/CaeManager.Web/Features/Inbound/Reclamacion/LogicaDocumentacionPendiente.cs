using System.Globalization;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;

namespace CaeManager.Web.Features.Inbound.Reclamacion;

/// <summary>
/// Lo que la pantalla «Documentación pendiente» hace con la respuesta de <see cref="ObtenerReclamacionRequisitosInboundQuery"/>
/// antes de pintarla. La consulta devuelve la unidad «requisito por sujeto y contrato de acceso» (hueco 3 del selector): la misma
/// Empresa contratista con dos contratos puede traer repetido un requisito, y a quien reclama le importa el documento, no el
/// contrato. Aquí se deja una fila por documento; si una repetida está en tolerancia y la otra no, manda la que no lo está.
/// </summary>
public static class LogicaDocumentacionPendiente
{
    /// <summary>Una fila por documento, sin Empresas contratistas vacías, las que más le deben primero.</summary>
    public static IReadOnlyList<ReclamacionEmpresaContratistaDto> Preparar(ReclamacionRequisitosInboundDto datos) =>
    [
        .. datos.EmpresasContratistas
            .Select(e => e with { Pendientes = Unicos(e.Pendientes), Avisos = Unicos(e.Avisos) })
            .Where(e => e.Pendientes.Count + e.Avisos.Count > 0)
            .OrderByDescending(e => e.Pendientes.Count)
            .ThenByDescending(e => e.Avisos.Count)
            .ThenBy(e => e.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.EmpresaContratistaId),
    ];

    private static IReadOnlyList<RequisitoPendienteDto> Unicos(IReadOnlyList<RequisitoPendienteDto> filas) =>
    [
        .. filas.GroupBy(f => (f.Sujeto, f.TipoDocumentoId, f.TrabajadorOrigenId))
            .Select(g => g.OrderBy(f => f.EnTolerancia).First()),
    ];

    private static IReadOnlyList<AvisoVencimientoDto> Unicos(IReadOnlyList<AvisoVencimientoDto> filas) =>
    [
        .. filas.GroupBy(f => (f.Sujeto, f.TipoDocumentoId, f.TrabajadorOrigenId, f.Vencimiento)).Select(g => g.First()),
    ];

    /// <summary>El filtro de la pantalla: el nombre de la Empresa contratista contiene el texto, sin mayúsculas ni tildes.</summary>
    public static bool Coincide(string nombre, string busqueda) =>
        string.IsNullOrWhiteSpace(busqueda)
        || CultureInfo.CurrentCulture.CompareInfo.IndexOf(nombre, busqueda.Trim(), CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
}
