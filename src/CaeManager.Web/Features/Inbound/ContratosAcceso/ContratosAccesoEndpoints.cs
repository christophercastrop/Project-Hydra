using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Exportacion;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using ClosedXML.Excel;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso;

/// <summary>
/// Descarga del listado de contratos de acceso con los filtros de la pantalla: una línea por contrato, como en ella. Lee con sus
/// mismas consultas, así que el alcance es el de quien descarga, y los roles son los de los listados. El rastro de exportación
/// anota los filtros; del texto buscado solo queda que lo hubo.
/// </summary>
public static class ContratosAccesoEndpoints
{
    public const string RutaExcel = "/inbound/contratos/exportar.xlsx";

    public static IEndpointRouteBuilder MapContratosAccesoEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(RutaExcel, ExportarExcelAsync).SoloRolesDelListado();
        return endpoints;
    }

    public static async Task<IResult> ExportarExcelAsync(
        IMediator mediator, ResolutorContratosAcceso resolutor, IRegistroExportacionService registroExportacion,
        IStringLocalizer<TextosContratosAcceso> textos, CancellationToken cancellationToken,
        string? q = null, string? empresa = null, string? centro = null, string? tipo = null, string? estado = null)
    {
        var filtro = new FiltroContratosAcceso(q ?? "", empresa ?? "", centro ?? "", tipo ?? "", estado);
        var grupos = ListadoContratosAcceso.FiltrarPorEstadoYOrdenar(
            ListadoContratosAcceso.FiltrarSinEstado(
                ListadoContratosAcceso.Agrupar(await ListadoContratosAcceso.LeerIndiceAsync(mediator, resolutor, cancellationToken)),
                filtro, textos),
            filtro.Estado);

        var (libro, escritas) = await LibroDeListado.EscribirAsync(
            textos["TituloPagina"].Value,
            [
                textos["ColContrato"].Value, textos["FiltroTipo"].Value, textos["ColCentro"].Value, textos["ColEmpresas"].Value,
                textos["VincCif"].Value, textos["ExportColInicio"].Value, textos["ExportColFin"].Value, textos["ColLimite"].Value,
                textos["ColEstado"].Value, textos["ExportColMotivo"].Value,
            ],
            Celdas(grupos, textos), cancellationToken);
        try
        {
            await registroExportacion.RegistrarAsync(nameof(ContratoAcceso), escritas, CriteriosExportacion.Desde(
                ("listado", "contratos-acceso"), ("formato", "xlsx"),
                ("busqueda", string.IsNullOrWhiteSpace(filtro.Busqueda) ? null : "true"),
                ("empresa", filtro.Empresa), ("centro", filtro.Centro), ("tipo", filtro.Tipo), ("estado", filtro.Estado)), cancellationToken);
        }
        catch
        {
            await libro.DisposeAsync();
            throw;
        }

        return Results.File(libro, LibroDeListado.TipoContenido, "contratos-de-acceso.xlsx");
    }

    private static async IAsyncEnumerable<IReadOnlyList<XLCellValue>> Celdas(
        IReadOnlyList<ContratoAccesoGrupo> grupos, IStringLocalizer<TextosContratosAcceso> textos)
    {
        await Task.CompletedTask;
        foreach (var grupo in grupos)
        {
            var contrato = grupo.Contrato;
            yield return
            [
                ListadoContratosAcceso.Nombre(grupo, textos),
                grupo.EsGeneral ? textos["ContratoGeneral"].Value
                    : contrato.Tipo is { } tipo ? textos[ContratoAccesoUi.ClaveTipo(tipo)].Value : "",
                grupo.Principal.CentroNombre ?? textos["CentroNoDisponible"].Value,
                string.Join(", ", grupo.Empresas.Select(f => ListadoContratosAcceso.EmpresaDe(f, textos))),
                string.Join(", ", grupo.Empresas.Select(f => f.EmpresaCif).Where(c => !string.IsNullOrWhiteSpace(c))),
                LibroDeListado.Fecha(contrato.FechaInicio),
                LibroDeListado.Fecha(contrato.FechaFin),
                string.Join(" · ", ListadoContratosAcceso.Limites(grupo, textos)),
                textos[ContratoAccesoUi.ClaveEstado(contrato.Estado)].Value,
                ListadoContratosAcceso.Motivo(grupo, textos) ?? "",
            ];
        }
    }
}