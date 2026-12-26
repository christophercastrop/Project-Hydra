using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo;

/// <summary>
/// «Deshacer» de <c>EliminarVehiculoCommand</c> y de su lote — ver RestaurarClienteCommand para el
/// razonamiento completo del IgnoreQueryFilters()+TenantId. La baja solo marca el Vehículo: sus
/// documentos no se tocan, así que restaurarlo lo devuelve entero, con la Empresa o Subcontrata que tenía.
/// Si esa Empresa está dada de baja, hay que restaurarla antes: una Empresa eliminada no tiene Vehículos activos
/// (<see cref="BajaDeEmpresa"/>), y por eso se comprueba y se guarda bajo el mismo candado que su baja.
/// </summary>
[AreaDelEncargo("Vehiculos")]
public record RestaurarVehiculoCommand(Guid Id) : ICommand;

public class RestaurarVehiculoCommandHandler(
    IVehiculosQueryContext vehiculosContext, ITenantActual tenantActual,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, IEmpresasQueryContext empresasContext,
    ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<RestaurarVehiculoCommand, Result>
{
    public Task<Result> Handle(RestaurarVehiculoCommand request, CancellationToken cancellationToken) =>
        empresaPropia.SerializarAsync(ct =>
        {
            invalidadorAlcance.Invalidar();
            return RestaurarAsync(request, ct);
        }, cancellationToken);

    private async Task<Result> RestaurarAsync(RestaurarVehiculoCommand request, CancellationToken cancellationToken)
    {
        var vehiculo = await vehiculosContext.Vehiculos
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(v => v.Id == request.Id && v.TenantId == tenantActual.TenantId, cancellationToken);

        if (vehiculo is null || !vehiculo.EstaEliminado)
            return Result.Fallo(Error.Crear("Vehiculo.NoEncontrado", "No encontramos este vehículo eliminado."));

        // Misma autoridad que la baja, sobre las coordenadas del Vehículo eliminado.
        if (!await alcanceDatos.VehiculoEliminadoVisibleAsync(vehiculo.EmpresaId, vehiculo.SubcontrataId, cancellationToken))
            return Result.Fallo(Error.Crear("Vehiculo.NoEncontrado", "No encontramos este vehículo eliminado."));

        var empleadorId = vehiculo.EmpresaId ?? vehiculo.SubcontrataId;
        if (!await empresasContext.Empresas.AnyAsync(e => e.Id == empleadorId, cancellationToken))
            return Result.Fallo(Error.Crear(
                "Vehiculo.EmpresaEliminada",
                "La empresa de este vehículo también está eliminada. Restaura primero la empresa y después el vehículo."));

        vehiculo.Restaurar();
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
