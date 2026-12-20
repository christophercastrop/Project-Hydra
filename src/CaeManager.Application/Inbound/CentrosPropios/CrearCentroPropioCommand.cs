using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.CentrosPropios;

/// <summary>
/// Da de alta un Centro de Trabajo del propio Tenant TCE: la Empresa titular y la Empresa del Centro son su Empresa propia
/// (DECISION_LOG, 2026-12-20). No admite identificadores de Empresa: los pone el servidor. Como <see cref="IComandoInbound"/>,
/// no llega al handler sin la línea Inbound vigente. El alta con Cliente empresarial sigue siendo <c>CrearCentroCommand</c>.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record CrearCentroPropioCommand(
    string Nombre, string? CodigoCentro, string? Direccion, string? Contacto) : ICommand<Guid>, IComandoInbound;

public sealed class CrearCentroPropioCommandValidator : AbstractValidator<CrearCentroPropioCommand>
{
    public CrearCentroPropioCommandValidator()
    {
        RuleFor(c => c.Nombre)
            .NotEmpty().WithMessage("El nombre es obligatorio.")
            .MaximumLength(Centro.LongitudMaximaNombre).WithMessage($"El nombre no puede superar {Centro.LongitudMaximaNombre} caracteres.");
        RuleFor(c => c.CodigoCentro)
            .MaximumLength(Centro.LongitudMaximaCodigo).WithMessage($"El código no puede superar {Centro.LongitudMaximaCodigo} caracteres.");
        RuleFor(c => c.Direccion)
            .MaximumLength(Centro.LongitudMaximaDireccion).WithMessage($"La dirección no puede superar {Centro.LongitudMaximaDireccion} caracteres.");
        RuleFor(c => c.Contacto)
            .MaximumLength(Centro.LongitudMaximaContacto).WithMessage($"El contacto no puede superar {Centro.LongitudMaximaContacto} caracteres.");
    }
}

/// <summary>
/// No añade el catálogo mínimo de Tipos de Documento que <c>CrearCentroCommand</c> pone a un Centro de Cliente empresarial: lo
/// que se pide en un contrato de acceso sale de las plantillas de requisitos, no de <c>TipoDocumentoCentro</c>.
/// </summary>
public sealed class CrearCentroPropioCommandHandler(
    IAutorizacionInbound autorizacionInbound, IEmpresasQueryContext empresasContext, ITenantActual tenantActual,
    IAlcanceDatosService alcanceDatos, ICentroRepository repositorio, IUnitOfWork unitOfWork)
    : IRequestHandler<CrearCentroPropioCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearCentroPropioCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (await EmpresaPropiaTitular.ResolverAsync(empresasContext, tenantActual, alcanceDatos, cancellationToken) is not { } propiaId)
            return Result.Fallo<Guid>(CentroPropioErrores.SinEmpresaPropia);

        var nombre = request.Nombre.Trim();
        if (await repositorio.ExisteConNombreEnClienteAsync(propiaId, nombre, cancellationToken: cancellationToken))
            return Result.Fallo<Guid>(CentroPropioErrores.NombreDuplicado);

        var centro = new Centro(
            propiaId, propiaId, nombre, Opcional(request.CodigoCentro), Opcional(request.Direccion), Opcional(request.Contacto));
        repositorio.Agregar(centro);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(centro.Id);
    }

    private static string? Opcional(string? valor) => string.IsNullOrWhiteSpace(valor) ? null : valor.Trim();
}