using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Asignar Trabajadores del Tenant TEC a un contrato de acceso, con un solo criterio para el singular
/// (<c>AsignarTrabajadorContratoAccesoCommand</c>) y el lote (<c>AsignarTrabajadoresContratoAccesoCommand</c>): la autoridad
/// la comprueba antes cada handler (<see cref="AutoridadDecisionTenantTec"/>) y se repite al final, antes de confirmar. Lo demás va
/// en este orden:
/// <list type="number">
/// <item>el contrato, visible para el Tenant TEC del contexto (<see cref="ILectorContratosVinculadosTec"/>) y nunca del propio
/// Tenant; si no, el mismo error para «no existe» y «no es tuyo»;</item>
/// <item>su Centro actual: una asignación a otro Centro nunca daría lectura;</item>
/// <item>que hoy admita asignaciones (<see cref="ILectorContratosVinculadosTec.ContratoAdmiteAsignacionesAsync"/>): Participación
/// Activa del Tenant TEC y contrato Pendiente de confirmar, Activo o Suspendido sin cierre real, aunque no haya empezado;</item>
/// <item>con los Trabajadores bloqueados (<see cref="IBloqueoTrabajadoresAsignables"/>) y releídos después del bloqueo: del
/// Tenant TEC activo (además del filtro global, la RLS y la FK compuesta), no eliminados ni anonimizados, y sin una asignación
/// vigente al contrato;</item>
/// <item>que quepan en los límites de Trabajadores del contrato, el de la Empresa contratista y el de cada subcontratista
/// (<see cref="ILectorContratosVinculadosTec.LimitesSuperadosAsync"/>); si no caben todos, no se asigna ninguno;</item>
/// <item>todas o ninguna, con un solo guardado dentro de la misma transacción. El índice único filtrado (una vigente y no
/// Rechazada por contrato y Trabajador) cierra la carrera entre dos asignaciones, y la transacción la deshace entera.</item>
/// </list>
/// Sin recorte por cartera: solo el Administrador, cuyo alcance es el Tenant entero.
/// </summary>
internal static class AsignacionTrabajadoresTec
{
    public static async Task<Result<IReadOnlyList<Guid>>> AsignarAsync(
        Guid autorId,
        Func<CancellationToken, Task<Result<Guid>>> comprobarAutoridadAsync,
        Guid tenantPropio,
        Guid contratoAccesoId,
        Guid centroId,
        IReadOnlyList<Guid> trabajadorIds,
        ILectorContratosVinculadosTec contratosVinculados,
        ITrabajadoresQueryContext trabajadoresContext,
        IDecisionesTenantTecRepository repositorio,
        IUnitOfWork unitOfWork,
        IDescarteCambiosPendientes descarteCambios,
        IBloqueoTrabajadoresAsignables bloqueo,
        TimeProvider reloj,
        CancellationToken cancellationToken)
    {
        var contrato = (await contratosVinculados.ContratosVinculadosAsync(cancellationToken))
            .FirstOrDefault(c => c.ContratoAccesoId == contratoAccesoId);
        if (contrato is null || contrato.TenantTceId == tenantPropio)
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.ContratoNoEncontrado);
        if (contrato.CentroId != centroId)
            return Result.Fallo<IReadOnlyList<Guid>>(DecisionesTenantTecErrores.CentroNoEsDelContrato);

        IReadOnlyList<Guid> asignadas = [];
        var resultado = await bloqueo.EjecutarConTrabajadoresBloqueadosAsync(trabajadorIds, async ct =>
        {
            // Hallazgo 1 de Codex (PR #483): el vínculo no basta. Hace falta una Participación Activa del Tenant TEC y un
            // contrato no terminal (app_inbound_tec_participacion_asignable), sin exigir que haya empezado. Va dentro de la
            // transacción del guardado, antes del INSERT y en cada intento, porque la función toma FOR SHARE de este contrato y de
            // las Participaciones Activas del Tenant TEC en él, en el mismo statement que lee, hasta el COMMIT (rondas 2 y 3 de la
            // PR #483): una finalización, una suspensión o una retirada de esas filas espera a esta transacción o, si confirmó
            // antes, ya se ve aquí. Residuales declarados en la migración AnadeParticipacionAsignableContratosTec: la línea
            // Inbound del Tenant TCE no se bloquea, y la decisión del Tenant TCE sobre este contrato espera a esta transacción.
            // Además serializa las asignaciones del mismo contrato con un candado de transacción (ronda 3 de Codex): un segundo
            // lote espera aquí al COMMIT del primero y, al releer después, ve sus asignaciones; no llegan los dos al índice único.
            if (!await contratosVinculados.ContratoAdmiteAsignacionesAsync(contratoAccesoId, ct))
                return Result.Fallo(DecisionesTenantTecErrores.ContratoNoAdmiteAsignaciones);

            var pedidos = trabajadorIds.ToList();
            var validos = await trabajadoresContext.Trabajadores
                .Where(t => pedidos.Contains(t.Id) && t.TenantId == tenantPropio && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
                .Select(t => t.Id)
                .ToListAsync(ct);
            if (validos.Distinct().Count() != pedidos.Distinct().Count())
                return Result.Fallo(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado);

            foreach (var trabajadorId in pedidos)
            {
                if (await repositorio.ObtenerAsignacionVigenteAsync(contratoAccesoId, trabajadorId, ct) is not null)
                    return Result.Fallo(DecisionesTenantTecErrores.YaAsignado);
            }

            // El límite impide asignar, no dar de alta al Trabajador (Chris, 2026-12-23). Bajo el candado del contrato, tomado
            // arriba: de dos asignaciones a la vez para la última plaza, la segunda ya cuenta la primera.
            var superados = await contratosVinculados.LimitesSuperadosAsync(contratoAccesoId, pedidos, ct);
            if (superados.Count > 0)
                return Result.Fallo(DecisionesTenantTecErrores.LimiteAlcanzado(superados[0].DeSubcontratista));

            var ahora = reloj.GetUtcNow().UtcDateTime;
            var asignaciones = new List<AsignacionTrabajadorContratoAcceso>(pedidos.Count);
            try
            {
                foreach (var trabajadorId in pedidos)
                {
                    asignaciones.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                        contrato.TenantTceId, contrato.ContratoAccesoId, contrato.CentroId, trabajadorId, autorId, ahora));
                }
            }
            catch (ArgumentException ex)
            {
                return Result.Fallo(DecisionesTenantTecErrores.Invalido(ex.Message));
            }

            foreach (var asignacion in asignaciones)
                repositorio.AgregarAsignacion(asignacion);

            try
            {
                await unitOfWork.SaveChangesAsync(ct);
            }
            catch (DbUpdateException excepcion) when (ConsentimientoLecturaErrores.EsCarrera(excepcion))
            {
                // Otra asignación del mismo Trabajador a la vez: el índice deja pasar una y esta tanda no guarda ninguna (el
                // fallo deshace la transacción; el descarte vacía además el contexto si la transacción era de fuera).
                descarteCambios.DescartarCambiosPendientes();
                return Result.Fallo(DecisionesTenantTecErrores.YaAsignado);
            }

            // Se pudo esperar por los Trabajadores, el contrato o cada asignación, y mientras tanto la cuenta pudo perder el rol o desactivarse.
            // El fallo deshace la transacción.
            var autoridadAlConfirmar = await comprobarAutoridadAsync(ct);
            if (autoridadAlConfirmar.EsFallido)
            {
                descarteCambios.DescartarCambiosPendientes();
                return Result.Fallo(autoridadAlConfirmar.Error);
            }

            asignadas = asignaciones.Select(a => a.Id).ToList();
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido ? Result.Fallo<IReadOnlyList<Guid>>(resultado.Error) : Result.Exito(asignadas);
    }
}
