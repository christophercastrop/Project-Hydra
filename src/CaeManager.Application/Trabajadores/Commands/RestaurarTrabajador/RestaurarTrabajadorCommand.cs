using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador;

/// <summary>
/// Fase D ("Deshacer al eliminar") — ver RestaurarClienteCommand para el razonamiento completo del IgnoreQueryFilters()+TenantId.
/// Los módulos en los que el Trabajador vuelve a contar pueden impedirlo (<see cref="IReglaAlRestaurarTrabajador"/>).
/// </summary>
[AreaDelEncargo("Trabajadores")]
public record RestaurarTrabajadorCommand(Guid Id) : ICommand;

public class RestaurarTrabajadorCommandHandler(
    ITrabajadoresQueryContext trabajadoresContext, ITenantActual tenantActual,
    IAlcanceDatosService alcanceDatos, ICatalogoTrabajadoresEmpresaRepository catalogo, IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion, IEnumerable<IReglaAlRestaurarTrabajador> reglas)
    : IRequestHandler<RestaurarTrabajadorCommand, Result>
{
    public Task<Result> Handle(RestaurarTrabajadorCommand request, CancellationToken cancellationToken) =>
        // Devuelve el acceso en portería: si otra persona lo elimina entre medias, no se restaura otra vez.
        transaccion.EjecutarConcesionAsync(ct => RestaurarAsync(request, ct), cancellationToken);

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

        foreach (var regla in reglas)
        {
            var permitido = await regla.ComprobarAsync(trabajador.Id, cancellationToken);
            if (permitido.EsFallido)
                return permitido;
        }

        return Result.Exito();
    }
}
