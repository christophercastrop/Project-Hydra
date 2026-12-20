using CaeManager.Application.Comercial.LineaOutbound;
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
/// no llega al handler sin la línea Inbound vigente, y solo lo admite un Tenant solo Inbound (<see cref="ITenantSoloInbound"/>):
/// con Outbound, el Centro se presentaría allí como el de un Cliente empresarial. El alta con Cliente empresarial sigue
/// siendo <c>CrearCentroCommand</c>.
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
///
/// <para>
/// La Empresa propia y el nombre se leen y se guardan bajo el candado de Empresa propia del Tenant: dos altas a la vez con el
/// mismo nombre no crean dos Centros (no hay índice único), y la Empresa propia no cambia entre la lectura y el guardado.
/// </para>
/// </summary>
public sealed class CrearCentroPropioCommandHandler(
    IAutorizacionInbound autorizacionInbound, IEmpresasQueryContext empresasContext, ITenantActual tenantActual,
    IAlcanceDatosService alcanceDatos, ITenantSoloInbound tenantSoloInbound, ILimiteEmpresaPropia empresaPropia,
    ICentroRepository repositorio, IUnitOfWork unitOfWork, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<CrearCentroPropioCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearCentroPropioCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenantId)
            return Result.Fallo<Guid>(CentroPropioErrores.SinEmpresaPropia);
        if (!await tenantSoloInbound.EsSoloInboundAsync(tenantId, cancellationToken))
            return Result.Fallo<Guid>(CentroPropioErrores.NoDisponible);

        // Normalizado antes de consultar: «Nave 1» y « Nave 1 » son el mismo Centro.
        var nombre = request.Nombre.Trim();
        var centroId = Guid.Empty;
        var resultado = await empresaPropia.SerializarAsync(async ct =>
        {
            // La cartera pudo cambiar mientras se esperaba el candado: se descarta la memorizada antes de comprobarla (issue #2118).
            invalidadorAlcance.Invalidar();
            if (await EmpresaPropiaTitular.ResolverAsync(empresasContext, tenantActual, alcanceDatos, ct) is not { } propiaId)
                return Result.Fallo(CentroPropioErrores.SinEmpresaPropia);
            if (await repositorio.ExisteConNombreEnClienteAsync(propiaId, nombre, cancellationToken: ct))
                return Result.Fallo(CentroPropioErrores.NombreDuplicado);

            var centro = new Centro(
                propiaId, propiaId, nombre, Opcional(request.CodigoCentro), Opcional(request.Direccion), Opcional(request.Contacto));
            repositorio.Agregar(centro);
            await unitOfWork.SaveChangesAsync(ct);
            centroId = centro.Id;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsExitoso ? Result.Exito(centroId) : Result.Fallo<Guid>(resultado.Error);
    }

    private static string? Opcional(string? valor) => string.IsNullOrWhiteSpace(valor) ? null : valor.Trim();
}