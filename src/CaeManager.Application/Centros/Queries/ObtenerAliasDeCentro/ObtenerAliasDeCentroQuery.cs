using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerAliasDeCentro;

/// <summary>
/// Los nombres apuntados de un Centro. Es información del equipo que gestiona, como la nota interna: la ve quien puede
/// leer la nota interna y gestiona el Centro. A los demás les llega vacía, igual que un Centro sin nombres.
/// </summary>
[AreaDelEncargo("Centros")]
public record ObtenerAliasDeCentroQuery(Guid CentroId) : IRequest<IReadOnlyList<AliasDeCentroDto>>;

/// <param name="ConfirmadoPor">Nombre de quien lo apuntó; <c>null</c> si su cuenta no es visible desde este Tenant.</param>
/// <param name="TambienEn">
/// Otros Centros con el mismo nombre (oficial o apuntado), solo entre los que ve quien consulta. Con alguno, el nombre no
/// decide por ninguno y hay que elegir.
/// </param>
public record AliasDeCentroDto(
    Guid Id, string Texto, ClaseAliasCentro Clase, OrigenAliasCentro Origen, string? ConfirmadoPor, DateTime ConfirmadoEnUtc,
    IReadOnlyList<string> TambienEn);

public class ObtenerAliasDeCentroQueryHandler(
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    IPoliticaNotaInterna politicaNotaInterna,
    IDirectorioUsuariosService directorioUsuarios)
    : IRequestHandler<ObtenerAliasDeCentroQuery, IReadOnlyList<AliasDeCentroDto>>
{
    public async Task<IReadOnlyList<AliasDeCentroDto>> Handle(ObtenerAliasDeCentroQuery request, CancellationToken cancellationToken)
    {
        if (!await politicaNotaInterna.PuedeLeerAsync(cancellationToken)
            || !await alcanceDatos.CentroParaGestionVisibleAsync(request.CentroId, cancellationToken))
            return [];

        var centros = centrosContext.Centros;
        var alias = await centrosContext.CentrosAlias
            .Where(a => a.CentroId == request.CentroId && centros.Any(c => c.Id == a.CentroId))
            .OrderBy(a => a.Clase).ThenBy(a => a.Texto)
            .ToListAsync(cancellationToken);
        if (alias.Count == 0)
            return [];

        var textos = alias.Select(a => a.TextoNormalizado).ToList();
        var visibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        var otros = centros.Where(c => c.Id != request.CentroId && (visibles == null || visibles.Contains(c.Id)));

        var porAlias = await (
            from a in centrosContext.CentrosAlias
            join c in otros on a.CentroId equals c.Id
            where a.Clase == ClaseAliasCentro.OtroNombre && textos.Contains(a.TextoNormalizado)
            select new { a.TextoNormalizado, c.Nombre }).ToListAsync(cancellationToken);

        // El nombre oficial no se guarda normalizado: se compara en memoria.
        var porNombre = (await otros.Select(c => c.Nombre).ToListAsync(cancellationToken))
            .Select(nombre => new { TextoNormalizado = CentroAlias.Normalizar(nombre), Nombre = nombre });

        var otrosPorTexto = porAlias.Concat(porNombre).ToLookup(x => x.TextoNormalizado, x => x.Nombre);
        var autores = await directorioUsuarios.ObtenerNombresVisiblesAsync(
            alias.Select(a => a.ConfirmadoPorUsuarioId).Distinct().ToList(), cancellationToken);

        return alias
            .Select(a => new AliasDeCentroDto(
                a.Id, a.Texto, a.Clase, a.Origen, autores.GetValueOrDefault(a.ConfirmadoPorUsuarioId), a.ConfirmadoEnUtc,
                otrosPorTexto[a.TextoNormalizado].Distinct().Order().ToList()))
            .ToList();
    }
}
