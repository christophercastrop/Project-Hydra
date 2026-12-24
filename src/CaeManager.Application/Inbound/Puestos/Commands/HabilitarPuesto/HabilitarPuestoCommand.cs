using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Puestos;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Puestos.Commands.HabilitarPuesto;

/// <summary>
/// Habilita o deshabilita un puesto, del catálogo común o propio, para un Cliente empresarial. Lo guarda en la fila de ese
/// Cliente empresarial: el catálogo, común a todos los Tenants, no cambia.
/// </summary>
/// <param name="VersionHabilitacion">La que se leyó, o nula si no había ninguna guardada.</param>
[AreaDelEncargo("TiposDocumento")]
public record HabilitarPuestoCommand(Guid ClienteEmpresarialId, Guid PuestoId, bool Habilitado, Guid? VersionHabilitacion)
    : ICommand, IComandoInbound;

public class HabilitarPuestoCommandValidator : AbstractValidator<HabilitarPuestoCommand>
{
    public HabilitarPuestoCommandValidator()
    {
        RuleFor(c => c.ClienteEmpresarialId).NotEmpty();
        RuleFor(c => c.PuestoId).NotEmpty();
        RuleFor(c => c.VersionHabilitacion).NotEqual(Guid.Empty).WithMessage(PuestosErrores.MensajeVersionObligatoria);
    }
}

public class HabilitarPuestoCommandHandler(
    IPuestoClienteEmpresarialRepository repositorio, ICatalogoBaseQueryContext catalogo, IEmpresasQueryContext empresas,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<HabilitarPuestoCommand, Result>
{
    private const string NombreParaElUsuario = "este puesto";

    public async Task<Result> Handle(HabilitarPuestoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(
                TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, request.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await empresas.ClientesEmpresarialesParaPlantillas().AnyAsync(e => e.Id == request.ClienteEmpresarialId, cancellationToken))
            return Result.Fallo(PuestosErrores.ClienteNoEncontrado);

        if (await repositorio.ObtenerHabilitacionAsync(request.ClienteEmpresarialId, request.PuestoId, cancellationToken) is { } guardada)
        {
            // Nula significa que al leer no había ninguna: si ahora la hay, la puso otra persona.
            if (request.VersionHabilitacion is not { } version)
                return Result.Fallo(ConcurrenciaOptimista.Conflicto(NombreParaElUsuario));
            if (ConcurrenciaOptimista.Verificar(guardada, version, NombreParaElUsuario) is { } conflicto)
                return Result.Fallo(conflicto);
            guardada.Establecer(request.Habilitado);
        }
        else if (await repositorio.ObtenerPorIdAsync(request.PuestoId, cancellationToken) is { } propio)
        {
            if (propio.ClienteEmpresarialId != request.ClienteEmpresarialId)
                return Result.Fallo(PuestosErrores.NoEncontrado);
            repositorio.Agregar(HabilitacionPuestoClienteEmpresarial.DelPropio(propio, request.Habilitado));
        }
        else
        {
            var comun = await catalogo.CatalogoPuestos.FirstOrDefaultAsync(p => p.Id == request.PuestoId && p.Activo, cancellationToken);
            if (comun is null)
                return Result.Fallo(PuestosErrores.NoEncontrado);
            repositorio.Agregar(HabilitacionPuestoClienteEmpresarial.DelCatalogo(request.ClienteEmpresarialId, comun, request.Habilitado));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
