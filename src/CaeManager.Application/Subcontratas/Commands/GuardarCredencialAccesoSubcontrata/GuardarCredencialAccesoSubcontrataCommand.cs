using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Subcontratas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Subcontratas.Commands.GuardarCredencialAccesoSubcontrata;

/// <summary>
/// Alta o edición en un solo paso (upsert): una Subcontrata tiene como mucho
/// un juego de credenciales — mismo patrón que GuardarCredencialAccesoEmpresaCommand.
///
/// <c>Contrasena</c> vacío o null en una edición **conserva la almacenada**
/// (DEC-62) — el formulario ya no la carga al abrirse
/// (<c>ObtenerCredencialAccesoSubcontrataSinContrasenaQuery</c>), así que un
/// campo vacío no puede significar "bórrala" sin borrarla en silencio al
/// guardar cualquier otro cambio (p. ej. la razón social). En un alta
/// (todavía no hay fila) no aplica: ahí vacío/null simplemente significa que
/// no se ha puesto contraseña.
///
/// La dirección, como en <c>EditarCanalGestionCommand</c>: la precarga no devuelve una que pueda llevar credenciales, así que una
/// edición solo la toca con <c>CambiarUrlAcceso</c>; sin él se conserva la guardada, y con él y <c>UrlAcceso</c> vacío se borra.
/// En un alta se guarda siempre la recibida. Una dirección con credenciales se rechaza (<c>CredencialesEnUrl</c>).
/// </summary>
[AreaDelEncargo("Subcontratas")]
public record GuardarCredencialAccesoSubcontrataCommand(
    Guid SubcontrataId, string? UrlAcceso, string? CampoEmpresa, string? Usuario, string? Contrasena, string? Notas = null,
    bool CambiarUrlAcceso = false) : ICommand, IEscrituraDeDatosDeCredencial;

public class GuardarCredencialAccesoSubcontrataCommandValidator : AbstractValidator<GuardarCredencialAccesoSubcontrataCommand>
{
    public GuardarCredencialAccesoSubcontrataCommandValidator()
    {
        RuleFor(c => c.SubcontrataId).NotEmpty();
        // Primero la longitud: así la comprobación de credenciales nunca recorre un texto sin límite.
        RuleFor(c => c.UrlAcceso)
            .Cascade(CascadeMode.Stop)
            .MaximumLength(CredencialAccesoSubcontrata.LongitudMaximaUrlAcceso)
            .Must(url => !CredencialesEnUrl.Contiene(url)).WithMessage(CredencialesEnUrl.MensajeDeRechazo);
        RuleFor(c => c.CampoEmpresa).MaximumLength(CredencialAccesoSubcontrata.LongitudMaximaCampoEmpresa);
        RuleFor(c => c.Usuario).MaximumLength(CredencialAccesoSubcontrata.LongitudMaximaUsuario);
        RuleFor(c => c.Contrasena).MaximumLength(CredencialAccesoSubcontrata.LongitudMaximaContrasena);
        RuleFor(c => c.Notas).MaximumLength(CredencialAccesoSubcontrata.LongitudMaximaNotas);
    }
}

public class GuardarCredencialAccesoSubcontrataCommandHandler(
    IEmpresaRepository subcontrataRepositorio,
    ICredencialAccesoSubcontrataRepository credencialRepositorio,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork)
    : IRequestHandler<GuardarCredencialAccesoSubcontrataCommand, Result>
{
    public async Task<Result> Handle(GuardarCredencialAccesoSubcontrataCommand request, CancellationToken cancellationToken)
    {
        var subcontrata = await subcontrataRepositorio.ObtenerPorIdAsync(request.SubcontrataId, cancellationToken);
        if (subcontrata is null || !await alcanceDatos.SubcontrataParaGestionVisibleAsync(subcontrata.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Subcontrata.NoEncontrada", "No encontramos esta subcontrata."));

        var credencial = await credencialRepositorio.ObtenerPorSubcontrataAsync(request.SubcontrataId, cancellationToken);

        if (credencial is null)
        {
            credencial = new CredencialAccesoSubcontrata(
                request.SubcontrataId, request.UrlAcceso, request.CampoEmpresa, request.Usuario, request.Contrasena, request.Notas);
            credencialRepositorio.Agregar(credencial);
        }
        else
        {
            // DEC-62: vacío/null conserva la contraseña ya almacenada.
            var contrasena = string.IsNullOrEmpty(request.Contrasena) ? credencial.Contrasena : request.Contrasena;
            var urlAcceso = request.CambiarUrlAcceso ? request.UrlAcceso : credencial.UrlAcceso;
            credencial.Actualizar(urlAcceso, request.CampoEmpresa, request.Usuario, contrasena, request.Notas);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
