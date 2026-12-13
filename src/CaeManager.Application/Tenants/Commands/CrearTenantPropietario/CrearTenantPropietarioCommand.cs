using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Commands.CrearOperadorCaeExterno;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using FluentValidation;

namespace CaeManager.Application.Tenants.Commands.CrearTenantPropietario;

/// <summary>
/// Alta de una organización que gestiona su propia documentación. El CIF es solo un dato de su Empresa propia.
/// La declaración y la comprobación de unicidad entre Tenants corresponden al registro posterior por aprovisionamiento.
/// </summary>
[AreaDelEncargo("Tenants")]
public record CrearTenantPropietarioCommand(
    string NombreOrganizacion,
    string RazonSocial,
    string Cif,
    string EmailPrimerAdministrador,
    string NombrePrimerAdministrador) : ICommand<TenantPropietarioCreado>;

public record TenantPropietarioCreado(Guid TenantId, Guid PrimerAdministradorUsuarioId, string TokenActivacion)
{
    public override string ToString() => nameof(TenantPropietarioCreado);
}

public static class ErroresCrearTenantPropietario
{
    public static readonly Error CifNoValido = Error.Crear(
        "TenantPropietario.CifNoValido", "Indica un CIF válido de la empresa.");

    public static readonly Error PrimerAdministradorNoCreado = Error.Crear(
        "TenantPropietario.PrimerAdministradorNoCreado",
        "No pudimos crear la cuenta del primer Administrador. Revisa el correo. No se ha creado la organización.");
}

public class CrearTenantPropietarioCommandValidator : AbstractValidator<CrearTenantPropietarioCommand>
{
    public CrearTenantPropietarioCommandValidator()
    {
        RuleFor(c => c.NombreOrganizacion).NotEmpty().MaximumLength(Tenant.LongitudMaximaNombre);
        RuleFor(c => c.RazonSocial).NotEmpty().MaximumLength(Empresa.LongitudMaximaRazonSocial);
        RuleFor(c => c.Cif).Must(EsCifValido).WithMessage(ErroresCrearTenantPropietario.CifNoValido.Mensaje);
        RuleFor(c => c.EmailPrimerAdministrador).Cascade(CascadeMode.Stop)
            .NotEmpty().MaximumLength(CrearOperadorCaeExternoCommandValidator.LongitudMaximaEmail)
            .EmailAddress();
        RuleFor(c => c.NombrePrimerAdministrador).NotEmpty()
            .MaximumLength(CrearOperadorCaeExternoCommandValidator.LongitudMaximaNombreAdministrador);
    }

    internal static bool EsCifValido(string? cif) =>
        ValidadorIdentificacion.Normalizar(cif) is { } normalizado
        && ValidadorIdentificacion.Analizar(normalizado) is { EsValido: true, Tipo: TipoIdentificacion.NifEmpresa };
}

/// <summary>Guarda la Empresa propia dentro de la transacción y el ámbito del Tenant que acaba de nacer.</summary>
public interface IAltaEmpresaPropiaDeTenant
{
    Task<Result> GuardarAsync(string razonSocial, string cifNormalizado, CancellationToken cancellationToken);
}
