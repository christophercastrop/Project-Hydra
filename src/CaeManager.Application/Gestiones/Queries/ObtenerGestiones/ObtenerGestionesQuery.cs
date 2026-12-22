using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Gestiones;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Gestiones.Queries.ObtenerGestiones;

/// <param name="GestionId">Solo esa Gestión, con el mismo alcance que el listado.</param>
/// <param name="MensajeOrigenIds">
/// Solo las nacidas de esos mensajes. El mensaje de origen se filtra pero no se proyecta: quien ve la Gestión puede no
/// poder abrir su conversación.
/// </param>
[AreaDelEncargo("Gestiones")]
public record ObtenerGestionesQuery(
    string? Busqueda, EstadoGestion? Estado, Guid? TrabajadorId, int Pagina = 1, int TamanoPagina = 20,
    string? OrdenarPor = null, bool Descendente = false, bool ConRecuentosPorEstado = false,
    Guid? GestionId = null, IReadOnlyList<Guid>? MensajeOrigenIds = null)
    : IRequest<ResultadoPaginado<GestionListaDto>>;

public record GestionListaDto(
    Guid Id, Guid TrabajadorId, string TrabajadorNombre, Guid CentroId, string CentroNombre,
    Guid TipoDocumentoId, string TipoDocumentoNombre, EstadoGestion Estado, DateTime CreadoEnUtc,
    bool CentroSinGestionCae = false);

public class ObtenerGestionesQueryHandler(
    IGestionesQueryContext gestionesContext, ITrabajadoresQueryContext trabajadoresContext,
    ICentrosQueryContext centrosContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<ObtenerGestionesQuery, ResultadoPaginado<GestionListaDto>>
{
    public async Task<ResultadoPaginado<GestionListaDto>> Handle(ObtenerGestionesQuery request, CancellationToken cancellationToken)
    {
        var consulta =
            from gestion in gestionesContext.Gestiones
            join trabajador in trabajadoresContext.Trabajadores on gestion.TrabajadorId equals trabajador.Id
            join centro in centrosContext.Centros on gestion.CentroId equals centro.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on gestion.TipoDocumentoId equals tipoDocumento.Id
            select new { gestion, trabajador, centro, tipoDocumento };

        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centroIdsVisibles is not null)
            consulta = consulta.Where(x => centroIdsVisibles.Contains(x.centro.Id));

        if (request.TrabajadorId is not null)
            consulta = consulta.Where(x => x.gestion.TrabajadorId == request.TrabajadorId);

        if (request.GestionId is { } gestionId)
            consulta = consulta.Where(x => x.gestion.Id == gestionId);

        if (request.MensajeOrigenIds is { } mensajeIds)
            consulta = consulta.Where(x => x.gestion.MensajeOrigenId != null && mensajeIds.Contains(x.gestion.MensajeOrigenId.Value));

        if (!string.IsNullOrWhiteSpace(request.Busqueda))
        {
            var busqueda = request.Busqueda;
            consulta = consulta.Where(x =>
                TextoDeBusqueda.Contiene(x.trabajador.Nombre + " " + x.trabajador.Apellidos, busqueda) ||
                TextoDeBusqueda.Contiene(x.centro.Nombre, busqueda) ||
                TextoDeBusqueda.Contiene(x.tipoDocumento.Nombre, busqueda));
        }

        // Para la franja de estado del listado: gestiones por estado con los demás filtros aplicados y ANTES de
        // filtrar por estado, de modo que cada cifra diga cuántas quedarían al marcar ese estado. Lleva los dos
        // estados aunque uno no tenga ninguna (0): «no hay» no es «no se contó».
        IReadOnlyDictionary<string, int>? recuentosPorEstado = null;
        int? totalDeLosRecuentos = null;
        if (request.ConRecuentosPorEstado)
        {
            var filasPorEstado = await consulta
                .GroupBy(x => x.gestion.Estado)
                .Select(grupo => new { Estado = grupo.Key, Filas = grupo.Count() })
                .ToDictionaryAsync(grupo => grupo.Estado, grupo => grupo.Filas, cancellationToken);
            recuentosPorEstado = Enum.GetValues<EstadoGestion>()
                .ToDictionary(estado => estado.ToString(), estado => filasPorEstado.GetValueOrDefault(estado));
            // El total sale del mismo agrupado, sin un count(*) aparte: es la misma consulta, con los mismos filtros
            // (alcance incluido), y el filtro de estado solo se queda con un grupo. Sin estado, la suma de todos.
            totalDeLosRecuentos = request.Estado is { } estadoPedido
                ? filasPorEstado.GetValueOrDefault(estadoPedido)
                : filasPorEstado.Values.Sum();
        }

        if (request.Estado is not null)
            consulta = consulta.Where(x => x.gestion.Estado == request.Estado);

        var total = totalDeLosRecuentos ?? await consulta.CountAsync(cancellationToken);

        // Lista blanca de columnas ordenables — ver ObtenerClientesQuery.
        var ordenada = (request.OrdenarPor, request.Descendente) switch
        {
            (nameof(GestionListaDto.TrabajadorNombre), false) => consulta.OrderBy(x => x.trabajador.Apellidos).ThenBy(x => x.trabajador.Nombre),
            (nameof(GestionListaDto.TrabajadorNombre), true) => consulta.OrderByDescending(x => x.trabajador.Apellidos).ThenByDescending(x => x.trabajador.Nombre),
            (nameof(GestionListaDto.CentroNombre), false) => consulta.OrderBy(x => x.centro.Nombre),
            (nameof(GestionListaDto.CentroNombre), true) => consulta.OrderByDescending(x => x.centro.Nombre),
            (nameof(GestionListaDto.TipoDocumentoNombre), false) => consulta.OrderBy(x => x.tipoDocumento.Nombre),
            (nameof(GestionListaDto.TipoDocumentoNombre), true) => consulta.OrderByDescending(x => x.tipoDocumento.Nombre),
            (nameof(GestionListaDto.Estado), false) => consulta.OrderBy(x => x.gestion.Estado).ThenByDescending(x => x.gestion.CreadoEnUtc),
            (nameof(GestionListaDto.Estado), true) => consulta.OrderByDescending(x => x.gestion.Estado).ThenByDescending(x => x.gestion.CreadoEnUtc),
            (nameof(GestionListaDto.CreadoEnUtc), false) => consulta.OrderBy(x => x.gestion.CreadoEnUtc),
            _ => consulta.OrderByDescending(x => x.gestion.CreadoEnUtc)
        };
        // Desempate estable: sin un criterio total, PostgreSQL puede devolver
        // las filas empatadas en distinto orden entre una página y otra, y al
        // paginar en SQL eso hace que una fila aparezca dos veces o no
        // aparezca nunca. El Id no se ordena nunca por sí solo — solo cierra
        // el orden que haya elegido el usuario.
        ordenada = ordenada.ThenBy(x => x.gestion.Id);

        var elementos = await ordenada
            .Skip((request.Pagina - 1) * request.TamanoPagina)
            .Take(request.TamanoPagina)
            .Select(x => new GestionListaDto(
                x.gestion.Id, x.trabajador.Id, x.trabajador.Nombre + " " + x.trabajador.Apellidos,
                x.centro.Id, x.centro.Nombre, x.tipoDocumento.Id, x.tipoDocumento.Nombre,
                x.gestion.Estado, x.gestion.CreadoEnUtc,
                x.centro.GestionCae == Domain.Centros.ModalidadGestionCae.SinGestionCae))
            .ToListAsync(cancellationToken);

        return new ResultadoPaginado<GestionListaDto>(elementos, total, request.Pagina, request.TamanoPagina)
        {
            RecuentosPorEstado = recuentosPorEstado
        };
    }
}
