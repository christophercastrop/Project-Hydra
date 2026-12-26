using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Application.RelacionesEmpresariales;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;

/// <summary>
/// Una Relación Empresarial vigente solo se cierra por ausencia si su contraparte estaba marcada en el
/// formulario y sigue en el ámbito efectivo en el momento de guardar. Una contraparte que ya se mostraba
/// marcada tampoco es un alta: si al guardar ya no está entre las vigentes (otra persona la cerró o la
/// contraparte se eliminó), se deja como está. Omitir los IDs mostrados de un eje desactiva las bajas por
/// ausencia en ese eje y hace que todo lo marcado que no esté vigente cuente como alta.
/// </summary>
[AreaDelEncargo("Subcontratas")]
public record EditarSubcontrataCommand(
    Guid Id, string RazonSocial, string? Cif, IReadOnlyList<Guid> ClienteIds, IReadOnlyList<Guid> EmpresaIds,
    Guid Version = default,
    IReadOnlyList<Guid>? ClientesEmpresarialesMostrados = null,
    IReadOnlyList<Guid>? EmpresasPropiasMostradas = null) : ICommand;

public class EditarSubcontrataCommandValidator : AbstractValidator<EditarSubcontrataCommand>
{
    public EditarSubcontrataCommandValidator()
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
    }
}

public class EditarSubcontrataCommandHandler(
    IEmpresaRepository repositorio,
    IRelacionEmpresarialRepository relacionEmpresarialRepositorio,
    IEmpresasQueryContext empresasContext,
    IGuardDeCierreDeArista guardDeCierre,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork,
    ITenantActual tenantActual, IOutboundCerradoTenantTec outboundCerrado,
    IUsoCifEmpresaContratista? usoCifEmpresaContratista)
    : IRequestHandler<EditarSubcontrataCommand, Result>
{
    public async Task<Result> Handle(EditarSubcontrataCommand request, CancellationToken cancellationToken)
    {
        var subcontrata = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (subcontrata is null || !await alcanceDatos.SubcontrataParaGestionVisibleAsync(subcontrata.Id, cancellationToken))
            return Result.Fallo(NoEncontrada);

        if (ConcurrenciaOptimista.Verificar(subcontrata, request.Version, "esta subcontrata") is { } conflicto)
            return Result.Fallo(conflicto);

        if (await DuplicadosEmpresa.ComprobarEdicionAsync(repositorio, alcanceDatos, request.RazonSocial,
                request.Cif, request.Id, "Subcontrata", cancellationToken) is { } duplicado)
            return Result.Fallo(duplicado);

        // DECISION_LOG 2026-12-05: el mismo CIF que edita EditarEmpresaCommand, con la misma guarda, antes de tocar la
        // Empresa: un rechazo no deja el CIF nuevo en memoria. Si el CIF cambia, la comprobación y la escritura van en una
        // transacción con los contratos bloqueados.
        return await DuplicadosEmpresa.EscribirConGuardaDeCifAsync(
            usoCifEmpresaContratista, subcontrata, request.Cif, ct => EscribirAsync(request, subcontrata, ct), cancellationToken);
    }

    private static Error NoEncontrada => Error.Crear("Subcontrata.NoEncontrada", "No encontramos esta subcontrata.");

    private async Task<Result> EscribirAsync(EditarSubcontrataCommand request, Empresa subcontrata, CancellationToken cancellationToken)
    {
        // Bajo los bloqueos de un cambio de CIF el alcance llega sin memoizar: una Asignación de Cartera revocada mientras se
        // esperaba ya no vale (issue #2118). Sin cambio de CIF repite la comprobación de arriba con lo memoizado.
        if (!await alcanceDatos.SubcontrataParaGestionVisibleAsync(subcontrata.Id, cancellationToken))
            return Result.Fallo(NoEncontrada);

        subcontrata.ActualizarComoSubcontrata(request.RazonSocial, request.Cif);

        var ahora = DateTime.UtcNow;

        // F4.2c — una sola lectura clasificada da los dos ejes de "actuales"
        // (ver ContrapartesVigentes): EmpresaPropiaIds para el diff de
        // EmpresaIds, ClienteIds para el de ClienteIds. Una contraparte OPACA
        // (soft-deleted o no clasificable) no entra en ningún eje y por tanto
        // jamás se cierra por ausencia. Los IDs mostrados delimitan cuáles de
        // las contrapartes vigentes pudo desmarcar el usuario.
        var contrapartes = await relacionEmpresarialRepositorio.ObtenerContrapartesVigentesAsync(subcontrata.Id, cancellationToken);

        var empresaIdsDeseados = request.EmpresaIds.Distinct().ToHashSet();
        var empresaIdsActuales = contrapartes.EmpresaPropiaIds.ToHashSet();

        // Lo que el formulario ya enseñaba marcado no es nuevo: si ya no está entre las vigentes, se deja como está.
        var empresaIdsNuevos = empresaIdsDeseados.Except(empresaIdsActuales).Except(request.EmpresasPropiasMostradas ?? []).ToList();
        // Asignación de Cartera: una vinculación nueva fuera de la cartera es una escritura sobre esa
        // Empresa o ese Cliente empresarial, así que «no existe» (lo mismo para ClienteIds abajo).
        if (await empresasContext.Empresas.Where(e => empresaIdsNuevos.Contains(e.Id)).CountAsync(cancellationToken) != empresaIdsNuevos.Count
            || !await alcanceDatos.TodasLasEmpresasParaGestionVisiblesAsync(empresaIdsNuevos, cancellationToken))
            return Result.Fallo(Error.Crear("Subcontrata.EmpresaNoEncontrada", "Alguna de las empresas seleccionadas no existe."));

        var clienteIdsDeseados = request.ClienteIds.Distinct().ToHashSet();
        var clienteIdsActuales = contrapartes.ClienteIds.ToHashSet();

        var clienteIdsNuevos = clienteIdsDeseados.Except(clienteIdsActuales).Except(request.ClientesEmpresarialesMostrados ?? []).ToList();

        // EP-4, aplicada en D3, y DN-7: D5 abre las Subcontratas al Tenant TEC, pero una Relación Empresarial nueva con un Cliente
        // empresarial es un alta de Outbound, cerrada al Tenant TEC participante sin línea Outbound, como en
        // EditarEmpresaCommandHandler. Quitar Clientes empresariales (bajas), cambiar las Empresas y editar la identidad
        // siguen abiertos, así que la guarda va aquí, sobre el diff, y no en el pipeline. Falla cerrado sin Tenant activo.
        if (clienteIdsNuevos.Count > 0
            && (tenantActual.TenantId is not { } tenantId
                || await outboundCerrado.EstaCerradoAsync(tenantId, cancellationToken)))
            return Result.Fallo(ErroresLimiteTenantTec.OutboundCerrado);

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        if (await empresasContext.Empresas.Where(e => clienteIdsNuevos.Contains(e.Id)).CountAsync(cancellationToken) != clienteIdsNuevos.Count
            || !await alcanceDatos.TodosLosClientesVisiblesAsync(clienteIdsNuevos, cancellationToken))
            return Result.Fallo(Error.Crear("Subcontrata.ClienteNoEncontrado", "Alguno de los Clientes seleccionados no existe."));

        // PD-1: se BLOQUEA, no se arrastra. Los dos guards van ANTES de
        // cualquier mutación de aristas: si el segundo bloqueara después de que el
        // primero ya hubiera cerrado aristas, el rechazo dependería de que
        // nadie llame a SaveChanges por el camino — una garantía que no está
        // escrita en ningún sitio y que el próximo que edite este handler no
        // tiene por qué conocer.
        //
        // Se evalúan sobre las BAJAS calculadas, nunca sobre el conjunto de
        // contrapartes: una contraparte opaca no origina baja y por tanto
        // tampoco bloqueo (invariante de F4.2c).
        //
        // El pipeline invalida el ámbito efectivo al comenzar el Command. Se cruza ese ámbito con
        // lo que el formulario mostró: una ampliación de cartera entre lectura y guardado no es una baja.
        var clientesVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        var empresasGestionables = await alcanceDatos.ObtenerEmpresaIdsParaGestionAsync(cancellationToken);
        var bajasDeCliente = clienteIdsActuales
            .Intersect(request.ClientesEmpresarialesMostrados ?? [])
            .Except(clienteIdsDeseados)
            .Where(id => clientesVisibles is null || clientesVisibles.Contains(id))
            .ToList();

        // La segunda es la arista de PD-4 (subcontrata → contratista): la que
        // el guard de F5 § 5.4(a), formulado sobre Centros, no podía ver —
        // para ese par no existe ni puede existir una fila de Centro—. Era un
        // clic: abrir la ficha, desmarcar la contratista, guardar.
        var bajasDeEmpresa = empresaIdsActuales
            .Intersect(request.EmpresasPropiasMostradas ?? [])
            .Except(empresaIdsDeseados)
            .Where(id => empresasGestionables is null || empresasGestionables.Contains(id))
            .ToList();

        foreach (var contraparteId in bajasDeCliente.Concat(bajasDeEmpresa))
            if (await guardDeCierre.TieneOperacionVivaAsync(subcontrata.Id, contraparteId, cancellationToken))
                return Result.Fallo(Error.Crear(
                    "Subcontrata.AristaConOperacionViva",
                    "No podemos desvincular esta relación: la subcontrata todavía tiene trabajadores asignados a centros de esa empresa. Retira primero las asignaciones."));

        // RazonSocial/Cif no tocan la arista; los diffs de EmpresaIds/
        // ClienteIds sí. Una baja NO re-resuelve retroactivamente el
        // enmarcadaEn de relaciones Subcontrata→Cliente ya existentes — eso
        // sería editar una relación in situ, y el modelo es append-only;
        // solo las relaciones NUEVAS de esta edición usan el enmarcadaEn
        // resuelto aquí.
        foreach (var clienteId in bajasDeCliente)
            await relacionEmpresarialRepositorio.CerrarVigenteAsync(subcontrata.Id, clienteId, ahora, cancellationToken);

        foreach (var empresaId in bajasDeEmpresa)
            await relacionEmpresarialRepositorio.CerrarVigenteAsync(subcontrata.Id, empresaId, ahora, cancellationToken);

        // El candidato a enmarcadaEn de una nueva Relación Empresarial con un Cliente empresarial
        // se busca en el conjunto final de Empresas propias vinculadas, incluidas las que ya estaban
        // vinculadas y se conservan aunque el formulario no las mostrara. Una que seguía marcada y otra persona cerró no cuenta.
        var empresaIdsFinales = empresaIdsActuales.Except(bajasDeEmpresa).Union(empresaIdsNuevos).ToHashSet();
        foreach (var clienteId in clienteIdsNuevos)
        {
            var enmarcadaEnId = await relacionEmpresarialRepositorio.ObtenerCandidatoUnicoParaEnmarcarAsync(
                empresaIdsFinales, clienteId, cancellationToken);
            await relacionEmpresarialRepositorio.AgregarSiNoVigenteAsync(
                subcontrata.Id, clienteId, ahora, enmarcadaEnId, cancellationToken);
        }

        foreach (var empresaId in empresaIdsNuevos)
            await relacionEmpresarialRepositorio.AgregarSiNoVigenteAsync(
                subcontrata.Id, empresaId, ahora, cancellationToken: cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
