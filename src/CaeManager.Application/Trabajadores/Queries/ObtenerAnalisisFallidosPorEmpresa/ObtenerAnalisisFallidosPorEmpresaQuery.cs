using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Queries.ObtenerAnalisisFallidosPorEmpresa;

/// <summary>
/// Los listados de personal en uso de una Empresa cuyo último análisis falló, con el mismo alcance de gestión que
/// <see cref="ObtenerDeteccionesPorEmpresa.ObtenerDeteccionesPorEmpresaQuery"/>, a la que acompaña en pantalla.
/// </summary>
[AreaDelEncargo("Trabajadores")]
public record ObtenerAnalisisFallidosPorEmpresaQuery(Guid EmpresaId) : IRequest<Result<IReadOnlyList<AnalisisFallidoDto>>>;

/// <param name="SePuedeRepetir">Falso si repetirlo daría lo mismo, porque el archivo no está o no se puede leer: hay que renovar el Documento.</param>
public record AnalisisFallidoDto(Guid DocumentoId, string TipoDocumento, DateTime PedidoEnUtc, bool SePuedeRepetir);

public class ObtenerAnalisisFallidosPorEmpresaQueryHandler(
    IDocumentosQueryContext documentosContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    ITrabajoAnalisisDocumentoRepository colaAnalisis, IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerAnalisisFallidosPorEmpresaQuery, Result<IReadOnlyList<AnalisisFallidoDto>>>
{
    public async Task<Result<IReadOnlyList<AnalisisFallidoDto>>> Handle(
        ObtenerAnalisisFallidosPorEmpresaQuery request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.EmpresaParaGestionVisibleAsync(request.EmpresaId, cancellationToken))
            return Result.Fallo<IReadOnlyList<AnalisisFallidoDto>>(Error.Crear("Empresa.NoEncontrada", "No encontramos esta empresa."));

        var listados = await (
                from documento in documentosContext.Documentos.OperativosConEspecificos(incluirlos: true)
                join tipo in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipo.Id
                where documento.EmpresaId == request.EmpresaId && tipo.LecturaIaActiva && tipo.DeteccionTrabajadoresActiva
                select new { documento.Id, tipo.Nombre, TieneArchivo = documento.ArchivoUrl != null && documento.ArchivoUrl != "" })
            .ToDictionaryAsync(l => l.Id, cancellationToken);
        if (listados.Count == 0)
            return Result.Exito<IReadOnlyList<AnalisisFallidoDto>>([]);

        var trabajos = await colaAnalisis.ObtenerPorDocumentosAsync(
            listados.Keys, TipoAnalisisDocumento.DeteccionTrabajadores, cancellationToken);

        return Result.Exito<IReadOnlyList<AnalisisFallidoDto>>(trabajos
            .GroupBy(t => t.DocumentoId).Select(g => g.First())
            .Where(t => t.Estado == EstadoTrabajoAnalisisDocumento.Fallido)
            .Select(t => new AnalisisFallidoDto(
                t.DocumentoId, listados[t.DocumentoId].Nombre, t.CreadoEnUtc,
                listados[t.DocumentoId].TieneArchivo && !SeguimientoReintentosAnalisisIa.FalloDefinitivamente(t)))
            .ToList());
    }
}
