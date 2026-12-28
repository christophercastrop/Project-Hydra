using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;

/// <summary>Errores de añadir y quitar Actividades de un contrato de acceso (B15b-5).</summary>
public static class ActividadContratoErrores
{
    /// <summary>Un único error para «no existe» y «no lo ves», como <see cref="ContratoAccesoErrores.NoEncontrado"/>.</summary>
    public static Error NoEncontrada =>
        Error.Crear("ActividadContrato.NoEncontrada", "La Actividad del contrato de acceso no existe o no tienes acceso.");

    public static Error ActividadNoEncontrada =>
        Error.Crear("ActividadContrato.ActividadNoEncontrada", "La Actividad no existe en el catálogo.");

    /// <summary>La misma Actividad valdría dos veces el mismo día en el contrato (restricción de exclusión, 23P01).</summary>
    public static Error Solapada =>
        Error.Crear("ActividadContrato.Solapada", "Esa Actividad ya está en el contrato en alguna de esas fechas.");

    public static Error Invalida(string mensaje) => Error.Crear("ActividadContrato.Invalida", mensaje);
}

/// <summary>
/// Añade una Actividad del catálogo base a un contrato de acceso (B15b-5, P-11): sin primer día vale desde el inicio del
/// contrato si aún no ha empezado y desde hoy si ya empezó; con primer día, hoy como pronto y no antes del inicio del contrato
/// (<see cref="ActividadContrato.Anadir(ContratoAcceso, ActividadCatalogo, Guid, DateOnly, DateOnly)"/>). Solo en un contrato
/// abierto y sin pasar de su fin contratado (<see cref="ContratoAcceso.ExigirAjustable"/>). Responde el Id de la Actividad del
/// contrato.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record AnadirActividadContratoCommand(Guid ContratoAccesoId, Guid ActividadId, DateOnly? VigenteDesde = null)
    : ICommand<Guid>, IComandoInbound;

public class AnadirActividadContratoCommandValidator : AbstractValidator<AnadirActividadContratoCommand>
{
    public AnadirActividadContratoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.ActividadId).NotEmpty();
    }
}

public class AnadirActividadContratoCommandHandler(
    IContratoAccesoRepository contratos, IActividadContratoRepository actividades, ICatalogoBaseQueryContext catalogo,
    IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService, ITransaccionDeComando transaccion,
    IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual, IInvalidadorAlcance invalidador, IContratosAccesoQueryContext consultas)
    : IRequestHandler<AnadirActividadContratoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(AnadirActividadContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenant || tenant == Guid.Empty)
            return Result.Fallo<Guid>(ContratoAccesoErrores.NoEncontrado);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId || usuarioId == Guid.Empty)
            return Result.Fallo<Guid>(ContratoAccesoErrores.SinUsuario);

        var id = Guid.Empty;
        // En una transacción para que un choque con la exclusión por periodo (23P01) deshaga y vacíe el contexto: el alta
        // rechazada no queda pendiente para el siguiente guardado del circuito.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            // Bloqueado frente al cierre hasta el COMMIT: un cierre en curso se espera y entonces el contrato se lee cerrado.
            var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(request.ContratoAccesoId,
                contratos, alcanceDatos, invalidador, ct, bloquearCierre: true);
            if (contrato is null || contrato.TenantId != tenant || tenantActual.TenantId != tenant
                || !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, ct))
                return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
            if (await currentUserService.ObtenerUsuarioActualIdAsync() != usuarioId
                || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct))
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

            var actividad = await catalogo.CatalogoActividades.FirstOrDefaultAsync(a => a.Id == request.ActividadId, ct);
            if (actividad is null)
                return Result.Fallo(ActividadContratoErrores.ActividadNoEncontrada);

            var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
            try
            {
                // Contrato abierto y primer día sin pasar de su fin contratado; sin primer día, el inicio del contrato o hoy.
                contrato.ExigirAjustable(PrimerDiaDelAlta(contrato, request.VigenteDesde, hoy), null);
            }
            catch (InvalidOperationException ex)
            {
                return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
            }
            catch (ArgumentException ex)
            {
                return Result.Fallo(ActividadContratoErrores.Invalida(ex.Message));
            }

            ActividadContrato enContrato;
            try
            {
                enContrato = AltaEnContrato(contrato, actividad, usuarioId, request.VigenteDesde, hoy);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Result.Fallo(ActividadContratoErrores.Invalida(ex.Message));
            }

            actividades.Agregar(enContrato);
            try
            {
                await unitOfWork.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (RetirarConFechaContrato.EsSolape(ex))
            {
                return Result.Fallo(ActividadContratoErrores.Solapada);
            }

            id = enContrato.Id;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido ? Result.Fallo<Guid>(resultado.Error) : Result.Exito(id);
    }

    /// <summary>
    /// El primer día con que se da de alta una Actividad (P-11, decisión del 2026-12-08): el pedido, o, sin él, el inicio del
    /// contrato si aún no ha empezado y hoy si ya empezó. Nunca un día vivido: en un contrato ya empezado la Actividad vale
    /// desde hoy, no desde su inicio.
    /// </summary>
    internal static DateOnly PrimerDiaDelAlta(ContratoAcceso contrato, DateOnly? vigenteDesde, DateOnly hoy) =>
        vigenteDesde ?? (contrato.FechaInicio > hoy ? contrato.FechaInicio : hoy);

    /// <summary>
    /// Desde qué día vale una Actividad añadida (P-11). Con primer día, el dominio exige hoy o después y no antes del inicio del
    /// contrato. Sin primer día, vale desde el inicio del contrato si aún no ha empezado y desde hoy si ya empezó: nunca desde
    /// un inicio pasado, que reescribiría días vividos.
    /// </summary>
    internal static ActividadContrato AltaEnContrato(
        ContratoAcceso contrato, ActividadCatalogo actividad, Guid usuarioId, DateOnly? vigenteDesde, DateOnly hoy)
    {
        if (vigenteDesde is null && contrato.FechaInicio > hoy)
            return ActividadContrato.Anadir(contrato.Id, actividad, usuarioId);
        return ActividadContrato.Anadir(contrato, actividad, usuarioId, PrimerDiaDelAlta(contrato, vigenteDesde, hoy), hoy);
    }
}

/// <summary>
/// Quita una Actividad de su contrato de acceso (D-2, decisión del 2026-12-05): con <c>UltimoDia</c>, la cierra con ese
/// último día, hoy o futuro, nunca pasado (<see cref="ActividadContrato.Cerrar"/>); sin él, la anula, lo que solo cabe si aún
/// no ha empezado (<see cref="ActividadContrato.Anular"/>). Nunca se borra.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record QuitarActividadContratoCommand(Guid ActividadContratoId, DateOnly? UltimoDia, string Motivo, Guid Version)
    : ICommand, IComandoInbound;

public class QuitarActividadContratoCommandValidator : AbstractValidator<QuitarActividadContratoCommand>
{
    public QuitarActividadContratoCommandValidator()
    {
        RuleFor(c => c.ActividadContratoId).NotEmpty();
        RuleFor(c => c.Motivo).NotEmpty().MaximumLength(ActividadContrato.LongitudMaximaMotivoCierre);
    }
}

public class QuitarActividadContratoCommandHandler(
    IContratoAccesoRepository contratos, IActividadContratoRepository actividades, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual, IInvalidadorAlcance invalidador, IContratosAccesoQueryContext consultas, ITransaccionDeComando transaccion)
    : IRequestHandler<QuitarActividadContratoCommand, Result>
{
    public async Task<Result> Handle(QuitarActividadContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenant || tenant == Guid.Empty)
            return Result.Fallo(ActividadContratoErrores.NoEncontrada);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId || usuarioId == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);
        return await transaccion.EjecutarAsync(ct => QuitarAsync(request, tenant, usuarioId, ct), cancellationToken);
    }

    private async Task<Result> QuitarAsync(QuitarActividadContratoCommand request, Guid tenant, Guid usuarioId,
        CancellationToken cancellationToken)
    {
        var actividad = await actividades.ObtenerPorIdAsync(request.ActividadContratoId, cancellationToken);
        if (actividad is null)
            return Result.Fallo(ActividadContratoErrores.NoEncontrada);
        var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(actividad.ContratoAccesoId,
            contratos, alcanceDatos, invalidador, cancellationToken, bloquearCierre: true);
        if (contrato is null || contrato.TenantId != tenant || tenantActual.TenantId != tenant
            || !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, cancellationToken))
            return Result.Fallo(ActividadContratoErrores.NoEncontrada);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() != usuarioId
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        actividad = await actividades.ReleerPorIdAsync(request.ActividadContratoId, cancellationToken);
        if (actividad is null || actividad.ContratoAccesoId != contrato.Id)
            return Result.Fallo(ActividadContratoErrores.NoEncontrada);
        if (ConcurrenciaOptimista.Verificar(actividad, request.Version, "esta Actividad del contrato") is { } conflicto)
            return Result.Fallo(conflicto);
        var ahoraUtc = reloj.GetUtcNow().UtcDateTime;
        try
        {
            if (request.UltimoDia is { } ultimoDia)
                actividad.Cerrar(contrato, ultimoDia, request.Motivo, usuarioId, ahoraUtc);
            else
                actividad.Anular(contrato, request.Motivo, usuarioId, ahoraUtc);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Result.Fallo(ActividadContratoErrores.Invalida(ex.Message));
        }

        // Cerrar acorta el periodo y anular lo saca de la exclusión: este guardado no puede chocar con ella (23P01).
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
