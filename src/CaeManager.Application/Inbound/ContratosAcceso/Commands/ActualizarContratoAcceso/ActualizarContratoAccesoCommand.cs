using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;

/// <summary>
/// Solo cambian el fin contratado y las notas: las coordenadas y el inicio definen el contrato. Solo se edita un contrato
/// abierto, y el fin solo en uno Activo (<c>ContratoAcceso.Actualizar</c>); el de un Suspendido se amplía con
/// <c>RenovarContratoAccesoCommand</c>. Un cambio del fin queda en el historial de vigencia como edición (B-05).
/// Las notas se conservan o se fijan expresamente. Solo quien puede leerlas puede fijarlas, incluso para vaciarlas.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ActualizarContratoAccesoCommand(Guid Id, DateOnly? FechaFin, CambioNotasContrato Notas, Guid Version) : ICommand, IComandoInbound;

public class ActualizarContratoAccesoCommandValidator : AbstractValidator<ActualizarContratoAccesoCommand>
{
    public ActualizarContratoAccesoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
        RuleFor(c => c.Notas.Valor).MaximumLength(ContratoAcceso.LongitudMaximaNotas);
    }
}

public class ActualizarContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, TimeProvider reloj, IAutorizacionInbound autorizacionInbound,
    IPoliticaNotaInterna politicaNotaInterna, ITransaccionDeComando transaccion, IInvalidadorAlcance invalidador,
    IContratosAccesoQueryContext consultas, ITenantActual tenantActual)
    : IRequestHandler<ActualizarContratoAccesoCommand, Result>
{
    public async Task<Result> Handle(ActualizarContratoAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenant || tenant == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        var actor = await currentUserService.ObtenerUsuarioActualIdAsync();
        return await transaccion.EjecutarAsync(ct => ActualizarAsync(request, tenant, actor, ct), cancellationToken);
    }

    private async Task<Result> ActualizarAsync(ActualizarContratoAccesoCommand request, Guid tenant, Guid? actor,
        CancellationToken cancellationToken)
    {
        var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(request.Id, repositorio,
            alcanceDatos, invalidador, cancellationToken, conParticipaciones: true);
        if (contrato is null || contrato.TenantId != tenant || tenantActual.TenantId != tenant
            || !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, cancellationToken))
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() != actor
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        // Única fuente del código contractual: el validador no rechaza la versión vacía, porque su ValidationException se saltaría este código.
        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);

        if (request.Notas.SeFijan && !await politicaNotaInterna.PuedeLeerAsync(cancellationToken))
            return Result.Fallo(ContratoAccesoErrores.NotasNoVisibles);

        // Solo el cambio del fin deja fila en el historial de vigencia, que registra quién lo hizo: editar solo las notas no
        // necesita usuario (el interceptor de auditoría ya identifica al autor por su cuenta).
        var usuarioId = Guid.Empty;
        if (request.FechaFin != contrato.FechaFin)
        {
            if (actor is not { } usuario || usuario == Guid.Empty)
                return Result.Fallo(ContratoAccesoErrores.SinUsuario);
            usuarioId = usuario;
        }

        try
        {
            var ahora = reloj.GetUtcNow().UtcDateTime;
            var cambiaElFin = request.FechaFin != contrato.FechaFin;
            contrato.Actualizar(request.FechaFin, request.Notas, usuarioId, ahora);
            // Las notas son de esta Empresa contratista; el fin, de todo el contrato general.
            if (cambiaElFin)
                await ContratoGeneral.PropagarAsync(contrato, OrigenCambioVigencia.Edicion, usuarioId, ahora, repositorio, cancellationToken);
        }
        catch (ParticipacionPosteriorAlNuevoFinException)
        {
            return Result.Fallo(ContratoAccesoErrores.FinAnteriorAUnaParticipacion);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("ContratoAcceso.FechaFinInvalida", ex.Message));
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
