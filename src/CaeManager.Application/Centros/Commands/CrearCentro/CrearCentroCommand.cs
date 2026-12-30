using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Commands.CrearCentro;

/// <summary>
/// <see cref="IComandoDeAprovisionamiento" /> (PD-A3): forma parte del alta
/// planificada de contenido CAE en un tenant durante su aprovisionamiento
/// inicial — ver <c>AutorizacionEscrituraBehavior</c>.
/// </summary>
[AreaDelEncargo("Centros")]
public record CrearCentroCommand(
    Guid ClienteId,
    Guid EmpresaId,
    string Nombre,
    string? CodigoCentro,
    string? Direccion,
    string? Contacto,
    DateOnly? ContratoVigenteHasta) : ICommand<Guid>, IComandoDeAprovisionamiento;

public class CrearCentroCommandValidator : AbstractValidator<CrearCentroCommand>
{
    public CrearCentroCommandValidator()
    {
        RuleFor(c => c.ClienteId).NotEmpty().WithMessage("Selecciona un Cliente.");
        RuleFor(c => c.EmpresaId).NotEmpty().WithMessage("Selecciona una empresa.");

        RuleFor(c => c.Nombre)
            .NotEmpty().WithMessage("El nombre es obligatorio.")
            .MaximumLength(Centro.LongitudMaximaNombre).WithMessage($"El nombre no puede superar {Centro.LongitudMaximaNombre} caracteres.");

        RuleFor(c => c.CodigoCentro).MaximumLength(Centro.LongitudMaximaCodigo);
        RuleFor(c => c.Direccion).MaximumLength(Centro.LongitudMaximaDireccion);
        RuleFor(c => c.Contacto).MaximumLength(Centro.LongitudMaximaContacto);
    }
}

public class CrearCentroCommandHandler(
    ICentroRepository repositorio, IEmpresasQueryContext empresasContext,
    IRequisitosMinimosDeCentro requisitosMinimos, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ILimiteEmpresaPropia empresaPropia, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<CrearCentroCommand, Result<Guid>>
{
    /// <summary>
    /// Bajo el mismo candado que la baja de sus Empresas (<c>BajaDeEmpresa</c>): la que se lee activa aquí sigue activa al confirmar.
    /// </summary>
    public async Task<Result<Guid>> Handle(CrearCentroCommand request, CancellationToken cancellationToken)
    {
        var centroId = Guid.Empty;
        var resultado = await empresaPropia.SerializarConRecuperacionAsync(async ct =>
        {
            invalidadorAlcance.Invalidar();
            var alta = await CrearAsync(request, ct);
            if (alta.EsExitoso)
                centroId = alta.Valor;
            return alta;
        }, cancellationToken);

        return resultado.EsExitoso ? Result.Exito(centroId) : Result.Fallo<Guid>(resultado.Error);
    }

    private async Task<Result<Guid>> CrearAsync(CrearCentroCommand request, CancellationToken cancellationToken)
    {
        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md. Centro.ClienteId
        // repunta contra Empresas desde F3b (CentroConfiguration): "Cliente" es una Empresa contraparte
        // (Empresa.CrearComoCliente), Clientes queda congelada. Autoridad sobre ambas puntas, no solo existencia
        // (auditoría Módulo 5, hallazgo crítico 5/9). Existencia y alcance de cada referencia van juntos y en orden:
        // una referencia ausente y una fuera de alcance dan el mismo error, sin oráculo de existencia (auditoría 2026-12-06).
        if (!await empresasContext.Empresas.AnyAsync(e => e.Id == request.ClienteId, cancellationToken)
            || !await alcanceDatos.ClienteVisibleAsync(request.ClienteId, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Centro.ClienteNoEncontrado", "No encontramos este Cliente."));

        // Defensa en profundidad (REC-149): inalcanzable para el rol Cliente vía AutorizacionEscrituraBehavior;
        // alcance de gestión como segunda barrera independiente.
        if (!await empresasContext.Empresas.AnyAsync(e => e.Id == request.EmpresaId, cancellationToken)
            || !await alcanceDatos.EmpresaParaGestionVisibleAsync(request.EmpresaId, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Centro.EmpresaNoEncontrada", "No encontramos esta empresa."));

        if (await CentroPropio.NombreOcupadoAsync(repositorio, request.ClienteId, request.Nombre, excluirId: null, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Centro.NombreDuplicado", "Este Cliente ya tiene un centro con este nombre."));

        var centro = new Centro(
            ViaAltaCentro.Outbound,
            request.ClienteId, request.EmpresaId, request.Nombre,
            request.CodigoCentro, request.Direccion, request.Contacto, request.ContratoVigenteHasta);

        repositorio.Agregar(centro);

        await requisitosMinimos.AgregarAsync([centro.Id], cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(centro.Id);
    }
}
