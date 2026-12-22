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
/// alcance. Sin permiso o sin hilo visible devuelve una lista vacía. El alcance y las filas se leen en la misma instantánea
/// (<see cref="LecturaConVisibilidad"/>): un adjunto que entra cuando el hilo ya no está en la Asignación de Cartera no sale.
///
/// Ver el hilo no da acceso a lo que cuelga de él: otra Asignación de Cartera pudo fijar un destino o asignar un
/// Documento que esta sesión no alcanza, y esos Ids salen vacíos. La fila se queda, porque el adjunto es del hilo. Las
/// listas de alcance se resuelven una vez por ámbito, así que comprobar fila a fila no consulta por fila; los Documentos
/// se leen de una vez.
///
/// Las imágenes en línea (<see cref="AdjuntoMensaje.IsInline"/>: la firma, una captura pegada) no salen en el reparto. Se
/// guardan igual y siguen en el mensaje del hilo (Vega solo las lee a demanda): un DNI pegado se reparte desde ese adjunto con «Actualizar
/// documentación», que lo lee por su Id (<see cref="RepartoAdjuntos.ObtenerAsync"/>, sin este filtro).
/// </summary>
public class ObtenerRepartoAdjuntosQueryHandler(
    IComunicacionesQueryContext comunicacionesContext, IAlcanceDatosService alcanceDatos, IPoliticaNotaInterna politicaNotaInterna,
    IDocumentosQueryContext documentosContext, IProyectosQueryContext proyectosContext, ISesionPrivilegiadaActual sesionPrivilegiadaActual,
    LecturaConVisibilidad lecturaConVisibilidad)
    : IRequestHandler<ObtenerRepartoAdjuntosQuery, IReadOnlyList<AdjuntoRepartoDto>>
{
    public Task<IReadOnlyList<AdjuntoRepartoDto>> Handle(ObtenerRepartoAdjuntosQuery request, CancellationToken cancellationToken) =>
        lecturaConVisibilidad is not null ? LeerAsync(request, cancellationToken) : lecturaConVisibilidad!.EjecutarAsync(dentro => LeerAsync(request, dentro), sinAcceso: [], cancellationToken);

    private async Task<IReadOnlyList<AdjuntoRepartoDto>> LeerAsync(ObtenerRepartoAdjuntosQuery request, CancellationToken cancellationToken)
    {
        if (!await politicaNotaInterna.PuedeLeerAsync(cancellationToken)
            || !await RepartoAdjuntos.ConversacionVisibleAsync(comunicacionesContext, alcanceDatos, request.ConversacionId, cancellationToken))
            return [];

        var filas = await (
            from a in comunicacionesContext.AdjuntosMensaje
            join m in comunicacionesContext.Mensajes on a.MensajeId equals m.Id
            where m.ConversacionId == request.ConversacionId && m.Direccion == DireccionMensaje.Entrante && !a.IsInline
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
                .AsNoTracking()
                .Where(l => adjuntoIds.Contains(l.AdjuntoMensajeId))
                .ToListAsync(cancellationToken))
                .GroupBy(l => l.AdjuntoMensajeId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.LeidaEnUtc).First());

        var documentosLegibles = await alcanceDatos.DocumentosLegiblesAsync(
            filas.Where(f => f.DocumentoId is not null).Select(f => f.DocumentoId!.Value).Distinct().ToList(),
            documentosContext, proyectosContext, cancellationToken);

        // Cada lista de alcance se lee una vez por consulta y se busca en un conjunto (CarteraEnMemoria), para el destino y para el
        // dueño de Vega: sin esto, un hilo con muchos adjuntos repetía por fila la petición y el recorrido de la lista.
        var cartera = new CarteraEnMemoria(alcanceDatos);
        Task<bool> TrabajadorVisibleAsync(Guid id) => cartera.TrabajadorVisibleAsync(id, cancellationToken);
        Task<bool> EmpresaVisibleAsync(Guid id) => cartera.EmpresaParaGestionVisibleAsync(id, cancellationToken);

        var resultado = new List<AdjuntoRepartoDto>(filas.Count);
        foreach (var fila in filas)
        {
            resultado.Add(fila with
            {
                LecturaVega = await LecturaAlcanzableAsync(DerivacionLecturaVega.Derivar(lecturas.GetValueOrDefault(fila.Id)), TrabajadorVisibleAsync, EmpresaVisibleAsync),
                DestinoTrabajadorId = fila.DestinoTrabajadorId is { } trabajadorId && await TrabajadorVisibleAsync(trabajadorId)
                    ? fila.DestinoTrabajadorId : null,
                DestinoEmpresaId = fila.DestinoEmpresaId is { } empresaId && await EmpresaVisibleAsync(empresaId)
                    ? fila.DestinoEmpresaId : null,
                DocumentoId = fila.DocumentoId is { } documentoId && documentosLegibles.Contains(documentoId) ? fila.DocumentoId : null
            });
        }

        return resultado;
    }

    /// <summary>
    /// Como el destino: ver el hilo no da acceso a un Trabajador o a una Empresa fuera de la cartera, y el dueño que Vega propone no
    /// los salta. Si esta sesión no alcanza alguno de los dueños que la lectura traía, no hay para ella un dueño único (D3): la fila es
    /// dudosa, sin tipo ni dueño, nunca un «CAE» que proponga al dueño que sí alcanza. El dominio no deja guardar los dos dueños a la
    /// vez, pero la tabla no lo impide: se degrada por cualquiera de ellos, no solo cuando se queda sin ninguno, y con los dos no hay
    /// dueño único aunque los alcance. Un «CAE» sin ninguno de los dos tampoco sale: <see cref="DerivacionLecturaVega.Derivar"/> ya no
    /// lo produce (exige <c>TieneDuenoUnico</c>), pero D3 se cumple aquí, en la salida de la consulta, sin depender de ello.
    /// </summary>
    internal static async Task<LecturaVegaRepartoDto?> LecturaAlcanzableAsync(
        LecturaVegaRepartoDto? lectura, Func<Guid, Task<bool>> trabajadorVisible, Func<Guid, Task<bool>> empresaVisible)
    {
        if (lectura is null) return null;
        var sinDuenoUnicoAlcanzable =
            lectura is { Estado: EstadoLecturaVega.Cae, DuenoTrabajadorId: null, DuenoEmpresaId: null }
            || lectura is { DuenoTrabajadorId: not null, DuenoEmpresaId: not null }
            || (lectura.DuenoTrabajadorId is { } trabajadorId && !await trabajadorVisible(trabajadorId))
            || (lectura.DuenoEmpresaId is { } empresaId && !await empresaVisible(empresaId));
        return sinDuenoUnicoAlcanzable ? new LecturaVegaRepartoDto(EstadoLecturaVega.Dudoso, null, null, null, null) : lectura;
    }
}
