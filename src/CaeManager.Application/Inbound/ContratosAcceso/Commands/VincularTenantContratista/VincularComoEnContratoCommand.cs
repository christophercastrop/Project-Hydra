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
/// referencia: otro contrato de acceso del mismo Tenant TCE, en la cartera de quien vincula, ya vinculado y con la misma
/// Empresa contratista; con varios, el más reciente (maqueta de Vincular aprobada, n.º 3), que elige el servidor y no la
/// petición. Es una lectura del propio Tenant por la RLS, sin función nueva y sin búsqueda por CIF, así que no gasta los
/// límites del cotejo: el identificador del Tenant TEC sale de la fila de referencia, nunca de la petición. La pantalla
/// enseña cuál será con <c>ObtenerContratosReferenciaVinculoQuery</c>, con la misma regla (<see cref="ReferenciaVinculo"/>).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record VincularComoEnContratoCommand(Guid ContratoAccesoId, Guid Version = default) : ICommand, IComandoInbound;

public class VincularComoEnContratoCommandValidator : AbstractValidator<VincularComoEnContratoCommand>
{
    public VincularComoEnContratoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
    }
}

/// <summary>El contrato de referencia del atajo: una sola regla para la Query que lo enseña y el Command que lo usa.</summary>
public static class ReferenciaVinculo
{
    /// <summary>
    /// Entre los contratos visibles para el actor (<see cref="ContratoAccesoAutorizacion.VisiblesAsync"/>), distintos de
    /// <paramref name="contratoId"/>, vinculados y con <paramref name="empresaContratistaId"/>, el más reciente: el de fecha de
    /// inicio más tardía; a igual fecha, el creado después.
    /// </summary>
    public static async Task<ContratoAcceso?> MasRecienteAsync(
        IQueryable<ContratoAcceso> contratos, Guid contratoId, Guid empresaContratistaId, IAlcanceDatosService alcanceDatos,
        CancellationToken cancellationToken)
    {
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratos, alcanceDatos, cancellationToken);
        return await visibles
            .Where(c => c.Id != contratoId && c.EmpresaContratistaId == empresaContratistaId && c.TenantContratistaId != null)
            .OrderByDescending(c => c.FechaInicio).ThenByDescending(c => c.CreadoEnUtc).ThenByDescending(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}

/// <summary>
/// La misma autoridad que <see cref="VincularTenantContratistaCommandHandler"/>: capacidad, lado de gestión y cartera del
/// Cliente empresarial del contrato, con el mismo error fuera de cartera que para un contrato inexistente; la referencia se
/// busca solo entre los contratos de la cartera de quien vincula.
/// </summary>
public class VincularComoEnContratoCommandHandler(
    IContratoAccesoRepository repositorio, IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<VincularComoEnContratoCommand, Result>
{
    public static readonly Error SinReferencia = Error.Crear(
        "ContratoAcceso.SinContratoDeReferencia",
        "No tienes ningún otro contrato vinculado con la misma Empresa contratista.");

    public async Task<Result> Handle(VincularComoEnContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var contrato = await repositorio.ObtenerPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);
        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);
        if (contrato.TenantContratistaId is not null)
            return Result.Fallo(VinculoTenantContratistaErrores.YaVinculado);

        var referencia = await ReferenciaVinculo.MasRecienteAsync(
            contratosContext.ContratosAcceso, contrato.Id, contrato.EmpresaContratistaId, alcanceDatos, cancellationToken);
        if (referencia?.TenantContratistaId is not { } tenantContratista)
            return Result.Fallo(SinReferencia);

        // El dominio repite «no el propio Tenant» y «una sola vez»; la base, con el CHECK y el disparador de una sola vez.
        contrato.VincularTenantContratista(tenantContratista);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
