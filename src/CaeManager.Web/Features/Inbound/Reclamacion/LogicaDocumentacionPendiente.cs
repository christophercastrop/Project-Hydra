using System.Globalization;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;

namespace CaeManager.Web.Features.Inbound.Reclamacion;

/// <summary>
/// Una Empresa contratista en la pantalla: sus documentos y, por contrato de acceso, los recuentos de sus Trabajadores sin
/// documentos validados en él (<paramref name="SinDocumentos"/>).
/// </summary>
public sealed record EmpresaConDocumentacionPendiente(
    Guid EmpresaContratistaId, string? EmpresaContratista, IReadOnlyList<RequisitoPendienteDto> Pendientes,
    IReadOnlyList<AvisoVencimientoDto> Avisos, IReadOnlyList<ComprobacionDocumentalInboundDto> SinDocumentos)
{
    /// <summary>La suma de las líneas del detalle: un Trabajador en dos contratos cuenta en los dos, porque cada uno se acredita aparte.</summary>
    public int RequisitosSinDocumentos => SinDocumentos.Sum(c => c.RequisitosPorComprobar);
}

/// <summary>
/// Lo que la pantalla «Documentación pendiente» hace con la respuesta de <see cref="ObtenerReclamacionRequisitosInboundQuery"/>
/// antes de pintarla. La consulta devuelve un requisito por sujeto y Participación vigente. Si la misma Empresa
/// contratista participa en varios contratos de acceso, la pantalla agrupa las filas repetidas de cada documento
/// dentro de esa Empresa. Si una está en tolerancia y otra no, manda la que no lo está.
/// </summary>
public static class LogicaDocumentacionPendiente
{
    /// <summary>
    /// Una fila por documento, sin Empresas contratistas vacías, las que más deben primero. Una Empresa contratista sale también si
    /// solo tiene Trabajadores sin documentos validados en su contrato.
    /// </summary>
    public static IReadOnlyList<EmpresaConDocumentacionPendiente> Preparar(ReclamacionRequisitosInboundDto datos)
    {
        var sinDocumentos = datos.ComprobacionesPorReclamar.ToLookup(c => c.EmpresaContratistaId);
        var conDocumentos = datos.EmpresasContratistas.Select(e => e.EmpresaContratistaId).ToHashSet();
        return
        [
            .. datos.EmpresasContratistas
                .Select(e => new EmpresaConDocumentacionPendiente(e.EmpresaContratistaId, e.EmpresaContratista,
                    Unicos(e.Pendientes), Unicos(e.Avisos), [.. sinDocumentos[e.EmpresaContratistaId]]))
                .Concat(sinDocumentos.Where(g => !conDocumentos.Contains(g.Key))
                    .Select(g => new EmpresaConDocumentacionPendiente(g.Key, g.First().EmpresaContratista, [], [], [.. g])))
                .Where(e => e.Pendientes.Count + e.Avisos.Count + e.SinDocumentos.Count > 0)
                .OrderByDescending(e => e.Pendientes.Count + e.RequisitosSinDocumentos)
                .ThenByDescending(e => e.Avisos.Count)
                .ThenBy(e => e.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.EmpresaContratistaId),
        ];
    }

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
