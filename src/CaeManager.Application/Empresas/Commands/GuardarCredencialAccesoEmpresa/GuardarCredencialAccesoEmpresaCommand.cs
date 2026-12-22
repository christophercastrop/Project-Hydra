using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Empresas.Commands.GuardarCredencialAccesoEmpresa;

/// <summary>
/// Alta o edición en un solo paso (upsert): una Empresa tiene como mucho un
/// juego de credenciales, así que no hace falta distinguir Crear/Editar
/// como en el resto de módulos — el propio handler decide si crea o
/// actualiza según exista o no ya un registro para esa Empresa.
///
/// <c>Contrasena</c> vacío o null en una edición **conserva la almacenada**
/// (DEC-62) — el formulario ya no la carga al abrirse, así que un campo
/// vacío no puede significar "bórrala" sin borrarla en silencio al guardar
/// cualquier otro cambio. Borrarla de verdad es
/// <c>BorrarCredencialAccesoEmpresaContrasenaCommand</c>, un acto propio y
/// explícito. En un alta (todavía no hay fila) no aplica: ahí vacío/null
/// simplemente significa que no se ha puesto contraseña.
///
/// La dirección, como en <c>EditarCanalGestionCommand</c>: la precarga no devuelve una que pueda llevar credenciales, así que una
/// edición solo la toca con <c>CambiarUrlAcceso</c>; sin él se conserva la guardada, y con él y <c>UrlAcceso</c> vacío se borra.
/// En un alta se guarda siempre la recibida. Una dirección con credenciales se rechaza (<c>CredencialesEnUrl</c>).
/// </summary>
[AreaDelEncargo("Empresas")]
public record GuardarCredencialAccesoEmpresaCommand(
    Guid EmpresaId, string? UrlAcceso, string? CampoEmpresa, string? Usuario, string? Contrasena, string? Notas = null,
    bool CambiarUrlAcceso = false) : ICommand, IEscrituraDeDatosDeCredencial;

public class GuardarCredencialAccesoEmpresaCommandValidator : AbstractValidator<GuardarCredencialAccesoEmpresaCommand>
{
    public GuardarCredencialAccesoEmpresaCommandValidator()
    {
        RuleFor(c => c.EmpresaId).NotEmpty();
        // Primero la longitud: así la comprobación de credenciales nunca recorre un texto sin límite.
        RuleFor(c => c.UrlAcceso)
            .Cascade(CascadeMode.Stop)
            .MaximumLength(CredencialAccesoEmpresa.LongitudMaximaUrlAcceso)
            .Must(url => !CredencialesEnUrl.Contiene(url)).WithMessage(CredencialesEnUrl.MensajeDeRechazo);
        RuleFor(c => c.CampoEmpresa).MaximumLength(CredencialAccesoEmpresa.LongitudMaximaCampoEmpresa);
        RuleFor(c => c.Usuario).MaximumLength(CredencialAccesoEmpresa.LongitudMaximaUsuario);
        RuleFor(c => c.Contrasena).MaximumLength(CredencialAccesoEmpresa.LongitudMaximaContrasena);
        RuleFor(c => c.Notas).MaximumLength(CredencialAccesoEmpresa.LongitudMaximaNotas);
    }
}

public class GuardarCredencialAccesoEmpresaCommandHandler(
    IEmpresaRepository empresaRepositorio,
    ICredencialAccesoEmpresaRepository credencialRepositorio,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork)
    : IRequestHandler<GuardarCredencialAccesoEmpresaCommand, Result>
{
    public async Task<Result> Handle(GuardarCredencialAccesoEmpresaCommand request, CancellationToken cancellationToken)
    {
        var empresa = await empresaRepositorio.ObtenerPorIdAsync(request.EmpresaId, cancellationToken);
        // Defensa en profundidad (REC-149): inalcanzable para el rol Cliente
        // vía AutorizacionEscrituraBehavior; alcance de gestión como segunda
        // barrera independiente.
        if (empresa is null || !await alcanceDatos.EmpresaParaGestionVisibleAsync(empresa.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Empresa.NoEncontrada", "No encontramos esta empresa."));

        var credencial = await credencialRepositorio.ObtenerPorEmpresaAsync(request.EmpresaId, cancellationToken);

        if (credencial is null)
        {
            credencial = new CredencialAccesoEmpresa(
                request.EmpresaId, request.UrlAcceso, request.CampoEmpresa, request.Usuario, request.Contrasena, request.Notas);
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
