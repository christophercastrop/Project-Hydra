using CaeManager.Application.Empresas;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Clientes.Commands.EditarCliente;

/// <summary>
/// <paramref name="Version"/> es la del registro tal como lo vio quien edita
/// (llega en <c>ClienteDetalleDto</c>). <see cref="Guid.Empty"/> significa
/// "sin comprobación", para los llamadores que todavía no la propagan.
/// </summary>
[AreaDelEncargo("Clientes")]
public record EditarClienteCommand(
    Guid Id, string RazonSocial, string Cif, bool EsCritico, string? Notas, Guid Version = default) : ICommand;

public class EditarClienteCommandValidator : AbstractValidator<EditarClienteCommand>
{
    public EditarClienteCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();

        RuleFor(c => c.RazonSocial)
            .NotEmpty().WithMessage("La razón social es obligatoria.")
            .MaximumLength(Empresa.LongitudMaximaRazonSocial)
            .WithMessage($"La razón social no puede superar {Empresa.LongitudMaximaRazonSocial} caracteres.");

        RuleFor(c => c.Cif)
            .NotEmpty().WithMessage("La identificación fiscal es obligatoria.")
            .Must(ValidadorIdentificacion.EsIdentificacionFiscalValida)
            .WithMessage(Empresa.MensajeIdentificacionFiscalInvalida);

        RuleFor(c => c.Notas)
            .MaximumLength(Empresa.LongitudMaximaNotas).WithMessage($"Las notas no pueden superar {Empresa.LongitudMaximaNotas} caracteres.");
    }

}

/// <summary>
/// Patrón de concurrencia optimista de referencia para el resto de agregados.
///
/// La columna <c>Version</c> y <c>ConcurrenciaOptimistaInterceptor</c> por sí
/// solos no bastan en este flujo: el handler recarga la entidad justo antes de
/// escribir, así que el valor "original" que EF pone en el WHERE es el que
/// acaba de leer y el UPDATE nunca choca. Eso protege contra dos escrituras
/// simultáneas, pero no contra el caso que importa — dos personas con el
/// formulario abierto, que es donde una pisaba a la otra en silencio.
///
/// Por eso se compara explícitamente contra la versión que viajó al
/// formulario. La comprobación en memoria cubre la ventana larga (el rato que
/// el formulario está abierto) y el token de EF cubre la corta (dos guardados
/// en el mismo instante); ninguna de las dos sobra.
/// </summary>
public class EditarClienteCommandHandler(
    IEmpresaRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    IUsoCifEmpresaContratista? usoCifEmpresaContratista)
    : IRequestHandler<EditarClienteCommand, Result>
{
    public async Task<Result> Handle(EditarClienteCommand request, CancellationToken cancellationToken)
    {
        var empresa = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (empresa is null || !await alcanceDatos.ClienteVisibleAsync(empresa.Id, cancellationToken))
            return Result.Fallo(NoEncontrado);

        if (ConcurrenciaOptimista.Verificar(empresa, request.Version, "este Cliente") is { } conflicto)
            return Result.Fallo(conflicto);

        if (await repositorio.ExisteConRazonSocialAsync(request.RazonSocial, request.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Cliente.RazonSocialDuplicada", "Ya existe una organización con esta razón social."));

        if (await DuplicadosEmpresa.ComprobarRazonSocialAsync(repositorio, request.RazonSocial, request.Id, "Cliente.RazonSocialDuplicada", cancellationToken) is { } duplicadaRazonSocial)
            return Result.Fallo(duplicadaRazonSocial);

        if (await DuplicadosEmpresa.ComprobarAsync(repositorio, request.Cif, request.Id, "Cliente.CifDuplicado", cancellationToken) is { } duplicadoCif)
            return Result.Fallo(duplicadoCif);

        // DECISION_LOG 2026-12-05: el mismo CIF que edita EditarEmpresaCommand, con la misma guarda.
        return await DuplicadosEmpresa.EscribirConGuardaDeCifAsync(usoCifEmpresaContratista, empresa, request.Cif, async ct =>
        {
            // Bajo los bloqueos de un cambio de CIF el alcance llega sin memoizar: una Asignación de Cartera revocada mientras
            // se esperaba ya no vale (issue #2118). Sin cambio de CIF repite la comprobación de arriba con lo memoizado.
            if (!await alcanceDatos.ClienteVisibleAsync(empresa.Id, ct))
                return Result.Fallo(NoEncontrado);
            empresa.ActualizarComoCliente(request.RazonSocial, request.Cif, request.EsCritico, request.Notas);
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);
    }

    private static Error NoEncontrado => Error.Crear("Cliente.NoEncontrado", "No encontramos este Cliente.");
}
