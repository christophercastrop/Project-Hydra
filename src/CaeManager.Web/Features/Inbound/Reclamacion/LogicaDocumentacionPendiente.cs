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

    // Una tolerancia siempre trae el vencimiento que la origina: sin fecha no se da por tolerada ni se dice que esté vencida (un tipo que
    // revela salud llega sin causa ni fecha, art. 9 RGPD) y queda como «Sin acreditar». Al repetirse, manda la fila que no está en
    // tolerancia y, entre esas, la que oculta la causa.
    private static IReadOnlyList<RequisitoPendienteDto> Unicos(IReadOnlyList<RequisitoPendienteDto> filas) =>
    [
        .. filas.Select(f => f.EnTolerancia && f.Vencimiento is null ? f with { EnTolerancia = false } : f)
            .GroupBy(f => (f.Sujeto, f.TipoDocumentoId, f.TrabajadorOrigenId))
            .Select(g => g.OrderBy(f => f.EnTolerancia).ThenBy(f => f.Causa is null ? 0 : 1).First()),
    ];

    // Un aviso por documento. Si un contrato oculta la fecha (su evidencia revela salud) y otro la trae, manda la fila sin fecha: si no,
    // la otra delataría lo que esa oculta. Entre filas con fecha, la que vence antes.
    private static IReadOnlyList<AvisoVencimientoDto> Unicos(IReadOnlyList<AvisoVencimientoDto> filas) =>
    [
        .. filas.GroupBy(f => (f.Sujeto, f.TipoDocumentoId, f.TrabajadorOrigenId))
            .Select(g => g.OrderBy(f => f.Vencimiento is null ? 0 : 1).ThenBy(f => f.Vencimiento).First()),
    ];

    /// <summary>El filtro de la pantalla: el nombre de la Empresa contratista contiene el texto, sin mayúsculas ni tildes.</summary>
    public static bool Coincide(string nombre, string busqueda) =>
        string.IsNullOrWhiteSpace(busqueda)
        || CultureInfo.CurrentCulture.CompareInfo.IndexOf(nombre, busqueda.Trim(), CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
}
