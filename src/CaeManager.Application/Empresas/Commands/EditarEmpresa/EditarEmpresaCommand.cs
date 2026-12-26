using CaeManager.Application.Empresas;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Application.RelacionesEmpresariales;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Empresas.Commands.EditarEmpresa;

/// <summary>
/// <paramref name="ClientesEmpresarialesMostrados"/> son los que el formulario enseñó marcados al abrirse. Solo ellos se pueden
/// desmarcar, y uno que sigue marcado no es un alta: lo que otra persona añadió o cerró entretanto se respeta. Sin ellos, el
/// comando solo añade.
/// </summary>
[AreaDelEncargo("Empresas")]
public record EditarEmpresaCommand(
    Guid Id,
    string RazonSocial,
    string? Cif,
    IReadOnlyList<Guid> ClienteIds,
    string? Cnae = null,
    string? ConvenioAplicable = null,
    bool EsActividadAnexoI = false,
    Guid Version = default,
    IReadOnlyList<Guid>? ClientesEmpresarialesMostrados = null) : ICommand;

public class EditarEmpresaCommandValidator : AbstractValidator<EditarEmpresaCommand>
{
    public EditarEmpresaCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();

        RuleFor(c => c.RazonSocial)
            .NotEmpty().WithMessage("La razón social es obligatoria.")
            .MaximumLength(Empresa.LongitudMaximaRazonSocial)
            .WithMessage($"La razón social no puede superar {Empresa.LongitudMaximaRazonSocial} caracteres.");

        RuleFor(c => c.Cif).NotEmpty().WithMessage("La identificación fiscal es obligatoria.");

        RuleFor(c => c.Cif)
            .Must(ValidadorIdentificacion.EsIdentificacionFiscalValida)
            .WithMessage(Empresa.MensajeIdentificacionFiscalInvalida)
            .When(c => !string.IsNullOrWhiteSpace(c.Cif));

        RuleFor(c => c.Cnae).MaximumLength(Empresa.LongitudMaximaCnae);
        RuleFor(c => c.ConvenioAplicable).MaximumLength(Empresa.LongitudMaximaConvenioAplicable);
    }

}

public class EditarEmpresaCommandHandler(
    IEmpresaRepository repositorio,
    IRelacionEmpresarialRepository relacionEmpresarialRepositorio,
    IEmpresasQueryContext empresasContext, IGuardDeCierreDeArista guardDeCierre,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ITenantActual tenantActual, IOutboundCerradoTenantTec outboundCerrado,
    IUsoCifEmpresaContratista? usoCifEmpresaContratista)
    : IRequestHandler<EditarEmpresaCommand, Result>
{
    public async Task<Result> Handle(EditarEmpresaCommand request, CancellationToken cancellationToken)
    {
        var empresa = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        // Defensa en profundidad (REC-149): inalcanzable para el rol Cliente
        // vía AutorizacionEscrituraBehavior; alcance de gestión como segunda
        // barrera independiente.
        if (empresa is null || !await alcanceDatos.EmpresaParaGestionVisibleAsync(empresa.Id, cancellationToken))
            return Result.Fallo(NoEncontrada);

        if (ConcurrenciaOptimista.Verificar(empresa, request.Version, "esta empresa") is { } conflicto)
            return Result.Fallo(conflicto);

        if (await DuplicadosEmpresa.ComprobarEdicionAsync(repositorio, alcanceDatos, request.RazonSocial,
                request.Cif, request.Id, "Empresa", cancellationToken) is { } duplicado)
            return Result.Fallo(duplicado);

        // DECISION_LOG 2026-12-05: el vínculo de un contrato de acceso con el Tenant de su Empresa contratista se hizo por
        // este CIF y no se deshace, así que no se cambia mientras haya uno vinculado y no finalizado. Solo se pregunta si el
        // CIF cambia, y entonces la comprobación y la escritura van en una transacción con los contratos bloqueados; sin el
        // puerto registrado, falla cerrado.
        return await DuplicadosEmpresa.EscribirConGuardaDeCifAsync(
            usoCifEmpresaContratista, empresa, request.Cif, ct => EscribirAsync(request, empresa, ct), cancellationToken);
    }

    private static Error NoEncontrada => Error.Crear("Empresa.NoEncontrada", "No encontramos esta empresa.");

    private async Task<Result> EscribirAsync(EditarEmpresaCommand request, Empresa empresa, CancellationToken cancellationToken)
    {
        // Bajo los bloqueos de un cambio de CIF el alcance llega sin memoizar: una Asignación de Cartera revocada mientras se
        // esperaba ya no vale (issue #2118). Sin cambio de CIF repite la comprobación de arriba con lo memoizado.
        if (!await alcanceDatos.EmpresaParaGestionVisibleAsync(empresa.Id, cancellationToken))
            return Result.Fallo(NoEncontrada);

        empresa.Actualizar(request.RazonSocial, request.Cif, request.Cnae, request.ConvenioAplicable, request.EsActividadAnexoI);

        // F4.2c — los DOS lados del diff leen la misma fuente clasificada
        // (ver ContrapartesVigentes): "actuales" es el eje Cliente de la
        // arista, y una contraparte OPACA (soft-deleted, o no clasificable)
        // no entra jamás en "actuales" — por tanto jamás puede cerrarse por
        // ausencia en "deseados". Es el invariante que impide el borrado
        // silencioso que la revisión adversarial de F4.2b encontró: las
        // bajas se calculan sobre lo que el usuario pudo desmarcar, no sobre
        // lo que existe.
        var contrapartes = await relacionEmpresarialRepositorio.ObtenerContrapartesVigentesAsync(empresa.Id, cancellationToken);
        var deseados = request.ClienteIds.Distinct().ToHashSet();
        var mostrados = (request.ClientesEmpresarialesMostrados ?? []).ToHashSet();
        var actualesClienteIds = contrapartes.ClienteIds.ToHashSet();

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        // Solo hace falta verificar las vinculaciones NUEVAS: las que ya
        // estaban antes ya pasaron por esta comprobación cuando se crearon.
        // Y uno que el formulario ya enseñaba marcado no es nuevo: si no está vigente, otra persona lo cerró entretanto.
        var clienteIdsNuevos = deseados.Except(actualesClienteIds).Except(mostrados).ToList();

        // D3 (DN-4, DN-7): una Relación Empresarial nueva con un Cliente empresarial es un alta de Outbound, cerrada al
        // Tenant TEC participante sin línea Outbound. Quitar Clientes empresariales (bajas) y editar la identidad siguen
        // abiertos, así que la guarda va aquí, sobre el diff, y no en el pipeline. Falla cerrado sin Tenant activo.
        if (clienteIdsNuevos.Count > 0
            && (tenantActual.TenantId is not { } tenantId
                || await outboundCerrado.EstaCerradoAsync(tenantId, cancellationToken)))
            return Result.Fallo(ErroresLimiteTenantTec.OutboundCerrado);

        var clientesNuevosEncontrados = await empresasContext.Empresas
            .Where(e => clienteIdsNuevos.Contains(e.Id))
            .CountAsync(cancellationToken);

        // Y Asignación de Cartera: una vinculación nueva a un Cliente empresarial fuera de la cartera
        // es una escritura sobre él, así que ese Cliente «no existe».
        if (clientesNuevosEncontrados != clienteIdsNuevos.Count
            || !await alcanceDatos.TodosLosClientesVisiblesAsync(clienteIdsNuevos, cancellationToken))
            return Result.Fallo(Error.Crear("Empresa.ClienteNoEncontrado", "Alguno de los Clientes seleccionados no existe."));

        // Solo el diff de ClienteIds toca la arista. Los campos de identidad
        // actualizados arriba (RazonSocial/Cif/Cnae/ConvenioAplicable/
        // EsActividadAnexoI) no generan ninguna escritura aquí — editar el
        // nombre de una Empresa no es cambiar sus relaciones.
        var ahora = DateTime.UtcNow;

        // PD-1: se BLOQUEA, no se arrastra. Sobre las bajas calculadas, nunca
        // sobre el conjunto — una contraparte opaca no origina baja ni
        // bloqueo (invariante de F4.2c). Aquí aplica la primera condición del
        // guard: la Empresa es la contratista de un centro de ese titular.
        //
        // Asignación de Cartera (§ 6 de contratos, bajas por ausencia): un Cliente empresarial fuera de
        // la cartera no aparece en el selector, así que su ausencia en "deseados" no es un desmarcado
        // y nunca cierra la arista. Las bajas se calculan sobre lo que el usuario pudo desmarcar: lo que enseñó el formulario.
        var clientesVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        var bajas = actualesClienteIds
            .Where(id => mostrados.Contains(id) && !deseados.Contains(id) && (clientesVisibles is null || clientesVisibles.Contains(id)))
            .ToList();

        foreach (var clienteId in bajas)
            if (await guardDeCierre.TieneOperacionVivaAsync(empresa.Id, clienteId, cancellationToken))
                return Result.Fallo(Error.Crear(
                    "Empresa.AristaConOperacionViva",
                    "No podemos desvincular a este Cliente: la empresa todavía tiene centros o trabajadores activos con él. Retira primero esa operación."));

        foreach (var clienteId in bajas)
            await relacionEmpresarialRepositorio.CerrarVigenteAsync(empresa.Id, clienteId, ahora, cancellationToken);

        foreach (var clienteId in clienteIdsNuevos)
            await relacionEmpresarialRepositorio.AgregarSiNoVigenteAsync(
                empresa.Id, clienteId, ahora, cancellationToken: cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
