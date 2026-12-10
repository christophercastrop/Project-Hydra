using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.AccesoFisico;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Credenciales;

/// <summary>
/// La credencial de un Trabajador tal como la ve el Gestor CAE del Tenant TCE: la Emitida o, si no hay, la última Revocada o
/// Caducada. Sin el nombre ni el documento de la instantánea del carné: el nombre de la fila sale de las evidencias.
/// </summary>
/// <param name="Version">
/// La versión de la credencial que se ve: regenerar y revocar la devuelven (<c>VersionEsperada</c>) para no actuar sobre una
/// serie que el actor no vio.
/// </param>
public record CredencialResumenDto(
    Guid Id, EstadoCredencialAcceso Estado, int Serie, DateTime EmitidaEnUtc, DateTime? RevocadaEnUtc,
    MotivoRevocacionCredencial? Motivo, DateTime? CaducadaEnUtc, Guid Version);

/// <param name="TenantOrigenId">El Tenant TEC del Trabajador (procedencia, sin FK), el que piden los comandos de la credencial.</param>
/// <param name="TieneDocumentoValidado">Tiene alguna evidencia Aceptada en este contrato: sin ella no es acreditable y no se le emite.</param>
/// <param name="AccesoHoy">
/// Su estado de «Aptos hoy» en el Centro del contrato, con la misma evaluación (<c>EvaluadorAptitudInbound</c>); nulo si hoy
/// no cuenta en este contrato. Sin <see cref="CapacidadInbound.ValidarInbound"/>, «en tolerancia» sale como apto, igual
/// que en la proyección restringida de «Aptos hoy».
/// </param>
public record TrabajadorCredencialDto(
    Guid TenantOrigenId, Guid TrabajadorOrigenId, string Nombre, bool TieneDocumentoValidado, EstadoAptitudInbound? AccesoHoy,
    CredencialResumenDto? Credencial);

/// <param name="PuedeGestionar">El actor tiene <see cref="CapacidadInbound.GestionarInbound"/>: emitir, regenerar y revocar.</param>
public record CredencialesContratoDto(bool PuedeGestionar, DateTime LeidoEnUtc, IReadOnlyList<TrabajadorCredencialDto> Trabajadores);

/// <summary>Los Trabajadores de un contrato de acceso con su credencial (pantallas de credenciales del Gestor CAE).</summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCredencialesContratoAccesoQuery(Guid ContratoAccesoId) : IRequest<CredencialesContratoDto?>;

/// <summary>
/// <b>Autorización.</b> <see cref="CapacidadInbound.LeerInbound"/>, actor del lado de gestión (un usuario de portal no), y el
/// contrato dentro de la Asignación de Cartera (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>) con su Centro visible. Sin
/// la capacidad, fuera del lado de gestión, con un contrato que no existe o que no se ve: <c>null</c>, la misma respuesta para
/// todo, sin oráculo de qué contratos hay. Lee contratos, evidencias y credenciales del Tenant TCE y usa la proyección acotada
/// de asignaciones individuales de «Aptos hoy».
///
/// <para>
/// <b>Qué Trabajadores.</b> Los que tienen alguna evidencia de Trabajador en el contrato, uno por Tenant TEC y Trabajador, con
/// el nombre de su evidencia Aceptada más reciente (la de <c>SujetoAcreditable</c>) o, si no tiene ninguna Aceptada, de la más
/// reciente. La credencial es una por Trabajador y Tenant TCE (M8) y vale en todos los Centros de la organización (decisión n.º 6
/// de Chris del 2026-12-05): esta lectura no devuelve Centros, y no amplía la cartera.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Un Trabajador asignado al contrato sin ninguna evidencia no sale (ver el atajo). (2) El puesto no
/// sale: es un dato del Tenant TEC que la evidencia no copia. (3) <see cref="TrabajadorCredencialDto.TieneDocumentoValidado"/> no
/// dice si la emisión pasará: además hacen falta el contrato de acceso activo y una asignación individual confirmada y
/// vigente (como en <c>SujetoAcreditable</c>).
/// </para>
/// </summary>
public class ObtenerCredencialesContratoAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    ICredencialAccesoRepository credenciales,
    IAlcanceDatosService alcanceDatos,
    TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerCredencialesContratoAccesoQuery, CredencialesContratoDto?>
{
    public async Task<CredencialesContratoDto?> Handle(ObtenerCredencialesContratoAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.Id == request.ContratoAccesoId)
            .Select(c => new { c.Id, c.CentroId, c.ClienteEmpresarialId })
            .FirstOrDefaultAsync(cancellationToken);
        if (contrato is null
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(contrato.CentroId, cancellationToken))
            return null;

        var puedeGestionar = await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken);
        var completa = await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken);

        // Las evidencias dan las filas y permiten consultar credenciales ya emitidas tras perder una asignación individual.
        // La aptitud actual de esas filas sale del evaluador compartido.
        var delContrato = evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => e.ContratoAccesoId == contrato.Id && e.TrabajadorOrigenId != null);
        // Solo una evidencia Aceptada acredita: la regla de EvidenciasInboundProyeccion.AceptadaEnConsulta, la misma de
        // SujetoAcreditable, sin repetirla aquí.
        var aceptadas = (await delContrato.Where(EvidenciasInboundProyeccion.AceptadaEnConsulta).Select(e => e.Id)
            .ToListAsync(cancellationToken)).ToHashSet();
        var evidencias = (await delContrato
                .Select(e => new
                {
                    e.Id,
                    e.TenantOrigenId,
                    TrabajadorOrigenId = e.TrabajadorOrigenId!.Value,
                    e.SujetoNombre,
                    e.ValidadaEnUtc,
                    e.CreadoEnUtc,
                })
                .ToListAsync(cancellationToken))
            // Tipo anónimo (referencia) y no tupla: la identidad de abajo usa FirstOrDefault() ?? ….
            .Select(e => new
            {
                e.Id,
                e.TenantOrigenId,
                e.TrabajadorOrigenId,
                e.SujetoNombre,
                e.ValidadaEnUtc,
                e.CreadoEnUtc,
                Aceptada = aceptadas.Contains(e.Id),
            })
            .ToList();
        if (evidencias.Count == 0)
            return new CredencialesContratoDto(puedeGestionar, reloj.GetUtcNow().UtcDateTime, []);

        var trabajadorIds = evidencias.Select(e => e.TrabajadorOrigenId).Distinct().ToList();
        var porTrabajador = (await credenciales.ListarDeLosTrabajadoresAsync(trabajadorIds, cancellationToken))
            .ToLookup(c => (c.TenantOrigenId, c.TrabajadorOrigenId));

        // La misma evaluación que «Aptos hoy» del Centro, con el alcance del actor: no hay una segunda resolución.
        var evaluacion = await new EvaluadorAptitudInbound(contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos)
            .EvaluarAsync(contrato.CentroId, null, cancellationToken);
        var aptitud = evaluacion.Trabajadores.ToDictionary(t => t.Dto.TrabajadorId, t => t.Dto.Estado);

        var trabajadores = evidencias
            .GroupBy(e => (e.TenantOrigenId, e.TrabajadorOrigenId))
            .Select(g =>
            {
                var identidad = g.Where(e => e.Aceptada).OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id).FirstOrDefault()
                                ?? g.OrderByDescending(e => e.CreadoEnUtc).ThenBy(e => e.Id).First();
                EstadoAptitudInbound? accesoHoy =
                    evaluacion.Identidades.TryGetValue((g.Key.TrabajadorOrigenId, contrato.Id), out var identidadEvaluada)
                    && identidadEvaluada.TenantOrigenId == g.Key.TenantOrigenId
                    && aptitud.TryGetValue(g.Key.TrabajadorOrigenId, out var estado)
                    ? completa || estado == EstadoAptitudInbound.NoApto ? estado : EstadoAptitudInbound.Apto
                    : null;
                return new TrabajadorCredencialDto(
                    g.Key.TenantOrigenId, g.Key.TrabajadorOrigenId, identidad.SujetoNombre, g.Any(e => e.Aceptada), accesoHoy,
                    Resumen(porTrabajador[g.Key]));
            })
            .OrderBy(t => t.Nombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(t => t.TrabajadorOrigenId)
            .ToList();

        return new CredencialesContratoDto(puedeGestionar, reloj.GetUtcNow().UtcDateTime, trabajadores);
    }

    /// <summary>La Emitida (una como mucho, por el índice único parcial) o, si no hay, la más reciente de las demás.</summary>
    private static CredencialResumenDto? Resumen(IEnumerable<CredencialAcceso> delTrabajador)
    {
        var elegida = delTrabajador
            .OrderByDescending(c => c.Estado == EstadoCredencialAcceso.Emitida)
            .ThenByDescending(c => c.EmitidaEnUtc).ThenByDescending(c => c.Serie).ThenBy(c => c.Id)
            .FirstOrDefault();
        return elegida is null
            ? null
            : new CredencialResumenDto(
                elegida.Id, elegida.Estado, elegida.Serie, elegida.EmitidaEnUtc, elegida.RevocadaEnUtc, elegida.MotivoRevocacion,
                elegida.CaducadaEnUtc, elegida.Version);
    }
}
