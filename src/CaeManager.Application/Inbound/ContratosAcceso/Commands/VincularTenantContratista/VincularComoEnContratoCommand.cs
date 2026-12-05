using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;

/// <summary>
/// Atajo de DN-1 (a), decisión de Chris del 2026-12-05: «vincular como en el contrato X». Copia el Tenant TEC de otro contrato
/// de acceso del mismo Tenant TCE que ya está vinculado y tiene la misma Empresa contratista. Es una lectura del propio Tenant
/// (por la RLS, sin función nueva y sin cotejo de CIF, así que no cuenta para sus límites): el identificador del Tenant TEC
/// no lo trae la petición, sale de la fila del contrato de referencia. Los contratos que valen como referencia los da
/// <c>ObtenerContratosReferenciaVinculoQuery</c>.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record VincularComoEnContratoCommand(Guid ContratoAccesoId, Guid ContratoReferenciaId, Guid Version = default) : ICommand, IComandoInbound;

public class VincularComoEnContratoCommandValidator : AbstractValidator<VincularComoEnContratoCommand>
{
    public VincularComoEnContratoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.ContratoReferenciaId).NotEmpty();
    }
}

/// <summary>
/// La misma autoridad que <see cref="VincularTenantContratistaCommandHandler"/> sobre los dos contratos: capacidad, lado de
/// gestión y cartera del Cliente empresarial de cada uno, con el mismo error para uno fuera de cartera, de otro Tenant o
/// inexistente. La referencia tiene que estar vinculada y tener la misma Empresa contratista; si no, un único error que no
/// distingue entre los dos motivos.
/// </summary>
public class VincularComoEnContratoCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<VincularComoEnContratoCommand, Result>
{
    public static readonly Error ReferenciaNoValida = Error.Crear(
        "ContratoAcceso.ReferenciaVinculoNoValida",
        "El contrato de referencia tiene que estar vinculado y ser con la misma Empresa contratista.");

    public async Task<Result> Handle(VincularComoEnContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var contrato = await repositorio.ObtenerPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);
        var referencia = await repositorio.ObtenerPorIdAsync(request.ContratoReferenciaId, cancellationToken);
        if (referencia is null || !await ContratoAccesoAutorizacion.VisibleAsync(referencia.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);
        if (contrato.TenantContratistaId is not null)
            return Result.Fallo(VinculoTenantContratistaErrores.YaVinculado);
        if (referencia.Id == contrato.Id || referencia.EmpresaContratistaId != contrato.EmpresaContratistaId
            || referencia.TenantContratistaId is not { } tenantContratista)
            return Result.Fallo(ReferenciaNoValida);

        // El dominio repite «no el propio Tenant» y «una sola vez»; la base, con el CHECK y el disparador de una sola vez.
        contrato.VincularTenantContratista(tenantContratista);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
