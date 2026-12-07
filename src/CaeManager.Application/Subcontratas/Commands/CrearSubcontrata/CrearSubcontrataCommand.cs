using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;

[AreaDelEncargo("Subcontratas")]
public record CrearSubcontrataCommand(
    string RazonSocial, string? Cif, IReadOnlyList<Guid> ClienteIds, IReadOnlyList<Guid> EmpresaIds)
    : ICommand<Guid>, ILimiteTenantTecSegunDatos
{
    /// <summary>
    /// EP-4, aplicada en D3 («sin Clientes empresariales propios fuera de un ContratoAcceso»): D5 abre las Subcontratas al Tenant
    /// TEC, pero relacionar la Subcontrata nueva con Clientes empresariales es dar de alta Relaciones Empresariales de
    /// Outbound, y se cierra al Tenant TEC participante sin línea Outbound igual que en <c>CrearEmpresaCommand</c>. La
    /// Subcontrata sin Clientes empresariales (solo con Empresas propias) sigue abierta.
    /// </summary>
    public bool AbreLoCerradoAlTenantTec => ClienteIds is { Count: > 0 };
}

public class CrearSubcontrataCommandValidator : AbstractValidator<CrearSubcontrataCommand>
{
    public CrearSubcontrataCommandValidator()
    {
        RuleFor(c => c.RazonSocial)
            .NotEmpty().WithMessage("La razón social es obligatoria.")
            .MaximumLength(Empresa.LongitudMaximaRazonSocial)
            .WithMessage($"La razón social no puede superar {Empresa.LongitudMaximaRazonSocial} caracteres.");

        RuleFor(c => c.Cif).NotEmpty().WithMessage("La identificación fiscal es obligatoria.");

        RuleFor(c => c.Cif)
            .Must(ValidadorIdentificacion.EsIdentificacionFiscalValida)
            .WithMessage(Empresa.MensajeIdentificacionFiscalInvalida)
            .When(c => !string.IsNullOrWhiteSpace(c.Cif));
    }
}

public class CrearSubcontrataCommandHandler(
    IEmpresaRepository repositorio,
    IRelacionEmpresarialRepository relacionEmpresarialRepositorio,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork)
    : IRequestHandler<CrearSubcontrataCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearSubcontrataCommand request, CancellationToken cancellationToken)
    {
        if (await DuplicadosEmpresa.ComprobarAltaAsync(repositorio, request.RazonSocial, request.Cif, "Subcontrata", cancellationToken) is { } conflicto)
            return conflicto;

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        var clienteIds = request.ClienteIds.Distinct().ToList();
        var empresaIds = request.EmpresaIds.Distinct().ToList();

        // Y Asignación de Cartera: vincular la Subcontrata nueva a un Cliente empresarial o a una
        // Empresa es escribir sobre ellos; fuera de la cartera «no existen».
        if (await empresasContext.Empresas.Where(e => clienteIds.Contains(e.Id)).CountAsync(cancellationToken) != clienteIds.Count
            || !await alcanceDatos.TodosLosClientesVisiblesAsync(clienteIds, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Subcontrata.ClienteNoEncontrado", "Alguno de los Clientes seleccionados no existe."));

        if (await empresasContext.Empresas.Where(e => empresaIds.Contains(e.Id)).CountAsync(cancellationToken) != empresaIds.Count
            || !await alcanceDatos.TodasLasEmpresasParaGestionVisiblesAsync(empresaIds, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Subcontrata.EmpresaNoEncontrada", "Alguna de las empresas seleccionadas no existe."));

        var subcontrata = Empresa.CrearComoSubcontrata(request.RazonSocial, request.Cif, NivelServicioSubcontrata.Gestionada.ToString());
        repositorio.Agregar(subcontrata);

        // F4.2c — RelacionEmpresarial es la única fuente de escritura (R6
        // aceptada 2026-08-27). RazonSocial/Cif no tocan la arista. EmpresaIds
        // y ClienteIds sí — ambos de primer nivel (proveedora=subcontrata),
        // salvo el EnmarcadaEnId resuelto por debajo.
        //
        // El candidato de enmarcadaEn se resuelve contra `empresaIds` EN
        // MEMORIA (no contra los vínculos de esta Subcontrata en la BD): sus
        // aristas Subcontrata→Empresa todavía no están persistidas en este
        // punto de la transacción. La resolución cruza contra las relaciones
        // Empresa propia→Cliente, que sí existen desde antes.
        var ahora = DateTime.UtcNow;

        foreach (var empresaId in empresaIds)
            await relacionEmpresarialRepositorio.AgregarSiNoVigenteAsync(
                subcontrata.Id, empresaId, ahora, cancellationToken: cancellationToken);

        foreach (var clienteId in clienteIds)
        {
            var enmarcadaEnId = await relacionEmpresarialRepositorio.ObtenerCandidatoUnicoParaEnmarcarAsync(
                empresaIds, clienteId, cancellationToken);
            await relacionEmpresarialRepositorio.AgregarSiNoVigenteAsync(
                subcontrata.Id, clienteId, ahora, enmarcadaEnId, cancellationToken);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(subcontrata.Id);
    }
}
