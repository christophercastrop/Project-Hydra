using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Dashboard.Queries;

/// <summary>
/// Desglose adicional del Dashboard, mostrado según el rol del usuario (ver
/// Project-Hydra-Negocio/tecnico/ROADMAP.md, Fase 3): "documentos que requieren atención" para
/// EjecutivoCae, "centros en riesgo" añadido para Supervisor, "empresas en
/// riesgo" añadido para Administrador. Consulta no ve nada de esto, solo
/// los KPI base de ObtenerKpisDashboardQuery. Solo cubre Documentos de
/// Trabajador — los de Cliente/Empresa no aparecen en el desglose todavía
/// (fuera de alcance).
/// </summary>
[AreaDelEncargo("Dashboard")]
public record ObtenerDesgloseDashboardQuery : IRequest<DesgloseDashboardDto>;

public record DocumentoAtencionDto(
    Guid DocumentoId,
    string TrabajadorNombre,
    string TipoDocumentoNombre,
    DateOnly? FechaVencimiento,
    EstadoDocumento Estado);

public record RiesgoCentroDto(
    Guid CentroId,
    string CentroNombre,
    string ClienteNombre,
    int DocumentosVencidos,
    int DocumentosUrgentes);

public record RiesgoEmpresaDto(
    Guid EmpresaId,
    string EmpresaRazonSocial,
    int DocumentosVencidos,
    int DocumentosUrgentes);

/// <summary>
/// El vencimiento más cercano por delante entre los Documentos visibles.
/// Alimenta el estado de cierre del Dashboard (DDL-071): "cero pendientes"
/// solo es tranquilizador si dice también qué viene después.
/// </summary>
public record ProximoVencimientoDto(
    string TrabajadorNombre,
    string TipoDocumentoNombre,
    DateOnly FechaVencimiento,
    int DiasRestantes);

public record DesgloseDashboardDto(
    IReadOnlyList<DocumentoAtencionDto> DocumentosAtencion,
    IReadOnlyList<RiesgoCentroDto> CentrosEnRiesgo,
    IReadOnlyList<RiesgoEmpresaDto> EmpresasEnRiesgo,
    ProximoVencimientoDto? ProximoVencimiento = null);

public class ObtenerDesgloseDashboardQueryHandler(IAsignacionesQueryContext asignacionesContext, ICentrosQueryContext centrosContext, IConfiguracionQueryContext configuracionContext, IDocumentosQueryContext documentosContext, IEmpresasQueryContext empresasContext, ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext, IAlcanceDatosService alcanceDatos, MemoParametrosSistema? memoParametros = null)
    : IRequestHandler<ObtenerDesgloseDashboardQuery, DesgloseDashboardDto>
{
    private const int MaximoFilas = 5;

    public async Task<DesgloseDashboardDto> Handle(ObtenerDesgloseDashboardQuery request, CancellationToken cancellationToken)
    {
        var parametros = await configuracionContext.LeerParametrosSistemaAsync(memoParametros, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);

        var filas = await (
            from documento in documentosContext.Documentos.Operativos()
            where documento.TrabajadorId != null
            where trabajadorIdsVisibles == null || trabajadorIdsVisibles.Contains(documento.TrabajadorId!.Value)
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            join empresa in empresasContext.Empresas on trabajador.EmpresaId equals empresa.Id into empresasCoincidentes
            from empresa in empresasCoincidentes.DefaultIfEmpty()
            join subcontrata in empresasContext.Empresas on trabajador.SubcontrataId equals subcontrata.Id into subcontratasCoincidentes
            from subcontrata in subcontratasCoincidentes.DefaultIfEmpty()
            select new
            {
                documento.Id,
                documento.TrabajadorId,
                TrabajadorNombre = trabajador.Nombre + " " + trabajador.Apellidos,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                documento.EstadoVigencia,
                documento.FechaVencimiento,
                EmpresaId = empresa != null ? empresa.Id : subcontrata!.Id,
                RazonSocial = empresa != null ? empresa.RazonSocial : subcontrata!.RazonSocial
            })
            .ToListAsync(cancellationToken);

        var documentosEnAtencion = filas
            .Select(f => new
            {
                f.Id,
                f.TrabajadorId,
                f.TrabajadorNombre,
                f.TipoDocumentoNombre,
                f.FechaVencimiento,
                f.EmpresaId,
                f.RazonSocial,
                Estado = CalculadoraEstadoDocumento.Calcular(
                    f.EstadoVigencia, f.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias)
            })
            .Where(d => d.Estado is EstadoDocumento.Urgente or EstadoDocumento.Vencido)
            .ToList();

        var documentosAtencion = documentosEnAtencion
            .OrderBy(d => d.Estado == EstadoDocumento.Vencido ? 0 : 1)
            .ThenBy(d => d.FechaVencimiento)
            .ThenBy(d => d.TrabajadorNombre, StringComparer.Ordinal)
            .ThenBy(d => d.Id)
            .Take(MaximoFilas)
            .Select(d => new DocumentoAtencionDto(d.Id, d.TrabajadorNombre, d.TipoDocumentoNombre, d.FechaVencimiento, d.Estado))
            .ToList();

        var empresasEnRiesgo = documentosEnAtencion
            .GroupBy(d => new { d.EmpresaId, d.RazonSocial })
            .Select(g => new RiesgoEmpresaDto(
                g.Key.EmpresaId,
                g.Key.RazonSocial,
                g.Count(d => d.Estado == EstadoDocumento.Vencido),
                g.Count(d => d.Estado == EstadoDocumento.Urgente)))
            .OrderByDescending(e => e.DocumentosVencidos)
            .ThenByDescending(e => e.DocumentosUrgentes)
            .ThenBy(e => e.EmpresaRazonSocial, StringComparer.Ordinal)
            .ThenBy(e => e.EmpresaId)
            .Take(MaximoFilas)
            .ToList();

        // Centro.ClienteId repunta contra Empresas desde F3b: "Cliente" es una
        // Empresa contraparte (Empresa.CrearComoCliente).
        var asignacionesActivas = await (
            from asignacion in asignacionesContext.Asignaciones
            join centro in centrosContext.Centros on asignacion.CentroId equals centro.Id
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            where asignacion.FechaBaja == null
            where centroIdsVisibles == null || centroIdsVisibles.Contains(centro.Id)
            select new { asignacion.TrabajadorId, CentroId = centro.Id, CentroNombre = centro.Nombre, ClienteNombre = cliente.RazonSocial })
            .ToListAsync(cancellationToken);

        var centrosEnRiesgo = (
            from documento in documentosEnAtencion
            join asignacion in asignacionesActivas on documento.TrabajadorId equals asignacion.TrabajadorId
            select new { asignacion.CentroId, asignacion.CentroNombre, asignacion.ClienteNombre, documento.Estado })
            .GroupBy(x => new { x.CentroId, x.CentroNombre, x.ClienteNombre })
            .Select(g => new RiesgoCentroDto(
                g.Key.CentroId,
                g.Key.CentroNombre,
                g.Key.ClienteNombre,
                g.Count(x => x.Estado == EstadoDocumento.Vencido),
                g.Count(x => x.Estado == EstadoDocumento.Urgente)))
            .OrderByDescending(c => c.DocumentosVencidos)
            .ThenByDescending(c => c.DocumentosUrgentes)
            .ThenBy(c => c.CentroNombre, StringComparer.Ordinal)
            .ThenBy(c => c.CentroId)
            .Take(MaximoFilas)
            .ToList();

        var proximoVencimiento = filas
            .Where(f => f.FechaVencimiento != null && f.FechaVencimiento.Value >= hoy)
            .OrderBy(f => f.FechaVencimiento)
            .ThenBy(f => f.TrabajadorNombre, StringComparer.Ordinal)
            .ThenBy(f => f.Id)
            .Select(f => new ProximoVencimientoDto(
                f.TrabajadorNombre,
                f.TipoDocumentoNombre,
                f.FechaVencimiento!.Value,
                f.FechaVencimiento!.Value.DayNumber - hoy.DayNumber))
            .FirstOrDefault();

        return new DesgloseDashboardDto(documentosAtencion, centrosEnRiesgo, empresasEnRiesgo, proximoVencimiento);
    }
}
