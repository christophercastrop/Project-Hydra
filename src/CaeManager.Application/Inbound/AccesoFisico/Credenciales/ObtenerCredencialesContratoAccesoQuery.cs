using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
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
/// <param name="TieneDocumentoValidado">Tiene alguna evidencia Aceptada en este contrato.</param>
/// <param name="PuedeEmitir">Sin credencial Emitida, con GestionarInbound, evidencia Aceptada en este contrato y un contrato
/// que la sostiene en la Asignación de Cartera con su Centro de Trabajo vigente. La evidencia elegida debe coincidir con la ficha del Trabajador.</param>
/// <param name="AccesoHoy">
/// Su estado de «Aptos hoy» en el Centro del contrato, con la misma evaluación (<c>EvaluadorAptitudInbound</c>); nulo si hoy
/// no cuenta en este contrato o si su Centro de Trabajo está dado de baja. Sin <see cref="CapacidadInbound.ValidarInbound"/>,
/// «en tolerancia» sale como apto, igual que en la proyección restringida de «Aptos hoy».
/// </param>
/// <param name="PuedeRegenerar">
/// La credencial está Emitida, el actor tiene <see cref="CapacidadInbound.GestionarInbound"/> y todos los contratos
/// de acceso que la sostienen están en su Asignación de Cartera, con al menos un Centro de Trabajo vigente (A-4).
/// La evidencia elegida debe coincidir con el documento de la ficha del Trabajador.
/// </param>
/// <param name="PuedeRevocar">Aplica la regla de revocación de <c>SujetoAcreditable.AccionesAsync</c> incluso si cambió el documento.</param>
/// <param name="RequiereReemision">Solo se indica a quien tiene <see cref="CapacidadInbound.GestionarInbound"/>.</param>
/// <param name="FaltaValidarDocumento">La emisión o regeneración requiere antes validar una evidencia con el documento actual.</param>
public record TrabajadorCredencialDto(
    Guid TenantOrigenId, Guid TrabajadorOrigenId, string Nombre, bool TieneDocumentoValidado, EstadoAptitudInbound? AccesoHoy,
    CredencialResumenDto? Credencial, bool PuedeEmitir, bool PuedeRegenerar, bool PuedeRevocar,
    bool RequiereReemision = false, bool FaltaValidarDocumento = false)
{
    /// <summary>El Gestor CAE puede revisar el fin de la relación. Confirmar con el contrato de origen y la versión vista.</summary>
    public bool RevisarRevocacionPorFin { get; init; }
}

/// <param name="PuedeGestionar">El actor tiene <see cref="CapacidadInbound.GestionarInbound"/>: emitir, regenerar y revocar.</param>
public record CredencialesContratoDto(bool PuedeGestionar, DateTime LeidoEnUtc, IReadOnlyList<TrabajadorCredencialDto> Trabajadores);

/// <summary>Los Trabajadores de un contrato de acceso con su credencial (pantallas de credenciales del Gestor CAE).</summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerCredencialesContratoAccesoQuery(Guid ContratoAccesoId) : IRequest<CredencialesContratoDto?>;

/// <summary>
/// <b>Autorización.</b> <see cref="CapacidadInbound.LeerInbound"/>, actor del lado de gestión (un usuario de portal no), y el
/// contrato dentro de la Asignación de Cartera (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>) con su Centro visible o dado
/// de baja (<see cref="ContratoAccesoAutorizacion.CentroVisibleODeBajaAsync"/>): el carné sigue en manos del Trabajador y hay que poder
/// revocarlo. Con el Centro de baja, solo revocar: ni emitir, ni regenerar, ni acceso de hoy. Sin
/// la capacidad, fuera del lado de gestión, con un contrato que no existe o que no se ve: <c>null</c>, la misma respuesta para
/// todo, sin oráculo de qué contratos hay. Lee contratos, evidencias y credenciales del Tenant TCE y usa la proyección acotada
/// de asignaciones individuales de «Aptos hoy».
///
/// <para>
/// <b>Qué Trabajadores.</b> Los que tienen alguna evidencia de Trabajador en el contrato, uno por Tenant TEC y Trabajador, con
/// el nombre de su evidencia Aceptada más reciente en ese contrato o, si no tiene ninguna Aceptada, de la más
/// reciente. La credencial es una por Trabajador y Tenant TCE (M8) y vale en todos los Centros de la organización (decisión n.º 6
/// de Chris del 2026-12-05): esta lectura no devuelve Centros, y no amplía la cartera.
/// </para>
///
/// <para>
/// <b>Acciones por fila.</b> La credencial se busca por Trabajador y no por contrato, así que la fila puede enseñar una credencial
/// que sostiene un contrato de otra Asignación de Cartera. <see cref="TrabajadorCredencialDto.PuedeEmitir"/>,
/// <see cref="TrabajadorCredencialDto.PuedeRegenerar"/> y
/// <see cref="TrabajadorCredencialDto.PuedeRevocar"/> no ofrecen nada que el Command rechazaría, con la misma regla
/// (<c>SujetoAcreditable.AccionesAsync</c>, hallazgo R4-01). <see cref="TrabajadorCredencialDto.PuedeEmitir"/> es algo más estricto que
/// el Command: además exige una evidencia Aceptada en este contrato. El carné usa la última Aceptada que coincide
/// con la ficha entre todos los contratos visibles que permiten emitir.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Un Trabajador asignado al contrato sin ninguna evidencia no sale (ver el atajo). (2) El puesto no
/// sale: es un dato del Tenant TEC que la evidencia no copia.
/// </para>
/// </summary>
public class ObtenerCredencialesContratoAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    ICredencialAccesoRepository credenciales,
    IAlcanceDatosService alcanceDatos,
    IInvalidadorAlcance invalidadorAlcance,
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

        var puedeGestionar = await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken);
        var completa = await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken);

        // Una sola foto para la pantalla entera: el carné que se enseña y las acciones que se ofrecen sobre él son del mismo
        // momento. La instantánea que abre AccionesAsync queda anidada en esta.
        return await contratosContext.EnInstantaneaDeLecturaAsync(
            ct => LeerEnLaFotoAsync(request, puedeGestionar, completa, ct), cancellationToken);
    }

    private async Task<CredencialesContratoDto?> LeerEnLaFotoAsync(
        ObtenerCredencialesContratoAccesoQuery request, bool puedeGestionar, bool completa, CancellationToken cancellationToken)
    {
        // Dentro de la foto y en cada intento: el alcance memoizado no llega de fuera ni del intento anterior.
        invalidadorAlcance.Invalidar();
        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.Id == request.ContratoAccesoId)
            .Select(c => new { c.Id, c.CentroId, c.ClienteEmpresarialId })
            .FirstOrDefaultAsync(cancellationToken);
        if (contrato is null
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await ContratoAccesoAutorizacion.CentroVisibleODeBajaAsync(contrato.CentroId, contratosContext, alcanceDatos, cancellationToken))
            return null;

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
        // PostgreSQL selecciona las asignaciones con el día de inicio de esta transacción.
        var dia = await credenciales.DiaDeLaTransaccionAsync(cancellationToken);
        var porTrabajador = (await credenciales.ListarDeLosTrabajadoresAsync(trabajadorIds, cancellationToken))
            .ToLookup(c => (c.TenantOrigenId, c.TrabajadorOrigenId));

        // La misma evaluación que «Aptos hoy» del Centro, con el alcance del actor: no hay una segunda resolución.
        // Con el Centro dado de baja no hay acceso que evaluar; las filas y sus credenciales se siguen viendo.
        var evaluacion = await contratosContext.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, cancellationToken)
            ? await new EvaluadorAptitudInbound(contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos)
                .EvaluarAsync(contrato.CentroId, null, cancellationToken, dia: dia)
            : EvaluacionAptitudCentro.Vacia;
        var aptitud = evaluacion.Trabajadores.ToDictionary(t => t.Dto.TrabajadorId, t => t.Dto.Estado);

        // Después de evaluar: así cuenta también una baja del Centro confirmada durante la lectura.
        var centroVigente = await contratosContext.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, cancellationToken);

        // Para emitir basta un contrato visible. Para regenerar deben ser visibles todos los que la sostienen.
        var sujetos = puedeGestionar
            ? evidencias.Select(e => (e.TenantOrigenId, e.TrabajadorOrigenId)).Distinct().ToList()
            : [];
        var acciones = await SujetoAcreditable.AccionesAsync(sujetos, contratosContext, evidenciasContext, alcanceDatos, invalidadorAlcance, cancellationToken,
            diaDeLaBase: dia);
        var mismoDia = dia == DiaDeNegocio.Hoy();

        var trabajadores = evidencias
            .GroupBy(e => (e.TenantOrigenId, e.TrabajadorOrigenId))
            .Select(g =>
            {
                var resumen = Resumen(porTrabajador[g.Key]);
                var emitida = resumen is { Estado: EstadoCredencialAcceso.Emitida };
                var tieneAceptada = g.Any(e => e.Aceptada);
                var accionesFila = acciones.GetValueOrDefault(g.Key, AccionesCredencial.Ninguna);
                var identidad = g.Where(e => e.Aceptada).OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id).FirstOrDefault()
                                ?? g.OrderByDescending(e => e.CreadoEnUtc).ThenBy(e => e.Id).First();
                EstadoAptitudInbound? accesoHoy =
                    centroVigente && evaluacion.Identidades.TryGetValue((g.Key.TrabajadorOrigenId, contrato.Id), out var identidadEvaluada)
                    && identidadEvaluada.TenantOrigenId == g.Key.TenantOrigenId
                    && aptitud.TryGetValue(g.Key.TrabajadorOrigenId, out var estado)
                    ? completa || estado == EstadoAptitudInbound.NoApto ? estado : EstadoAptitudInbound.Apto
                    : null;
                var puedeEmitir = mismoDia && centroVigente && !emitida && tieneAceptada && accionesFila.Emitir;
                var puedeRegenerar = mismoDia && centroVigente && emitida && accionesFila.Regenerar;
                var faltaValidar = (puedeEmitir || puedeRegenerar) && accionesFila.FaltaValidarDocumento;
                return new TrabajadorCredencialDto(
                    g.Key.TenantOrigenId, g.Key.TrabajadorOrigenId, identidad.SujetoNombre, tieneAceptada, accesoHoy,
                    resumen, PuedeEmitir: puedeEmitir && !faltaValidar, PuedeRegenerar: puedeRegenerar && !faltaValidar,
                    PuedeRevocar: emitida && accionesFila.Revocar, RequiereReemision: puedeGestionar && emitida && accionesFila.RequiereReemision,
                    FaltaValidarDocumento: faltaValidar)
                {
                    RevisarRevocacionPorFin = mismoDia && puedeGestionar && emitida && accionesFila.PermiteRevisarFin(contrato.Id)
                };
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
