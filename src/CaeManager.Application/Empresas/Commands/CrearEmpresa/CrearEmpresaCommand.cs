using CaeManager.Application.Empresas;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Empresas.Commands.CrearEmpresa;

/// <summary>
/// <see cref="IComandoDeAprovisionamiento" /> (PD-A3): forma parte del alta
/// planificada de contenido CAE en un tenant durante su aprovisionamiento
/// inicial — ver <c>AutorizacionEscrituraBehavior</c>.
/// </summary>
[AreaDelEncargo("Empresas")]
public record CrearEmpresaCommand(
    string RazonSocial,
    string? Cif,
    IReadOnlyList<Guid> ClienteIds,
    string? Cnae = null,
    string? ConvenioAplicable = null,
    bool EsActividadAnexoI = false) : ICommand<Guid>, IComandoDeAprovisionamiento, ILimiteTenantTecSegunDatos
{
    /// <summary>
    /// D3 (DN-4): relacionar la Empresa nueva con Clientes empresariales es dar de alta Relaciones Empresariales de
    /// Outbound y se cierra al Tenant TEC participante sin línea Outbound; la Empresa propia sin Clientes empresariales
    /// sigue abierta.
    /// </summary>
    public bool AbreLoCerradoAlTenantTec => ClienteIds is { Count: > 0 };
}

public class CrearEmpresaCommandValidator : AbstractValidator<CrearEmpresaCommand>
{
    public CrearEmpresaCommandValidator()
    {
        RuleFor(c => c.RazonSocial)
            .NotEmpty().WithMessage("La razón social es obligatoria.")
            .MaximumLength(Empresa.LongitudMaximaRazonSocial)
            .WithMessage($"La razón social no puede superar {Empresa.LongitudMaximaRazonSocial} caracteres.");

        // Obligatoria en el alta para MVP-1 (Escenario 2, Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md
        // § 2 — el tenant ES la Empresa contratista): sin ella no se puede emitir un
        // F-22 válido, va en cabecera y en la cláusula RGPD. Un autónomo la cumple
        // con su DNI o su NIE — no se le exige un CIF que no tiene.
        RuleFor(c => c.Cif).NotEmpty().WithMessage("La identificación fiscal es obligatoria.");

        RuleFor(c => c.Cif)
            .Must(ValidadorIdentificacion.EsIdentificacionFiscalValida)
            .WithMessage(Empresa.MensajeIdentificacionFiscalInvalida)
            .When(c => !string.IsNullOrWhiteSpace(c.Cif));

        RuleFor(c => c.Cnae).MaximumLength(Empresa.LongitudMaximaCnae);
        RuleFor(c => c.ConvenioAplicable).MaximumLength(Empresa.LongitudMaximaConvenioAplicable);
    }

}

public class CrearEmpresaCommandHandler(
    IEmpresaRepository repositorio,
    IRelacionEmpresarialRepository relacionEmpresarialRepositorio,
    IEmpresasQueryContext empresasContext, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ILimiteEmpresaPropia limiteEmpresaPropia,
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<CrearEmpresaCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearEmpresaCommand request, CancellationToken cancellationToken)
    {
        if (await DuplicadosEmpresa.ComprobarAltaAsync(repositorio, request.RazonSocial, request.Cif, "Empresa", cancellationToken) is { } conflicto)
            return conflicto;

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        // EmpresaCliente.ClienteId ya apunta a Empresas (F3): el "cliente" que se
        // vincula aquí es un registro de Empresas, no de la tabla Clientes congelada.
        var clienteIds = request.ClienteIds.Distinct().ToList();
        Task<bool> ClientesEmpresarialesEnCarteraAsync(CancellationToken ct) => alcanceDatos.TodosLosClientesVisiblesAsync(clienteIds, ct);
        var clientesEncontrados = await empresasContext.Empresas
            .Where(e => clienteIds.Contains(e.Id))
            .CountAsync(cancellationToken);

        // Asignación de Cartera: vincular la Empresa nueva a un Cliente empresarial es escribir sobre
        // él; fuera de la cartera ese Cliente «no existe».
        if (clientesEncontrados != clienteIds.Count
            || !await ClientesEmpresarialesEnCarteraAsync(cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("Empresa.ClienteNoEncontrado", "Alguno de los Clientes seleccionados no existe."));

        // D-P11: una sola Empresa propia por Tenant propietario (ver ILimiteEmpresaPropia). El recuento y el guardado van
        // bajo el candado del Tenant: otra alta o restauración concurrente espera al COMMIT y cuenta esta.
        Guid empresaId = default;
        var resultado = await limiteEmpresaPropia.SerializarAsync(async ct =>
        {
            // Los Clientes empresariales se vuelven a decidir después de esperar el candado, sin el alcance memoizado de
            // antes de la espera (issue #2118): una Asignación de Cartera revocada mientras tanto no vincula nada.
            invalidadorAlcance?.Invalidar();
            if (!await ClientesEmpresarialesEnCarteraAsync(ct))
                return Result.Fallo(Error.Crear("Empresa.ClienteNoEncontrado", "Alguno de los Clientes seleccionados no existe."));

            if (await limiteEmpresaPropia.ComprobarAltaAsync(0, esIntento: true, ct) is { } limite)
                return Result.Fallo(limite);

            var empresa = new Empresa(request.RazonSocial, request.Cif, request.Cnae, request.ConvenioAplicable, request.EsActividadAnexoI);
            repositorio.Agregar(empresa);
            empresaId = empresa.Id;

            // F4.2c — RelacionEmpresarial es la ÚNICA fuente de escritura (R6
            // aceptada 2026-08-27; la tabla legacy EmpresaCliente ya no recibe
            // altas). Solo el alta de ClienteIds toca la arista: RazonSocial/Cif/
            // Cnae/ConvenioAplicable/EsActividadAnexoI son identidad de Empresa,
            // no de la relación.
            var ahora = DateTime.UtcNow;
            foreach (var clienteId in clienteIds)
                await relacionEmpresarialRepositorio.AgregarSiNoVigenteAsync(
                    empresa.Id, clienteId, ahora, cancellationToken: ct);

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsExitoso ? Result.Exito(empresaId) : Result.Fallo<Guid>(resultado.Error);
    }
}
