using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Puestos;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.Puestos.Commands.EditarPuesto;

/// <summary>
/// Cambia el nombre, la ocupación y los documentos de un puesto propio de un Cliente empresarial. Los del catálogo común no se
/// editan: solo se habilitan.
/// </summary>
[AreaDelEncargo("TiposDocumento")]
public record EditarPuestoCommand(Guid PuestoId, DatosPuesto Datos, Guid Version) : ICommand, IComandoInbound;

public class EditarPuestoCommandValidator : AbstractValidator<EditarPuestoCommand>
{
    public EditarPuestoCommandValidator()
    {
        RuleFor(c => c.PuestoId).NotEmpty();
        RuleFor(c => c.Version).NotEmpty().WithMessage(PuestosErrores.MensajeVersionObligatoria);
        RuleFor(c => c.Datos).NotNull().SetValidator(new DatosPuestoValidator());
    }
}

public class EditarPuestoCommandHandler(
    IPuestoClienteEmpresarialRepository repositorio, ITipoDocumentoRepository tipos, IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<EditarPuestoCommand, Result>
{
    public async Task<Result> Handle(EditarPuestoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var puesto = await repositorio.ObtenerPorIdAsync(request.PuestoId, cancellationToken);
        if (puesto is null || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(
                TipoPlantillaRequisitos.ExigenciasClienteEmpresarial, puesto.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(PuestosErrores.NoEncontrado);

        if (ConcurrenciaOptimista.Verificar(puesto, request.Version, "este puesto") is { } conflicto)
            return Result.Fallo(conflicto);

        if (await repositorio.ExisteConNombreAsync(puesto.ClienteEmpresarialId, request.Datos.Nombre, puesto.Id, cancellationToken))
            return Result.Fallo(PuestosErrores.NombreDuplicado);

        var (documentos, error) = await request.Datos.CargarTiposAsync(tipos, cancellationToken);
        if (error is not null)
            return Result.Fallo(error);

        try
        {
            puesto.Editar(request.Datos.Nombre, request.Datos.CodigoCno, documentos);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(PuestosErrores.Invalido(ex.Message));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
