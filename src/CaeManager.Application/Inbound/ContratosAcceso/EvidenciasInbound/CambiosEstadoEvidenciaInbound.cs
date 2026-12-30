using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;

// Rechazar una evidencia Inbound con causa tipificada y motivo literal, y volver a validar. La autoridad es la de la lectura
// (LecturaInboundAutoridad sobre el contrato de la evidencia): quien no puede validar ese contrato tampoco cambia sus
// evidencias, y lo que no ve responde «no encontrado». Rechazar no lee el otro Tenant: la evidencia ya es del Tenant del
// Cliente empresarial, y revocar la autorización no la toca. Volver a validar sí lo lee para aplicar D-12 y comprobar las fechas (ver
// ValidarEvidenciaInboundCommandHandler). Tras dos cambios pueden repetirse el estado y las fechas. Ambos comandos
// exigen la versión vista y la revalidación vuelve a comprobarla al salir de la espera por el Documento original.
// Un certificado de aptitud registrado no se rechaza, sea cual sea su conclusión.

[AreaDelEncargo("ContratosAcceso")]
public record RechazarEvidenciaInboundCommand(Guid EvidenciaId, CausaRechazoEvidenciaInbound Causa, string Motivo, Guid VersionVista) : ICommand, IComandoInbound;

public class RechazarEvidenciaInboundCommandValidator : AbstractValidator<RechazarEvidenciaInboundCommand>
{
    public RechazarEvidenciaInboundCommandValidator()
    {
        RuleFor(c => c.VersionVista).NotEmpty();
        // Incompleto se reserva al veredicto previo, nunca al rechazo posterior.
        RuleFor(c => c.Causa).IsInEnum().NotEqual(CausaRechazoEvidenciaInbound.Incompleto)
            .WithMessage("La causa del rechazo no es válida.");
        RuleFor(c => c.Motivo).NotEmpty().WithMessage("Indica el motivo del rechazo.")
            .MaximumLength(EvidenciaInbound.LongitudMaximaMotivoRechazo);
    }
}

[AreaDelEncargo("ContratosAcceso")]
public record ValidarEvidenciaInboundCommand(Guid EvidenciaId, FechasDocumentoVistas FechasVistas, Guid VersionVista) : ICommand, IComandoInbound
{
    public bool PorCambioDeIdentidad { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public NumeroIdentidadVisto? IdentidadVista { get; init; }
}

public class ValidarEvidenciaInboundCommandValidator : AbstractValidator<ValidarEvidenciaInboundCommand>
{
    public ValidarEvidenciaInboundCommandValidator()
    {
        RuleFor(c => c.VersionVista).NotEmpty();
        RuleFor(c => c.FechasVistas).NotNull();
    }
}

public class RechazarEvidenciaInboundCommandHandler(
    IEvidenciaInboundRepository repositorio, IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<RechazarEvidenciaInboundCommand, Result>
{
    public async Task<Result> Handle(RechazarEvidenciaInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (request.Causa == CausaRechazoEvidenciaInbound.Incompleto)
            new RechazarEvidenciaInboundCommandValidator().ValidateAndThrow(request);

        var evidencia = await EvidenciaVisible.ObtenerAsync(
            request.EvidenciaId, repositorio, contratosContext, alcanceDatos, currentUser, cancellationToken);
        if (evidencia is null || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(EvidenciaInboundErrores.NoEncontrada);
        if (evidencia.SoloConclusionAptitud)
            return Result.Fallo(EvidenciaInboundErrores.CertificadoNoSeRechaza);
        if (evidencia.Estado != EstadoEvidenciaInbound.Aceptada)
            return Result.Fallo(EvidenciaInboundErrores.EstadoNoAdmite);
        if (!await EvidenciaVisible.CoincideVersionAsync(evidencia, request.VersionVista, repositorio, cancellationToken))
            return Result.Fallo(ConcurrenciaOptimista.Conflicto("el veredicto"));

        evidencia.Rechazar(request.Causa, request.Motivo, usuarioId, reloj.GetUtcNow().UtcDateTime);
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}

/// <summary>
/// Vuelve a validar una evidencia rechazada o pendiente por cambio de identidad. D-12 se aplica igual que en <see cref="RegistrarEvidenciaInboundCommand"/>
/// (decisión del módulo Inbound, 2026-11-18, opción a): la marca de quién subió la versión se lee del Tenant de la Empresa
/// contratista por <see cref="ILectorDocumentosInbound"/>, con el <c>DocumentoOrigenId</c> de la evidencia. Si el original
/// ya no es visible (sustituido, revocado, fuera de la autorización), no se puede comprobar quién lo subió y se falla
/// cerrado con <see cref="EvidenciaInboundErrores.OriginalNoVisibleParaRevalidar"/>. Las fechas vistas deben coincidir con
/// las del original y con las de la evidencia. Con el Centro dado de baja no se vuelve a validar (<see cref="RecepcionDelCentro"/>);
/// rechazar sí se admite, porque solo restringe. La lectura deja su traza fuera de la transacción que guarda el veredicto.
/// </summary>
public class ValidarEvidenciaInboundCommandHandler(
    IEvidenciaInboundRepository repositorio, IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound,
    ISerializacionFechasDocumentoOriginal serializacionFechas, IActorAuditoria actorAuditoria)
    : IRequestHandler<ValidarEvidenciaInboundCommand, Result>
{
    public async Task<Result> Handle(ValidarEvidenciaInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var evidencia = await repositorio.ObtenerVigentePorIdAsync(request.EvidenciaId, cancellationToken);
        if (evidencia is null || !await LecturaInboundAutoridad.PuedeLeerAsync(
                evidencia.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken)
            || !await RecepcionDelCentro.AbiertaAsync(evidencia.ContratoAccesoId, contratosContext, cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(EvidenciaInboundErrores.NoEncontrada);
        // Un certificado de aptitud no se vuelve a validar, tenga conclusión o no: Rechazado, puede estar retirado a la espera de otro.
        async Task<bool> AdmiteAsync(EvidenciaInbound actual, CancellationToken ct) =>
            request.PorCambioDeIdentidad
                ? actual.AdmiteRevisionDeIdentidad()
                    && repositorio is IRevisionIdentidadInbound cola && await cola.PendienteAsync(actual.Id, ct)
                : !actual.SoloConclusionAptitud && actual.Estado == EstadoEvidenciaInbound.Rechazada;

        if (!await AdmiteAsync(evidencia, cancellationToken))
            return Result.Fallo(EvidenciaInboundErrores.EstadoNoAdmite);
        if (!await EvidenciaVisible.CoincideVersionAsync(evidencia, request.VersionVista, repositorio, cancellationToken))
            return Result.Fallo(ConcurrenciaOptimista.Conflicto("el veredicto"));

        // D-12.2: bajo impersonación no se valida (provisional, ver GuardaD12), antes de leer el otro Tenant.
        if (await GuardaD12.HayImpersonacionAsync(actorAuditoria))
            return Result.Fallo(EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible);

        if (request.FechasVistas is null)
            new ValidarEvidenciaInboundCommandValidator().ValidateAndThrow(request);

        return await serializacionFechas.EjecutarAsync<Result>(evidencia.ContratoAccesoId, evidencia.DocumentoOrigenId,
            referenciaArchivoAutorizado: null,
            async ct => await LecturaInboundAutoridad.PuedeLeerAsync(evidencia.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, ct)
                ? null : Result.Fallo(EvidenciaInboundErrores.NoEncontrada),
            async (original, bloqueado, ct) =>
            {
                var vigente = await repositorio.ObtenerVigentePorIdAsync(request.EvidenciaId, ct);
                if (vigente is null || !await LecturaInboundAutoridad.PuedeLeerAsync(
                        vigente.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, ct)
                    || !await RecepcionDelCentro.AbiertaAsync(vigente.ContratoAccesoId, contratosContext, ct))
                    return Result.Fallo(EvidenciaInboundErrores.NoEncontrada);
                if (!await AdmiteAsync(vigente, ct))
                    return Result.Fallo(EvidenciaInboundErrores.EstadoNoAdmite);
                if (!await EvidenciaVisible.CoincideVersionAsync(vigente, request.VersionVista, repositorio, ct))
                    return Result.Fallo(ConcurrenciaOptimista.Conflicto("el veredicto"));
                if (original is null || bloqueado is null)
                    return Result.Fallo(EvidenciaInboundErrores.OriginalNoVisibleParaRevalidar);
                if (original.SubidoPorQuienLee)
                    return Result.Fallo(EvidenciaInboundErrores.ValidaLoQueSubio);
                if (!bloqueado.CoincidenCon(original)
                    || !request.FechasVistas!.CoincidenCon(bloqueado.FechaEmision, bloqueado.FechaVencimiento)
                    || !request.FechasVistas.CoincidenCon(vigente.FechaEmision, vigente.FechaVencimiento))
                    return Result.Fallo(ConcurrenciaOptimista.Conflicto("el Documento original"));

                if (request.PorCambioDeIdentidad && (original.TrabajadorId != vigente.TrabajadorOrigenId
                    || string.IsNullOrWhiteSpace(original.TrabajadorDni) || original.SoloConclusionAptitud))
                    return Result.Fallo(EvidenciaInboundErrores.OriginalNoVisibleParaRevalidar);
                if (!await serializacionFechas.CotejarNumeroVistoAsync(request.IdentidadVista, vigente.TenantOrigenId,
                    vigente.ContratoAccesoId, vigente.TrabajadorOrigenId, original, ct))
                    return Result.Fallo(ConcurrenciaOptimista.Conflicto("el Documento original"));

                if (request.PorCambioDeIdentidad)
                {
                    var ahora = reloj.GetUtcNow().UtcDateTime;
                    if (ahora <= vigente.ValidadaEnUtc)
                        return Result.Fallo(ConcurrenciaOptimista.Conflicto("el veredicto"));
                    vigente.RevalidarIdentidad(usuarioId, ahora);
                }
                else
                    vigente.Validar(usuarioId, reloj.GetUtcNow().UtcDateTime);
                await repositorio.RegistrarCambioDeVeredictoAsync(vigente, ct);
                await unitOfWork.SaveChangesAsync(ct);
                return Result.Exito();
            }, cancellationToken);
    }
}

internal static class EvidenciaVisible
{
    // ConcurrenciaOptimista.Verificar admite Guid.Empty como omisión. Aquí la versión es obligatoria.
    public static async Task<bool> CoincideVersionAsync(EvidenciaInbound evidencia, Guid versionVista,
        IEvidenciaInboundRepository repositorio, CancellationToken ct)
    {
        var diferido = repositorio is IRevisionIdentidadInbound cola
            ? await cola.TestigoDiferidoAsync(evidencia.Id, ct) : null;
        return versionVista != Guid.Empty && (diferido ?? evidencia.Version) == versionVista;
    }

    public static async Task<EvidenciaInbound?> ObtenerAsync(
        Guid evidenciaId, IEvidenciaInboundRepository repositorio, IContratosAccesoQueryContext contratosContext,
        IAlcanceDatosService alcanceDatos, ICurrentUserService currentUser, CancellationToken cancellationToken)
    {
        var evidencia = await repositorio.ObtenerVigentePorIdAsync(evidenciaId, cancellationToken);
        return evidencia is not null
               && await LecturaInboundAutoridad.PuedeLeerAsync(evidencia.ContratoAccesoId, contratosContext, alcanceDatos, currentUser, cancellationToken)
            ? evidencia
            : null;
    }
}
