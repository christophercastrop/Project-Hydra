using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;

/// <summary>
/// Atajo de DN-1 (a), decisión de Chris del 2026-12-05: «vincular como en otro contrato». Copia el Tenant TEC del contrato de
/// referencia: otro contrato de acceso del mismo Tenant TCE, visible para quien vincula, vinculado, no finalizado y con
/// la misma Empresa contratista; con varios, el más reciente (maqueta de Vincular aprobada, n.º 3, precisada por la decisión
/// del 2026-12-06, «Solo vigentes»), que elige el servidor y no la petición. Sin referencia vigente no hay atajo: el Gestor
/// CAE busca por CIF (<see cref="VincularTenantContratistaCommand"/>), que gasta límite. Con la Empresa contratista
/// bloqueada (<see cref="IBloqueoEmpresaContratistaDelAtajo"/>) se relee la referencia y se comprueba que el CIF sigue
/// siendo el confirmado. Esta lectura local bajo RLS no consume el límite de cotejos entre Tenants. El
/// identificador del Tenant TEC sale de la fila de referencia, nunca de la petición. Antes de copiarlo, el predicado
/// <see cref="ITenantTecDeReferenciaElegible"/> confirma que ese Tenant TEC sigue siendo elegible con la regla del vínculo
/// por CIF; si no, «sin coincidencia». La pantalla enseña cuál será la referencia con
/// <c>ObtenerContratosReferenciaVinculoQuery</c>, con la misma regla (<see cref="ReferenciaVinculo"/>).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record VincularComoEnContratoCommand(Guid ContratoAccesoId, Guid Version, string CifConfirmado) : ICommand, IComandoInbound;

public class VincularComoEnContratoCommandValidator : AbstractValidator<VincularComoEnContratoCommand>
{
    public VincularComoEnContratoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.CifConfirmado).NotEmpty();
    }
}

/// <summary>El contrato de referencia del atajo: una sola regla para la Query que lo enseña y el Command que lo usa.</summary>
public static class ReferenciaVinculo
{
    /// <summary>
    /// Entre los contratos visibles para el actor (<see cref="ContratoAccesoAutorizacion.VisiblesAsync"/>), distintos de
    /// <paramref name="contratoId"/>, vinculados con <paramref name="empresaContratistaId"/> como Empresa contratista y no
    /// finalizados (<see cref="ContratoVinculadoSinFinalizar.ReferenciaDelAtajo"/>: la rama del contrato de la guarda del
    /// CIF, sin la de participación, cuyo Tenant TEC sería el de otra Empresa contratista),
    /// el más reciente: el de fecha de inicio más tardía; a igual fecha, el creado después.
    /// </summary>
    public static async Task<ContratoAcceso?> MasRecienteAsync(
        IQueryable<ContratoAcceso> contratos, Guid contratoId, Guid empresaContratistaId, IAlcanceDatosService alcanceDatos,
        CancellationToken cancellationToken)
    {
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratos, alcanceDatos, cancellationToken);
        return await visibles
            .Where(ContratoVinculadoSinFinalizar.ReferenciaDelAtajo(empresaContratistaId))
            .Where(c => c.Id != contratoId)
            .OrderByDescending(c => c.FechaInicio).ThenByDescending(c => c.CreadoEnUtc).ThenByDescending(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}

/// <summary>
/// Como <see cref="VincularTenantContratistaCommandHandler"/>, comprueba la capacidad, el lado de gestión y el ámbito efectivo
/// sobre el Cliente empresarial del contrato. Un contrato no visible da el mismo error que uno inexistente. Solo se busca
/// la referencia entre los contratos visibles para quien vincula.
/// <para>
/// Primero se averigua, sin rastrear, la Empresa contratista del contrato visible (no cambia nunca: solo la fija
/// <see cref="ContratoAcceso.Crear"/>). Se exige la versión vista antes de bloquear la Empresa. Bajo el bloqueo (<see cref="IBloqueoEmpresaContratistaDelAtajo"/>),
/// se invalida el ámbito efectivo memoizado, se relee el contrato y se comprueban de nuevo su visibilidad, «ya vinculado», la
/// Version, que el contrato siga abierto (<see cref="ContratoAcceso.EstaAbierto"/>, R3-02) y la referencia vigente. Si la referencia dejó de estar vigente mientras se esperaba el bloqueo, la respuesta es
/// <see cref="SinReferencia"/>, la misma que sin referencia: la pantalla la lleva a la búsqueda por CIF. Finalizar la
/// referencia no toma ese bloqueo: si se confirma entre esa lectura y la comprobación de elegibilidad, la función de la
/// base (que desde <c>AcotaLecturasYReferenciaInbound</c> rechaza la referencia en estado final) responde que no, y la
/// respuesta es la de un Tenant TEC no elegible. Falla cerrada: no se vincula.
/// </para>
/// </summary>
public class VincularComoEnContratoCommandHandler(
    IContratoAccesoRepository repositorio, IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound, ITenantTecDeReferenciaElegible elegibilidad,
    IBloqueoEmpresaContratistaDelAtajo bloqueoEmpresa, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<VincularComoEnContratoCommand, Result>
{
    public static readonly Error SinReferencia = Error.Crear(
        "ContratoAcceso.SinContratoDeReferencia",
        "No tienes ningún otro contrato vinculado y no finalizado con la misma Empresa contratista.");

    public async Task<Result> Handle(VincularComoEnContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratosContext.ContratosAcceso, alcanceDatos, cancellationToken);
        var empresaContratista = await visibles
            .Where(c => c.Id == request.ContratoAccesoId)
            .Select(c => (Guid?)c.EmpresaContratistaId)
            .FirstOrDefaultAsync(cancellationToken);
        if (empresaContratista is not { } empresaContratistaId)
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        return await bloqueoEmpresa.EjecutarConEmpresaBloqueadaAsync(
            empresaContratistaId, ct => VincularBajoBloqueoAsync(request, empresaContratistaId, ct), cancellationToken);
    }

    private async Task<Result> VincularBajoBloqueoAsync(VincularComoEnContratoCommand request, Guid empresaContratistaId, CancellationToken cancellationToken)
    {
        // Tras la espera del bloqueo se recalcula el ámbito efectivo para comprobar la visibilidad del contrato (issue #2118).
        invalidadorAlcance.Invalidar();

        var contrato = await repositorio.ObtenerPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || contrato.EmpresaContratistaId != empresaContratistaId
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);
        // «Ya vinculado» antes de comparar versiones: es un resultado propio (maqueta de Vincular, n.º 14) aunque la pantalla
        // tuviera una Version anterior, que es lo normal si otra persona acaba de vincularlo.
        if (contrato.TenantContratistaId is not null)
            return Result.Fallo(VinculoTenantContratistaErrores.YaVinculado);
        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);
        // R3-02: Chris prohibió el 2026-12-10 vincular por CIF un contrato Cancelado o Finalizado, y la coordinación lo
        // extendió al atajo el 2026-12-11 porque comparten causa (auditoría Inbound multi-Tenant, R3-02); la pantalla ya
        // solo ofrece Vincular a un contrato abierto. Mismo predicado y mismo error que el vínculo por CIF; leído con la Empresa bloqueada, y un cierre concurrente renueva la Version, que el
        // guardado de EF comprueba.
        if (!contrato.EstaAbierto)
            return Result.Fallo(VinculoTenantContratistaErrores.ContratoCerrado);

        // Leída después del bloqueo: una referencia que se finalizó y un CIF que se corrigió mientras se esperaba ya no valen.
        var referencia = await ReferenciaVinculo.MasRecienteAsync(
            contratosContext.ContratosAcceso, contrato.Id, empresaContratistaId, alcanceDatos, cancellationToken);
        if (referencia?.TenantContratistaId is not { } tenantContratista)
            return Result.Fallo(SinReferencia);

        // La referencia mostrada pudo finalizar y ser sustituida por otra tras un cambio de CIF.
        if (!await bloqueoEmpresa.CoincideCifAsync(empresaContratistaId, request.CifConfirmado, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.CifModificado);

        // El Tenant TEC de la referencia tiene que seguir siendo elegible con la regla del vínculo por CIF (suspendido, ya no
        // participante o de plataforma no valen): si no, la misma respuesta que daría el vínculo por CIF, sin más detalle.
        if (!await elegibilidad.EsElegibleAsync(referencia.Id, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);

        // El dominio repite «no el propio Tenant» y «una sola vez»; la base, con el CHECK y el disparador de una sola vez.
        contrato.VincularTenantContratista(tenantContratista);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
