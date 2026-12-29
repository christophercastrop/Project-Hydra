using CaeManager.Application.Empresas;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Clientes.Commands.CrearCliente;

[AreaDelEncargo("Clientes")]
public record CrearClienteCommand(string RazonSocial, string Cif, bool EsCritico, string? Notas,
    string? Cnae, string? OrganizacionSpa) : ICommand<Guid>;

public class CrearClienteCommandValidator : AbstractValidator<CrearClienteCommand>
{
    public CrearClienteCommandValidator()
    {
        RuleFor(c => c.RazonSocial)
            .NotEmpty().WithMessage("La razón social es obligatoria.")
            .MaximumLength(Empresa.LongitudMaximaRazonSocial)
            .WithMessage($"La razón social no puede superar {Empresa.LongitudMaximaRazonSocial} caracteres.");

        RuleFor(c => c.Cif)
            .NotEmpty().WithMessage("La identificación fiscal es obligatoria.")
            .Must(ValidadorIdentificacion.EsIdentificacionFiscalValida)
            .WithMessage(Empresa.MensajeIdentificacionFiscalInvalida);

        RuleFor(c => c.Cnae).Must(DatosAltaContraparte.ActividadValida).WithMessage(DatosAltaContraparte.ErrorCnae);
        RuleFor(c => c.OrganizacionSpa).Must(DatosAltaContraparte.PrevencionValida).WithMessage(DatosAltaContraparte.ErrorPrevencion);

        RuleFor(c => c.Notas)
            .MaximumLength(Empresa.LongitudMaximaNotas).WithMessage($"Las notas no pueden superar {Empresa.LongitudMaximaNotas} caracteres.");
    }

}

/// <summary>
/// El alta de Cliente empresarial crea una Empresa contraparte (<see cref="Empresa.CrearComoCliente"/>).
/// La unicidad de la razón social y del CIF se comprueba sobre todas las Empresas del Tenant propietario.
/// El detalle del conflicto se devuelve solo dentro del ámbito efectivo del usuario.
/// </summary>
public class CrearClienteCommandHandler(
    IEmpresaRepository repositorio, IUnitOfWork unitOfWork, ICurrentUserService currentUserService,
    ITransaccionDeComando transaccion, IBloqueoCarteraUsuario bloqueoCartera, IDirectorioDestinosCartera directorio)
    : IRequestHandler<CrearClienteCommand, Result<Guid>>
{
    // Application no puede referenciar Infrastructure.Identity.Roles — mismo
    // motivo que en AutorizacionEscrituraBehavior.
    private const string RolGestorCae = "GestorCae";

    public async Task<Result<Guid>> Handle(CrearClienteCommand request, CancellationToken cancellationToken)
    {
        if (DatosAltaContraparte.ErrorDeAlta(request.Cnae, request.OrganizacionSpa) is { } motivo)
            return Result.Fallo<Guid>(Error.Crear("Empresa.DatosAlta", motivo));

        if (await DuplicadosEmpresa.ComprobarAltaAsync(repositorio, request.RazonSocial, request.Cif, "Cliente", cancellationToken) is { } conflicto)
            return conflicto;

        // Un Cliente creado por un Gestor CAE lo tiene a él como Gestor CAE de
        // referencia (Empresa.EjecutivoUsuarioId). Es solo una referencia —enrutado
        // de WhatsApp, avisos, columna de la lista—: no escribe ninguna Asignación
        // de Cartera ni concede alcance (D-7, 2026-10-02). El Gestor CAE que crea el
        // Cliente ya lo alcanza si tiene la cartera del Tenant entero, y si no la
        // tiene, crearlo no se la da. El resto de roles que pueden crear Clientes
        // (Administrador, DireccionCae, CoordinadorCae) lo dejan sin referencia
        // hasta indicarla explícitamente.
        var rol = await currentUserService.ObtenerRolEfectivoAsync();
        var ejecutivoUsuarioId = rol == RolGestorCae ? await currentUserService.ObtenerUsuarioActualIdAsync() : null;

        Guid empresaId = default;
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            // Revisión Codex de FS-25: con el candado compartido de cartera, el alta espera a una
            // desactivación en curso de este Gestor CAE y, si la cuenta quedó desactivada, no la
            // deja como referencia del Cliente empresarial.
            if (ejecutivoUsuarioId is { } gestorId)
            {
                await bloqueoCartera.BloquearCompartidoAsync([gestorId], ct);
                if (await directorio.ObtenerAsync(gestorId, ct) is not { Activa: true })
                    return Result.Fallo(ReglaDestinoCarteraCliente.Inactivo);
            }

            var empresa = Empresa.CrearComoCliente(request.RazonSocial, request.Cif, request.EsCritico, request.Notas, ejecutivoUsuarioId);
            empresa.CompletarAltaContraparte(request.Cnae, request.OrganizacionSpa);
            repositorio.Agregar(empresa);
            empresaId = empresa.Id;

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsExitoso ? Result.Exito(empresaId) : Result.Fallo<Guid>(resultado.Error);
    }
}
