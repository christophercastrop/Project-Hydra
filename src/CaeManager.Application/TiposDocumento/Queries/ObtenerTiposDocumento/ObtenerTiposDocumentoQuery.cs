using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;

/// <summary>
/// Catálogo pequeño (15 filas semilla) — se devuelve completo, sin
/// paginación server-side. Los filtros de ámbito son opcionales y
/// acumulativos (Cliente → Empresa → Centro, igual que el resto de
/// selectores en cascada de la aplicación): un Tipo de Documento sin
/// ninguna asociación a Centro (<see cref="TipoDocumentoCentro"/>) sigue el
/// criterio general de <see cref="RequisitoDocumental"/> — con «Sí,
/// siempre» aparece pase lo que pase el filtro; con «No» o «Solo si
/// aplica» no aparece si ningún Centro filtrado lo exige explícitamente
/// (ver <see cref="ResolucionTipoDocumentoCentro.Aplica"/>).
///
/// <paramref name="Texto"/> busca por <c>Nombre</c> o por cualquiera de los
/// <see cref="TipoDocumentoAlias"/> — es la razón de ser del campo de alias
/// (taxonomía documental CAE §2bis): sin él, buscar "TC2" solo encontraba
/// nada a menos que "TC2" estuviera escrito dentro del nombre.
///
/// <paramref name="ParaAltaNueva"/> (catálogo revisado el 2026-10-17): el selector de un alta nueva no ofrece tipos
/// archivados, que solo conservan los Documentos que ya los usan. <paramref name="TipoActualId"/> mantiene en la lista
/// el tipo actual de lo que se edita aunque esté archivado, para que editar no lo pierda. Sin <c>ParaAltaNueva</c>
/// (gestión del catálogo, filtros) la lista incluye los archivados.
/// </summary>
[AreaDelEncargo("TiposDocumento")]
public record ObtenerTiposDocumentoQuery(
    Guid? ClienteId = null, Guid? EmpresaId = null, Guid? CentroId = null, AmbitoAplicacion? AmbitoAplicacion = null,
    string? Texto = null, bool ParaAltaNueva = false, Guid? TipoActualId = null)
    : IRequest<IReadOnlyList<TipoDocumentoListaDto>>;

public record TipoDocumentoListaDto(
    Guid Id,
    string Nombre,
    int? VigenciaMeses,
    bool AplicaVencimientoAutomatico,
    int Orden,
    AmbitoAplicacion AmbitoAplicacion,
    RequisitoDocumental Requerido,
    NaturalezaJuridica Naturaleza,
    string? Descripcion,
    string? CriteriosValidacion,
    string? SeSolicitaA,
    string? Observaciones,
    bool LecturaIaActiva,
    bool DeteccionTrabajadoresActiva,
    bool VerificacionIaActiva,
    PerfilDocumentoOficial PerfilDocumentoOficial,
    IReadOnlyList<string> Aliases,
    // Serie documental por tipo de contratación (decisión 2026-10-16): a qué tipos de contratación se pide de serie.
    // Opcional con valor Todos para no romper a quien construye el DTO sin ella; la consulta siempre la rellena.
    TiposContratacion TiposContratacionDeSerie = TiposContratacion.Todos,
    // TipoDocumento.SoloConclusionAptitud: con este tipo elegido, la pantalla de subida muestra el aviso del certificado de aptitud.
    bool SoloConclusionAptitud = false,
    // Protegido como dato de salud (TipoDocumento.RevelaSalud): sobre sus documentos no se envían avisos. Opcional como el anterior.
    bool RevelaSalud = false);

public class ObtenerTiposDocumentoQueryHandler(ICentrosQueryContext centrosContext, ITiposDocumentoQueryContext tiposDocumentoContext)
    : IRequestHandler<ObtenerTiposDocumentoQuery, IReadOnlyList<TipoDocumentoListaDto>>
{
    public async Task<IReadOnlyList<TipoDocumentoListaDto>> Handle(
        ObtenerTiposDocumentoQuery request, CancellationToken cancellationToken)
    {
        var consulta = tiposDocumentoContext.TiposDocumento.AsQueryable();

        if (request.AmbitoAplicacion is not null)
            consulta = consulta.Where(t => t.AmbitoAplicacion == request.AmbitoAplicacion);

        if (request.ParaAltaNueva)
            consulta = consulta.Where(t => !t.Archivado || t.Id == request.TipoActualId);

        if (!string.IsNullOrWhiteSpace(request.Texto))
        {
            var textoMayus = request.Texto.Trim().ToUpper();
            consulta = consulta.Where(t =>
                t.Nombre.ToUpper().Contains(textoMayus) ||
                t.Aliases.Any(a => a.Texto.ToUpper().Contains(textoMayus)));
        }

        if (request.ClienteId is not null || request.EmpresaId is not null || request.CentroId is not null)
        {
            var centrosFiltrados = centrosContext.Centros.AsQueryable();
            if (request.CentroId is not null) centrosFiltrados = centrosFiltrados.Where(c => c.Id == request.CentroId);
            if (request.EmpresaId is not null) centrosFiltrados = centrosFiltrados.Where(c => c.EmpresaId == request.EmpresaId);
            if (request.ClienteId is not null) centrosFiltrados = centrosFiltrados.Where(c => c.ClienteId == request.ClienteId);

            var centroIdsFiltrados = await centrosFiltrados.Select(c => c.Id).ToListAsync(cancellationToken);

            var candidatos = await consulta
                .Select(t => new { t.Id, CuentaParaCumplimiento = t.Requerido == RequisitoDocumental.Si })
                .ToListAsync(cancellationToken);
            var tipoIdsCandidatos = candidatos.Select(t => t.Id).ToHashSet();

            var filasPorPar = (await tiposDocumentoContext.TiposDocumentoCentros.AsNoTracking()
                .Where(tc => tipoIdsCandidatos.Contains(tc.TipoDocumentoId) && centroIdsFiltrados.Contains(tc.CentroId))
                .ToListAsync(cancellationToken))
                .ToDictionary(tc => (tc.TipoDocumentoId, tc.CentroId));

            // Aplica a la combinación filtrada si aplica a ALGUNO de los Centros
            // que coinciden (mismo criterio que antes: Cliente/Empresa agregan
            // varios Centros, y basta con que uno de ellos lo exija).
            var tipoIdsAplicables = candidatos
                .Where(t => centroIdsFiltrados.Any(centroId => ResolucionTipoDocumentoCentro.Aplica(filasPorPar, t.Id, centroId, t.CuentaParaCumplimiento)))
                .Select(t => t.Id)
                .ToHashSet();

            consulta = consulta.Where(t => tipoIdsAplicables.Contains(t.Id));
        }

        return await consulta
            .OrderBy(t => t.Orden)
            .Select(t => new TipoDocumentoListaDto(
                t.Id, t.Nombre, t.VigenciaMeses, t.AplicaVencimientoAutomatico, t.Orden, t.AmbitoAplicacion, t.Requerido, t.Naturaleza,
                t.Descripcion, t.CriteriosValidacion, t.SeSolicitaA, t.Observaciones, t.LecturaIaActiva, t.DeteccionTrabajadoresActiva,
                t.VerificacionIaActiva, t.PerfilDocumentoOficial, t.Aliases.Select(a => a.Texto).ToList(), t.TiposContratacionDeSerie,
                t.SoloConclusionAptitud, t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud))
            .ToListAsync(cancellationToken);
    }
}
