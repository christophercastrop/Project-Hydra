using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador;

/// <summary>
/// Fase D ("Deshacer al eliminar") — ver RestaurarClienteCommand para el razonamiento completo del IgnoreQueryFilters()+TenantId.
/// Un Trabajador eliminado no ocupa plaza en los contratos de acceso a los que sigue asignado. Al volver la ocupa otra vez, así
/// que no se restaura si con él se supera el límite de alguno.
/// </summary>
[AreaDelEncargo("Trabajadores")]
public record RestaurarTrabajadorCommand(Guid Id) : ICommand;

public class RestaurarTrabajadorCommandHandler(
    ITrabajadoresQueryContext trabajadoresContext, ITenantActual tenantActual,
    IAlcanceDatosService alcanceDatos, ICatalogoTrabajadoresEmpresaRepository catalogo, IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion, IConsentimientoLecturaQueryContext asignaciones, ILectorContratosVinculadosTec contratosVinculados)
    : IRequestHandler<RestaurarTrabajadorCommand, Result>
{
    private static readonly Error SinPlaza = Error.Crear("Trabajador.SinPlazaAlRestaurar",
        "No se puede restaurar este Trabajador: sigue asignado a un contrato de acceso que ya ha llegado a su límite. Retira antes a otro Trabajador de ese contrato.");

    public Task<Result> Handle(RestaurarTrabajadorCommand request, CancellationToken cancellationToken) =>
        transaccion.EjecutarAsync(ct => RestaurarAsync(request, ct), cancellationToken);

    private async Task<Result> RestaurarAsync(RestaurarTrabajadorCommand request, CancellationToken cancellationToken)
    {
        var trabajador = await trabajadoresContext.Trabajadores
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == request.Id && t.TenantId == tenantActual.TenantId, cancellationToken);

        if (trabajador is null || !trabajador.EstaEliminado)
            return Result.Fallo(Error.Crear("Trabajador.NoEncontrado", "No encontramos este trabajador eliminado."));

        // El borrado alcanza a todos los Trabajadores si el ámbito efectivo cubre el Tenant entero.
        // Con ámbito acotado se comprueba la Empresa empleadora persistida (auditoría Módulo 5,
        // hallazgo crítico 8/9), porque TrabajadorVisibleAsync excluye al Trabajador eliminado.
        if (!await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken)
            && !await TrabajadorAutorizacion.EmpleadorVisibleAsync(
                trabajador.EmpresaId, trabajador.SubcontrataId, alcanceDatos, cancellationToken))
            return Result.Fallo(Error.Crear("Trabajador.NoEncontrado", "No encontramos este trabajador eliminado."));

        trabajador.Restaurar();

        // Eliminar una Delegación o un Oficio solo cuenta a los Trabajadores vivos: si se eliminó mientras este lo
        // estaba, vuelve sin él en vez de quedar apuntando a una fila eliminada. Los repositorios filtran lo eliminado.
        var delegacionEliminada = trabajador.DelegacionEmpresaId is { } delegacionId
                                  && await catalogo.ObtenerDelegacionEmpresaAsync(delegacionId, cancellationToken) is null;
        var oficioEliminado = trabajador.OficioEmpresaId is { } oficioId
                              && await catalogo.ObtenerOficioAsync(oficioId, cancellationToken) is null;
        trabajador.QuitarCatalogoEliminado(delegacionEliminada, oficioEliminado);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Ya restaurado y antes de confirmar: el recuento del límite no cuenta a los eliminados. Un contrato que hoy no admite
        // asignaciones no tiene plazas que repartir. Preguntarlo toma el candado del contrato, como al asignar.
        var contratoIds = await asignaciones.AsignacionesTrabajadorContratoAcceso
            .Where(a => a.TrabajadorId == trabajador.Id && a.RetiradaEnUtc == null && a.Estado != EstadoAsignacionTrabajadorContrato.Rechazada)
            .Select(a => a.ContratoAccesoId).Distinct().OrderBy(id => id)
            .ToListAsync(cancellationToken);
        foreach (var contratoId in contratoIds)
        {
            if (await contratosVinculados.ContratoAdmiteAsignacionesAsync(contratoId, cancellationToken)
                && (await contratosVinculados.LimitesSuperadosAsync(contratoId, [trabajador.Id], cancellationToken)).Count > 0)
                return Result.Fallo(SinPlaza);
        }

        return Result.Exito();
    }
}
