using CaeManager.Application.Asignaciones;
using CaeManager.Application.Asignaciones.Queries.ObtenerAsignacionesDocumentacionPorCentro;
using CaeManager.Application.Centros.Queries.ObtenerVehiculosConActividadDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.SituacionEnCentro;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerDocumentacionVehiculosDeCentro;

/// <summary>
/// Respalda la vista «Vehículos» de la pestaña Trabajadores de Centro 360: los Vehículos con actividad en el Centro,
/// cada uno con sus Documentos y el estado de cada uno en las plataformas de ESTE Centro.
///
/// <para>
/// Los Vehículos proceden de <see cref="ObtenerVehiculosConActividadDeCentroQuery"/>, que comprueba la visibilidad
/// del Centro de Trabajo y aplica el criterio de <see cref="AlcanceDatosServiceExtensions.VehiculoVisibleAsync"/>.
/// Esta consulta conserva el filtro redundante por identificadores de Vehículos visibles como defensa antes de
/// consultar sus Documentos.
/// </para>
///
/// <para>
/// Qué Documentos: el Centro no exige documentación por Vehículo (sus requisitos son de Trabajador y de Empresa), así
/// que se listan los Documentos operativos registrados del Vehículo, uno por tipo (el efectivo, como en el % del
/// Centro). No hay filas «Falta»: no se sabe qué debería existir.
/// </para>
/// </summary>
[AreaDelEncargo("Centros")]
public record ObtenerDocumentacionVehiculosDeCentroQuery(Guid CentroId) : IRequest<IReadOnlyList<VehiculoDocumentacionCentroDto>>;

/// <param name="SubcontrataId">La Subcontrata a la que pertenece el Vehículo, si es de una (ver <see cref="VehiculoConActividadDto.SubcontrataId"/>).</param>
/// <param name="EmpresaContratistaNombre">Con <paramref name="SubcontrataId"/>: la Empresa contratista de la relación
/// (ver <see cref="ContratistasDeSubcontratasEnCentro"/>); <c>null</c> si no hay ninguna visible.</param>
/// <param name="Documentos">Uno por tipo, el efectivo, con sus acreditaciones en las plataformas de ESTE Centro.</param>
public record VehiculoDocumentacionCentroDto(
    Guid VehiculoId, string Nombre, string Modelo, string NumeroPlaca, string EmpleadorNombre,
    Guid? SubcontrataId, string? EmpresaContratistaNombre, IReadOnlyList<DocumentoRequeridoDto> Documentos);

public class ObtenerDocumentacionVehiculosDeCentroQueryHandler(
    IMediator mediator, IDocumentosQueryContext documentos, ITiposDocumentoQueryContext tiposDocumento,
    IConfiguracionQueryContext configuracion, ISituacionDocumentosEnCentrosService situacionDocumentos,
    ICentrosQueryContext centros, IAsignacionesQueryContext asignaciones, ITrabajadoresQueryContext trabajadores,
    IEmpresasQueryContext empresas, IAlcanceDatosService alcance)
    : IRequestHandler<ObtenerDocumentacionVehiculosDeCentroQuery, IReadOnlyList<VehiculoDocumentacionCentroDto>>
{
    public async Task<IReadOnlyList<VehiculoDocumentacionCentroDto>> Handle(ObtenerDocumentacionVehiculosDeCentroQuery request, CancellationToken ct)
    {
        // La consulta de actividad ya comprueba la visibilidad del Centro de Trabajo y de cada Vehículo.
        var conActividad = await mediator.Send(new ObtenerVehiculosConActividadDeCentroQuery(request.CentroId), ct);
        if (conActividad.Count == 0) return [];

        // Se repite el filtro por identificadores de Vehículos visibles como defensa antes de consultar sus Documentos.
        // null indica que el ámbito efectivo del usuario no restringe el conjunto de Vehículos.
        var visibles = await alcance.ObtenerVehiculoIdsVisiblesAsync(ct);
        var vehiculos = visibles is null ? conActividad : conActividad.Where(v => visibles.Contains(v.Id)).ToList();
        if (vehiculos.Count == 0) return [];

        var ids = vehiculos.Select(v => v.Id).ToList();
        var docs = await documentos.Documentos.Operativos()
            .Where(d => d.VehiculoId != null && ids.Contains(d.VehiculoId.Value))
            .Select(d => new { d.Id, VehiculoId = d.VehiculoId!.Value, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento, d.FechaEmision, d.CreadoEnUtc, d.EsRenuncia })
            .ToListAsync(ct);
        var hoy = DiaDeNegocio.Hoy();
        var efectivos = DocumentoEfectivo.UnoPorClave(docs, d => (d.VehiculoId, d.TipoDocumentoId), d => d.EstadoVigencia,
            d => d.FechaVencimiento, d => d.FechaEmision, d => d.CreadoEnUtc, d => d.Id, d => d.EsRenuncia, hoy);
        var tipoIds = efectivos.Values.Select(d => d.TipoDocumentoId).Distinct().ToList();
        var nombresTipo = await tiposDocumento.TiposDocumento.Where(t => tipoIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, ct);
        var situacion = await situacionDocumentos.CargarAsync([request.CentroId], efectivos.Values.Select(d => d.Id).ToList(), [], [], ct);
        var parametros = await configuracion.LeerVigenciaAsync(tiposDocumento, ct);
        var contratistas = await ContratistasDeSubcontratasEnCentro.CargarAsync(request.CentroId,
            vehiculos.Where(v => v.SubcontrataId != null).Select(v => v.SubcontrataId!.Value).ToList(),
            centros, asignaciones, trabajadores, empresas, alcance, ct);

        var porVehiculo = efectivos.Values.ToLookup(d => d.VehiculoId);
        return vehiculos.Select(v => new VehiculoDocumentacionCentroDto(
                v.Id, v.Nombre, v.Modelo, v.NumeroPlaca, v.EmpleadorNombre, v.SubcontrataId,
                v.SubcontrataId is { } subcontrataId ? contratistas.GetValueOrDefault(subcontrataId) : null,
                porVehiculo[v.Id]
                    .Select(d => new DocumentoRequeridoDto(
                        d.Id, d.TipoDocumentoId, nombresTipo.GetValueOrDefault(d.TipoDocumentoId) ?? string.Empty,
                        CalculadoraEstadoDocumento.Calcular(d.EstadoVigencia, d.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(d.TipoDocumentoId)),
                        d.FechaVencimiento,
                        AcreditacionesEnElCentro: situacion.AcreditacionesEn(request.CentroId, d.Id),
                        UltimaReclamacion: situacion.UltimaReclamacionDe(d.Id)))
                    .OrderBy(d => SeveridadEstadoDocumento.Rango(d.Estado)).ThenBy(d => d.TipoDocumentoNombre, StringComparer.CurrentCulture)
                    .ToList()))
            .ToList();
    }
}
