using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Un Trabajador eliminado no ocupa plaza en los contratos de acceso a los que sigue asignado. Al volver la ocupa otra vez,
/// así que no se restaura si con él se supera el límite de alguno, también con su Centro de baja: si no, el exceso aparecería al
/// restaurar el Centro. Un contrato terminado o sin Participación Activa no tiene plazas que contar. Preguntar por las plazas
/// toma el candado del contrato, como al asignar.
/// </summary>
public class PlazasAlRestaurarTrabajador(
    IConsentimientoLecturaQueryContext asignaciones, ILectorContratosVinculadosTec contratosVinculados) : IReglaAlRestaurarTrabajador
{
    private static readonly Error SinPlaza = Error.Crear("Trabajador.SinPlazaAlRestaurar",
        "No se puede restaurar este Trabajador: sigue asignado a un contrato de acceso en el que su empresa ya ha llegado a su límite. Retira antes de ese contrato a otro Trabajador de la misma empresa o pide al Cliente de ese contrato que suba el límite; si el contrato está suspendido, antes tiene que reanudarlo.");

    private static readonly Error SinPlazaConCentroDeBaja = Error.Crear("Trabajador.SinPlazaAlRestaurar",
        "No se puede restaurar este Trabajador: sigue asignado a un contrato de acceso en el que su empresa ya ha llegado a su límite, y el Centro de ese contrato está de baja. Retira antes de ese contrato a otro Trabajador de la misma empresa.");

    public async Task<Result> ComprobarAsync(Guid trabajadorId, CancellationToken cancellationToken)
    {
        var contratoIds = await asignaciones.AsignacionesTrabajadorContratoAcceso.SinCierreEfectivo()
            .Where(a => a.TrabajadorId == trabajadorId && a.RetiradaEnUtc == null && a.Estado != EstadoAsignacionTrabajadorContrato.Rechazada)
            .Select(a => a.ContratoAccesoId).Distinct().OrderBy(id => id)
            .ToListAsync(cancellationToken);
        foreach (var contratoId in contratoIds)
        {
            var plazas = await contratosVinculados.PlazasDelContratoAsync(contratoId, cancellationToken);
            if (plazas != PlazasDelContratoTec.NoCuentan
                && (await contratosVinculados.LimitesSuperadosAsync(contratoId, [trabajadorId], cancellationToken)).Count > 0)
                return Result.Fallo(plazas == PlazasDelContratoTec.CuentanConCentroDeBaja ? SinPlazaConCentroDeBaja : SinPlaza);
        }

        return Result.Exito();
    }
}
