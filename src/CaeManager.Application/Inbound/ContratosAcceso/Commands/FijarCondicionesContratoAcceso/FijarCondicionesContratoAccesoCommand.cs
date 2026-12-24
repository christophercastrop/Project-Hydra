using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;

/// <summary>
/// Fija de una vez el tipo, la propia actividad, el nivel máximo de subcontrata y los cupos del contrato (B-05). Sustituye
/// las condiciones enteras: lo que llega en null queda sin fijar (o, en un cupo, sin límite). Es un comando aparte de
/// <c>ActualizarContratoAccesoCommand</c> para que una edición del fin o de las notas nunca borre unas condiciones que no
/// conoce. Solo en un contrato Pendiente de confirmar o Activo (<c>ContratoAcceso.FijarCondiciones</c>), y solo si cambia
/// algo: unas condiciones idénticas a las que ya tiene responden <c>ContratoAcceso.SinCambios</c> sin guardar.
/// Con <c>FijaNombre</c> cambia también el nombre del contrato, o lo quita si <c>Nombre</c> va vacío. En un contrato general, lo
/// fijado vale para todas sus Empresas contratistas.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record FijarCondicionesContratoAccesoCommand(Guid Id, CondicionesContratoAccesoDatos Condiciones, Guid Version) : ICommand, IComandoInbound
{
    /// <summary>Sin marcar, el nombre se conserva: así un llamador que no lo conoce no lo borra.</summary>
    public bool FijaNombre { get; init; }
    public string? Nombre { get; init; }
}

public class FijarCondicionesContratoAccesoCommandValidator : AbstractValidator<FijarCondicionesContratoAccesoCommand>
{
    public FijarCondicionesContratoAccesoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
        RuleFor(c => c.Nombre).Must(n => n is null || n.Trim().Length <= ContratoAcceso.LongitudMaximaNombre)
            .WithMessage(ContratoAccesoErrores.NombreDemasiadoLargo.Mensaje);
        RuleFor(c => c.Condiciones).NotNull().SetValidator(new CondicionesContratoAccesoDatosValidator());
    }
}

public class FijarCondicionesContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound,
    ITransaccionDeComando transaccion, IInvalidadorAlcance invalidador, IContratosAccesoQueryContext consultas,
    ITenantActual tenantActual, ICurrentUserService usuario, TimeProvider reloj)
    : IRequestHandler<FijarCondicionesContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(FijarCondicionesContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenant || tenant == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);
        return await transaccion.EjecutarAsync(ct => FijarAsync(request, tenant, actor, ct), cancellationToken);
    }

    private async Task<Result> FijarAsync(FijarCondicionesContratoAccesoCommand request, Guid tenant, Guid actor,
        CancellationToken cancellationToken)
    {
        var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(request.Id, repositorio,
            alcanceDatos, invalidador, cancellationToken, conParticipaciones: true);
        if (contrato is null || contrato.TenantId != tenant || tenantActual.TenantId != tenant
            || !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, cancellationToken))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);

        var condiciones = (request.Condiciones ?? new CondicionesContratoAccesoDatos()).ADominio();
        if (!condiciones.EsExitoso)
            return Result.Fallo(condiciones.Error);

        if (request.FijaNombre && request.Nombre?.Trim().Length > ContratoAcceso.LongitudMaximaNombre)
            return Result.Fallo(ContratoAccesoErrores.NombreDemasiadoLargo);
        // Quitar el nombre no puede dejar dos contratos sin distinguir, igual que en el alta. El Centro ya está bloqueado.
        if (request.FijaNombre && string.IsNullOrWhiteSpace(request.Nombre) && contrato.Nombre is not null
            && await ContratoGeneral.HayOtroVigenteAsync(consultas.ContratosAcceso, contrato.CentroId, contrato.EmpresaContratistaId,
                contrato.Id, DiaDeNegocio.De(reloj.GetUtcNow()), cancellationToken))
            return Result.Fallo(ContratoAccesoErrores.NombreObligatorio);

        try
        {
            // Sin cambio no hay acción que auditar: se rechaza en vez de dar un éxito que no deja fila de auditoría.
            var cambianCondiciones = contrato.FijarCondiciones(condiciones.Valor);
            var cambiaNombre = request.FijaNombre && contrato.Renombrar(request.Nombre);
            if (!cambianCondiciones && !cambiaNombre)
                return Result.Fallo(ContratoAccesoErrores.SinCambios);
            await ContratoGeneral.PropagarAsync(contrato, OrigenCambioVigencia.Edicion, actor, reloj.GetUtcNow().UtcDateTime,
                repositorio, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
        }

        if (await ContratoGeneral.GuardarAsync(contrato, unitOfWork, cancellationToken) is { } choque)
            return Result.Fallo(choque);

        return Result.Exito();
    }
}
