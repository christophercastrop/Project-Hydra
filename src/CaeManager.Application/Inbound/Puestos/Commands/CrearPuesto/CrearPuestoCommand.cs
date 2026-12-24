using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Puestos;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Puestos.Commands.CrearPuesto;

/// <summary>
/// Crea un puesto propio de un Cliente empresarial con los documentos que se piden a quien lo ocupa. Nace habilitado: quien lo
/// crea lo quiere usar. No escribe en el catálogo común de puestos.
/// </summary>
[AreaDelEncargo("TiposDocumento")]
public record CrearPuestoCommand(Guid ClienteEmpresarialId, DatosPuesto Datos) : ICommand<Guid>, IComandoInbound;

public class CrearPuestoCommandValidator : AbstractValidator<CrearPuestoCommand>
{
    public CrearPuestoCommandValidator()
    {
        RuleFor(c => c.ClienteEmpresarialId).NotEmpty().WithMessage("Elige un Cliente.");
        RuleFor(c => c.Datos).NotNull().SetValidator(new DatosPuestoValidator());
    }
}

public class CrearPuestoCommandHandler(
    IPuestoClienteEmpresarialRepository repositorio, IEmpresasQueryContext empresas, ITipoDocumentoRepository tipos,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CrearPuestoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearPuestoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        // Los puestos de un Cliente empresarial los cambia quien puede cambiar sus exigencias: mismo alcance de cartera.
        if (!await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(
                TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, request.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await empresas.ClientesEmpresarialesParaPlantillas().AnyAsync(e => e.Id == request.ClienteEmpresarialId, cancellationToken))
            return Result.Fallo<Guid>(PuestosErrores.ClienteNoEncontrado);

        // El índice único lo respalda si dos altas se cruzan.
        if (await repositorio.ExisteConNombreAsync(request.ClienteEmpresarialId, request.Datos.Nombre, cancellationToken: cancellationToken))
            return Result.Fallo<Guid>(PuestosErrores.NombreDuplicado);

        var (documentos, error) = await request.Datos.CargarTiposAsync(tipos, cancellationToken);
        if (error is not null)
            return Result.Fallo<Guid>(error);

        PuestoClienteEmpresarial puesto;
        try
        {
            puesto = new PuestoClienteEmpresarial(
                request.ClienteEmpresarialId, request.Datos.Nombre, request.Datos.CodigoCno, documentos);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo<Guid>(PuestosErrores.Invalido(ex.Message));
        }

        repositorio.Agregar(puesto);
        repositorio.Agregar(HabilitacionPuestoClienteEmpresarial.DelPropio(puesto, habilitado: true));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito(puesto.Id);
    }
}
