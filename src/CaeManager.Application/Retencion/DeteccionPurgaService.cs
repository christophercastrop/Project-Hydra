using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Retencion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Retencion;

/// <summary>Cuántos registros son purgables por categoría (DiagnosticarAsync) — nunca crea nada, a diferencia de <see cref="DeteccionPurgaService.DetectarAsync"/>.</summary>
public record ResultadoDiagnosticoPurga(int DocumentosPurgables, int TrabajadoresPurgables)
{
    public int Total => DocumentosPurgables + TrabajadoresPurgables;
}

/// <summary>
/// Encuentra qué datos han cumplido su plazo de retención y levanta una
/// <see cref="SolicitudPurga"/> por cada categoría.
///
/// <b>No destruye nada.</b> Deja una propuesta pendiente de revisión, que es
/// lo que permite avisar antes al tenant para que extraiga sus datos si su
/// política interna exige conservarlos más años (decisión del propietario del
/// producto, 2026-07-31). Quien autoriza y programa la ejecución es una
/// persona, nunca este servicio.
///
/// Trabaja sobre el tenant que tenga resuelto quien lo invoque: el barrido que
/// recorre varios tenants es responsabilidad de quien orquesta, con ámbito
/// explícito por tenant (Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8.4).
/// </summary>
public class DeteccionPurgaService(
    IAsignacionesQueryContext asignacionesContext, IDocumentosQueryContext documentosContext, ITrabajadoresQueryContext trabajadoresContext,
    IConfiguracionQueryContext configuracionContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    ISolicitudPurgaRepository solicitudRepositorio,
    IOptions<RetencionDatosOptions> opciones,
    ITenantActual tenantActual,
    IUnitOfWork unitOfWork)
{
    private readonly RetencionDatosOptions _opciones = opciones.Value;

    /// <summary>
    /// Devuelve cuántas solicitudes ha creado. Idempotente por categoría: si
    /// ya hay una propuesta abierta sin resolver, no crea otra — repetir el
    /// barrido no debe llenar la bandeja de duplicados.
    /// </summary>
    public async Task<int> DetectarAsync(DateOnly hoy, CancellationToken cancellationToken = default)
    {
        // Fallo cerrado: sin tenant resuelto no hay ámbito seguro en el que
        // aplicar IgnoreQueryFilters() más abajo — mismo criterio que el
        // resto de la cadena de resolución de tenant.
        if (tenantActual.TenantId is not { } tenantId) return 0;

        var creadas = 0;

        if (await DetectarDocumentosAsync(tenantId, hoy, cancellationToken)) creadas++;
        if (await DetectarTrabajadoresAsync(tenantId, hoy, cancellationToken)) creadas++;

        if (creadas > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);

        return creadas;
    }

    /// <summary>
    /// Cuenta lo purgable por categoría sin crear ninguna <see cref="SolicitudPurga"/>
    /// — el modo diagnóstico que DEC-35 exige cuando no hay política de
    /// retención aprobada (<c>RetencionDatos:Activa=false</c>): sin política
    /// no se autoriza a proponer nada ejecutable, pero sí a ver qué habría.
    /// Por eso, a diferencia de <see cref="DetectarAsync"/>, no consulta
    /// <see cref="ISolicitudPurgaRepository.ExisteAbiertaAsync"/> (no hay
    /// duplicado posible de algo que nunca se crea) ni escribe nada.
    /// </summary>
    public async Task<ResultadoDiagnosticoPurga> DiagnosticarAsync(DateOnly hoy, CancellationToken cancellationToken = default)
    {
        if (tenantActual.TenantId is not { } tenantId) return new ResultadoDiagnosticoPurga(0, 0);

        var documentos = await (await DocumentosPurgablesAsync(tenantId, hoy, cancellationToken)).CountAsync(cancellationToken);

        var trabajadores = _opciones.AniosRetencionTrabajadores is { } anios
            ? await ContarTrabajadoresPurgablesAsync(tenantId, hoy.AddYears(-anios), cancellationToken)
            : 0;

        return new ResultadoDiagnosticoPurga(documentos, trabajadores);
    }

    private async Task<bool> DetectarDocumentosAsync(Guid tenantId, DateOnly hoy, CancellationToken cancellationToken)
    {
        if (await solicitudRepositorio.ExisteAbiertaAsync(TipoDatoPurgable.Documentos, cancellationToken))
            return false;

        // Solo los Ids de los candidatos, no el histórico: la solicitud guarda la lista exacta de lo propuesto (R4), y
        // la ejecución purga esa lista y nada más, aunque después cambie un plazo o se sustituya otra versión.
        var candidatos = await (await DocumentosPurgablesAsync(tenantId, hoy, cancellationToken)).ToListAsync(cancellationToken);

        if (candidatos.Count == 0) return false;

        // Informativa: el corte más reciente que se aplicó, el del plazo más corto entre los propuestos.
        var (solicitud, propuestos) = SolicitudPurga.DeDocumentos(
            candidatos.Select(c => c.DocumentoId), hoy.AddYears(-candidatos.Min(c => c.Anios)));
        solicitudRepositorio.Agregar(solicitud);
        solicitudRepositorio.AgregarDocumentosPropuestos(propuestos);
        return true;
    }

    /// <summary>
    /// Los Documentos con el plazo cumplido (<see cref="CriterioPurgaDocumentos"/>): plazo del tipo ?? plazo del
    /// Tenant propietario (5 años si no tiene fila de configuración, R2), contado desde el primero entre el evento
    /// propio del Documento, su sustitución (R3) y el cese del Trabajador, si es suyo. El filtro lo resuelve SQL,
    /// igual que en el listado de Documentos: traer todo el histórico a memoria para decidir qué purgar sería justo el problema que se corrigió allí.
    ///
    /// IgnoreQueryFilters() + Where(TenantId) explícito (revisión
    /// deliberada, ver CLAUDE.md): el filtro global oculta también las
    /// filas EstaEliminado, así que un Documento borrado lógicamente
    /// nunca entraba en detección — hallazgo P0-3 de
    /// Project-Hydra-Negocio/MATURITY_REVIEW.md. Se reemplaza el filtro completo
    /// (tenant + soft-delete) por uno que solo exige el tenant, para
    /// ver también lo soft-deleted sin dejar de acotar al tenant actual.
    ///
    /// AnonimizadoEnUtc y no EstaAnonimizado: la segunda es calculada y EF
    /// no la traduce a SQL, así que filtrar por ella traería el histórico
    /// entero a memoria.
    ///
    /// Los tipos de documento no tienen borrado lógico: basta su filtro de Tenant, con el TenantId repetido a mano.
    /// </summary>
    private async Task<IQueryable<CandidatoPurgaDocumento>> DocumentosPurgablesAsync(
        Guid tenantId, DateOnly hoy, CancellationToken cancellationToken)
    {
        var aniosTenant = await CriterioPurgaDocumentos.PlazoDelTenantAsync(
            configuracionContext.ParametrosSistema, tenantId, cancellationToken);

        var documentos = documentosContext.Documentos
            .IgnoreQueryFilters()
            .Where(d => d.TenantId == tenantId)
            .Where(d => d.AnonimizadoEnUtc == null);

        return CriterioPurgaDocumentos.Candidatos(
            documentos, tiposDocumentoContext.TiposDocumento.Where(t => t.TenantId == tenantId),
            trabajadoresContext.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == tenantId),
            asignacionesContext.Asignaciones.Where(a => a.TenantId == tenantId), aniosTenant, hoy);
    }

    private async Task<bool> DetectarTrabajadoresAsync(Guid tenantId, DateOnly hoy, CancellationToken cancellationToken)
    {
        // Null desactiva esta categoría sin tocar la de documentos: la
        // retención del Trabajador afecta a datos de salud y puede querer
        // separarse tras revisión legal.
        if (_opciones.AniosRetencionTrabajadores is not { } anios) return false;

        if (await solicitudRepositorio.ExisteAbiertaAsync(TipoDatoPurgable.TrabajadoresDadosDeBaja, cancellationToken))
            return false;

        var limite = hoy.AddYears(-anios);
        var candidatos = await ContarTrabajadoresPurgablesAsync(tenantId, limite, cancellationToken);

        if (candidatos == 0) return false;

        solicitudRepositorio.Agregar(
            new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, candidatos, limite));

        return true;
    }

    /// <summary>
    /// Mismo criterio que en Documentos: IgnoreQueryFilters() + Where(TenantId)
    /// explícito para alcanzar también a los Trabajadores dados de baja
    /// (soft-delete) — son justamente el caso que esta categoría existe
    /// para cubrir (P0-3 de Project-Hydra-Negocio/MATURITY_REVIEW.md). Las
    /// subconsultas sobre Asignaciones no necesitan el mismo tratamiento:
    /// Asignacion no tiene soft-delete y su filtro de tenant normal ya es
    /// el correcto.
    ///
    /// Con subconsultas y no con un 'let': EF no traduce un IQueryable
    /// proyectado, y dejarlo así traería todas las asignaciones a memoria.
    /// </summary>
    private Task<int> ContarTrabajadoresPurgablesAsync(Guid tenantId, DateOnly limite, CancellationToken cancellationToken) =>
        trabajadoresContext.Trabajadores
            .IgnoreQueryFilters()
            .Where(t => t.TenantId == tenantId)
            .Where(t => t.AnonimizadoEnUtc == null)
            .Where(t => asignacionesContext.Asignaciones.Any(a => a.TrabajadorId == t.Id))
            .Where(t => !asignacionesContext.Asignaciones.Any(a => a.TrabajadorId == t.Id && a.FechaBaja == null))
            .Where(t => asignacionesContext.Asignaciones
                .Where(a => a.TrabajadorId == t.Id)
                .Max(a => a.FechaBaja) <= limite)
            .CountAsync(cancellationToken);
}
