using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;

public enum AccionSuspensionContrato
{
    Suspender = 1,
    Reanudar = 2,
}

/// <summary>La acción es explícita. Reintentar una orden nunca invierte el cambio anterior.</summary>
[AreaDelEncargo("ContratosAcceso")]
public record CambiarSuspensionContratoAccesoCommand(Guid Id, AccionSuspensionContrato Accion, Guid Version)
    : ICommand, IComandoInbound;

public class CambiarSuspensionContratoAccesoCommandValidator : AbstractValidator<CambiarSuspensionContratoAccesoCommand>
{
    public CambiarSuspensionContratoAccesoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
        RuleFor(c => c.Accion).IsInEnum();
    }
}

public class CambiarSuspensionContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IContratosAccesoQueryContext consultas, IAlcanceDatosService alcance,
    IUnitOfWork unidad, ICurrentUserService usuario, IAutorizacionInbound autorizacion, IInvalidadorAlcance invalidador,
    ITransaccionDeComando transaccion, IEstadoCumplimientoInboundQueryContext lectura,
    IEstadoCumplimientoInboundContext escritura, TimeProvider reloj)
    : IRequestHandler<CambiarSuspensionContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(CambiarSuspensionContratoAccesoCommand request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        return await transaccion.EjecutarAsync(dentro => AplicarAsync(request, dentro), ct);
    }

    private async Task<Result> AplicarAsync(CambiarSuspensionContratoAccesoCommand request, CancellationToken ct)
    {
        var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(request.Id, repositorio, alcance, invalidador, ct);
        if (contrato is null)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);
        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);
        if (await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);

        if (request.Accion == AccionSuspensionContrato.Reanudar
            && !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, ct))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);

        try
        {
            switch (request.Accion)
            {
                case AccionSuspensionContrato.Suspender: contrato.Suspender(); break;
                case AccionSuspensionContrato.Reanudar: contrato.Reanudar(); break;
                default: return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida("La acción de suspensión no es válida."));
            }
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        // El suscriptor puede leer el contrato ya reanudado. Guardamos el corte en la
        // misma transacción, bajo el mismo bloqueo de revisiones que el suscriptor.
        await escritura.SerializarRecalculoAsync(contrato.Id);
        var vigencias = lectura.VigenciasCumplimientoInbound.AsNoTracking()
            .Where(v => v.ContratoAccesoId == contrato.Id).OrderByDescending(v => v.Revision);
        var ultima = await vigencias.FirstOrDefaultAsync(ct);
        var hoy = DiaDeNegocio.Hoy(reloj);
        var anterior = ultima?.FechaEfecto == hoy
            ? await vigencias.FirstOrDefaultAsync(v => v.FechaEfecto < hoy, ct) : null;
        if (VigenciaCumplimientoInbound.Observar(contrato, hoy, ultima, anterior) is { } nueva)
            escritura.Agregar(nueva);

        await unidad.SaveChangesAsync(ct);
        return Result.Exito();
    }
}
