using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;

public record AdjuntoRepartoDto(
    Guid Id, Guid MensajeId, string NombreArchivo, string TipoContenido, long TamanoBytes, EstadoRepartoAdjunto Estado,
    Guid? DestinoTrabajadorId, Guid? DestinoEmpresaId, Guid? TipoDocumentoId, string? MotivoRechazo,
    Guid? ResueltoPorUsuarioId, DateTime? ResueltoEnUtc, Guid? DocumentoId, LecturaVegaRepartoDto? LecturaVega = null);

[AreaDelEncargo("Comunicaciones")]
public record ObtenerRepartoAdjuntosQuery(Guid ConversacionId) : IRequest<IReadOnlyList<AdjuntoRepartoDto>>;

/// <summary>
/// El reparto de los adjuntos recibidos en un hilo. Es trabajo interno del Tenant: el destino y el motivo de rechazo
/// no llegan al rol Cliente de portal, por eso la lectura pasa por <see cref="IPoliticaNotaInterna"/> además del
/// alcance. Sin permiso o sin hilo visible devuelve una lista vacía.
///
/// Ver el hilo no da acceso a lo que cuelga de él: otra Asignación de Cartera pudo fijar un destino o asignar un
/// Documento que esta sesión no alcanza, y esos Ids salen vacíos. La fila se queda, porque el adjunto es del hilo. Las
/// listas de alcance se resuelven una vez por ámbito, así que comprobar fila a fila no consulta por fila; los Documentos
/// se leen de una vez.
/// </summary>
public class ObtenerRepartoAdjuntosQueryHandler(
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos, IPoliticaNotaInterna politicaNotaInterna,
    IDocumentosQueryContext documentosContext, IProyectosQueryContext proyectosContext, ISesionPrivilegiadaActual sesionPrivilegiadaActual)
    : IRequestHandler<ObtenerRepartoAdjuntosQuery, IReadOnlyList<AdjuntoRepartoDto>>
{
    public async Task<IReadOnlyList<AdjuntoRepartoDto>> Handle(ObtenerRepartoAdjuntosQuery request, CancellationToken cancellationToken)
    {
        if (!await politicaNotaInterna.PuedeLeerAsync(cancellationToken)
            || !await RepartoAdjuntos.ConversacionVisibleAsync(comunicacionesContext, alcanceDatos, request.ConversacionId, cancellationToken))
            return [];

        var filas = await (
            from a in comunicacionesContext.AdjuntosMensaje
            join m in comunicacionesContext.Mensajes on a.MensajeId equals m.Id
            where m.ConversacionId == request.ConversacionId && m.Direccion == DireccionMensaje.Entrante
            orderby m.FechaUtc, a.NombreArchivo, a.Id
            select new AdjuntoRepartoDto(
                a.Id, a.MensajeId, a.NombreArchivo, a.TipoContenido, a.TamanoBytes, a.EstadoReparto,
                a.DestinoTrabajadorId, a.DestinoEmpresaId, a.TipoDocumentoPropuestoId, a.MotivoRechazo,
                a.ResueltoPorUsuarioId, a.ResueltoEnUtc, a.DocumentoId, null))
            .ToListAsync(cancellationToken);

        // La lectura que Vega guardó de cada adjunto (DN-K), una sola consulta por hilo y por el filtro del Tenant propietario. Solo
        // se lee: sin lectura, o con la lectura fallida, la fila sale como siempre (D1). Soporte TALVEG en una Sesión Privilegiada no la
        // lee: cae_app_soporte no tiene concesión sobre la tabla y el reparto no puede pasar a dar un 42501 donde antes cargaba (D1).
        var adjuntoIds = filas.Select(f => f.Id).ToList();
        var lecturas = adjuntoIds.Count == 0 || await sesionPrivilegiadaActual.ObtenerAsync(cancellationToken) is not null
            ? new Dictionary<Guid, LecturaVegaAdjunto>()
            : (await comunicacionesContext.LecturasVegaAdjunto
                .Where(l => adjuntoIds.Contains(l.AdjuntoMensajeId))
                .ToListAsync(cancellationToken))
                .GroupBy(l => l.AdjuntoMensajeId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.LeidaEnUtc).First());

        var documentosLegibles = await alcanceDatos.DocumentosLegiblesAsync(
            filas.Where(f => f.DocumentoId is not null).Select(f => f.DocumentoId!.Value).Distinct().ToList(),
            documentosContext, proyectosContext, cancellationToken);

        var resultado = new List<AdjuntoRepartoDto>(filas.Count);
        foreach (var fila in filas)
        {
            var lectura = DerivacionLecturaVega.Derivar(lecturas.GetValueOrDefault(fila.Id));
            // Como el destino: ver el hilo no da acceso a un Trabajador o a una Empresa fuera de la cartera, y el dueño que Vega
            // propone no los salta: el dueño que esta sesión no alcanza sale vacío.
            if (lectura is { DuenoTrabajadorId: { } duenoT } && !await alcanceDatos.TrabajadorVisibleAsync(duenoT, cancellationToken))
                lectura = lectura with { DuenoTrabajadorId = null };
            if (lectura is { DuenoEmpresaId: { } duenoE } && !await alcanceDatos.EmpresaParaGestionVisibleAsync(duenoE, cancellationToken))
                lectura = lectura with { DuenoEmpresaId = null };
            // Sin un dueño que esta sesión alcance no hay dueño único (D3): el estado CAE no se sostiene y la fila pide elegir.
            if (lectura is { Estado: EstadoLecturaVega.Cae, DuenoTrabajadorId: null, DuenoEmpresaId: null })
                lectura = new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null);

            resultado.Add(fila with
            {
                LecturaVega = lectura,
                DestinoTrabajadorId = fila.DestinoTrabajadorId is { } trabajadorId && await alcanceDatos.TrabajadorVisibleAsync(trabajadorId, cancellationToken)
                    ? fila.DestinoTrabajadorId : null,
                DestinoEmpresaId = fila.DestinoEmpresaId is { } empresaId && await alcanceDatos.EmpresaParaGestionVisibleAsync(empresaId, cancellationToken)
                    ? fila.DestinoEmpresaId : null,
                DocumentoId = fila.DocumentoId is { } documentoId && documentosLegibles.Contains(documentoId) ? fila.DocumentoId : null
            });
        }

        return resultado;
    }
}
