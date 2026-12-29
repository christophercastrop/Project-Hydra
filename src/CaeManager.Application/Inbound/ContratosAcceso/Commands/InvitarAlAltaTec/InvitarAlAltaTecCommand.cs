using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;

[AreaDelEncargo("ContratosAcceso")]
public record InvitarAlAltaTecCommand(Guid ContratoAccesoId, Guid Version, Guid? VersionInvitacionParaReintento = null)
    : ICommand, IComandoInbound;

public sealed class InvitarAlAltaTecCommandValidator : AbstractValidator<InvitarAlAltaTecCommand>
{
    public InvitarAlAltaTecCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
    }
}

/// <summary>
/// La identificación fiscal con la que se puede invitar, leída igual por el comando y por la consulta de estado: la del contrato
/// de acceso visible, normalizada, o <c>null</c> si falta o no es válida.
/// </summary>
internal static class CifParaInvitarAlAltaTec
{
    public static async Task<string?> ObtenerAsync(ISender sender, Guid contratoId, CancellationToken ct)
    {
        var filas = await sender.Send(new ObtenerDatosDeFilasContratoAccesoQuery([contratoId]), ct);
        var cif = ValidadorIdentificacion.Normalizar(filas.SingleOrDefault(f => f.ContratoAccesoId == contratoId)?.EmpresaCif);
        return cif is not null && ValidadorIdentificacion.EsIdentificacionFiscalValida(cif) ? cif : null;
    }
}

public sealed class InvitarAlAltaTecCommandHandler(
    IContratoAccesoRepository contratos,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    IInvalidadorAlcance invalidadorAlcance,
    IBloqueoEmpresaContratistaDelAtajo bloqueo,
    PuedeConsultarInvitacionesAltaTec puedeConsultarInvitaciones,
    IInvitacionAltaTecRepository invitaciones,
    IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion,
    ISender sender,
    ICorreoInvitacionAltaTec correo,
    TimeProvider reloj,
    ILogger<InvitarAlAltaTecCommandHandler> logger)
    : IRequestHandler<InvitarAlAltaTecCommand, Result>
{
    private static readonly Error Incierto = Error.Crear(
        "InvitacionAltaTec.ResultadoIncierto",
        "No podemos confirmar si se ha enviado la invitación.");
    private static readonly Error YaSolicitada = Error.Crear(
        "InvitacionAltaTec.YaSolicitada",
        "La invitación ya se ha solicitado. Consulta su estado.");
    private static readonly Error NoDisponible = Error.Crear(
        "InvitacionAltaTec.NoDisponible",
        "El envío de invitaciones al alta no está disponible.");

    public async Task<Result> Handle(InvitarAlAltaTecCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var contrato = await contratos.ReleerConParticipacionesPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);
        if (Validar(contrato, request.Version) is { } error)
            return Result.Fallo(error);
        if (!puedeConsultarInvitaciones() || !correo.Habilitado || !invitaciones.PuedeIniciar)
            return Result.Fallo(NoDisponible);

        var previa = await invitaciones.ObtenerAsync(contrato.Id, cancellationToken);
        if (previa?.Estado is EstadoInvitacionAltaTecInbound.Enviada or EstadoInvitacionAltaTecInbound.ResultadoIncierto)
            return ResultadoExistente(previa);
        Guid? versionFallida = previa?.Estado == EstadoInvitacionAltaTecInbound.Fallida ? previa.Version : null;
        if (request.VersionInvitacionParaReintento != versionFallida)
            return Result.Fallo(YaSolicitada);

        // El cotejo consume cuota en su propia sentencia. Un CIF inválido nunca equivale a «sin coincidencia».
        var cif = await CifParaInvitarAlAltaTec.ObtenerAsync(sender, contrato.Id, cancellationToken);
        if (cif is null)
            return Result.Fallo(Error.Crear("InvitacionAltaTec.CifInvalido", "Falta una identificación fiscal válida."));
        var cotejo = await sender.Send(new CotejarCifEmpresaContratistaQuery(cif), cancellationToken);
        if (cotejo.EsFallido)
            return Result.Fallo(cotejo.Error);
        if (cotejo.Valor.Coincidencia is not null)
            return Result.Fallo(Error.Crear("InvitacionAltaTec.Coincidencia", "Revisa la vinculación del contrato de acceso."));

        var destino = new Destino(contrato.EmpresaContratistaId, contrato.ContactoCorreo!, cif);
        Result reserva;
        try
        {
            var version = previa?.Version;
            if (version is null)
            {
                var solicitud = await GuardarBajoBloqueoAsync(request, destino, null, cancellationToken);
                if (solicitud is not Result<Guid> { EsExitoso: true } registrada)
                    return solicitud;
                version = registrada.Valor;
            }

            reserva = await GuardarBajoBloqueoAsync(request, destino, version, cancellationToken);
        }
        catch (ConfirmacionDeComandoInciertaException)
        {
            return Result.Fallo(Incierto);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is DbException { SqlState: "23505" })
        {
            return await ConsultarTrasConflictoAsync(request.ContratoAccesoId, cancellationToken);
        }

        // Solo el resultado del delegado confirmado puede acreditar la reserva. Una captura de un intento
        // anterior o la relectura de una fila en ResultadoIncierto no acreditan quién ganó.
        if (reserva is not Result<Guid> { EsExitoso: true } intento)
            return reserva;
        return await EnviarAsync(request.ContratoAccesoId, destino.Correo, intento.Valor);
    }

    private static Error? Validar(ContratoAcceso contrato, Guid version)
    {
        if (version == Guid.Empty)
            return ContratoAccesoErrores.VersionRequerida;
        if (contrato.TenantContratistaId is not null)
            return VinculoTenantContratistaErrores.YaVinculado;
        if (ConcurrenciaOptimista.Verificar(contrato, version, "este contrato de acceso") is { } conflicto)
            return conflicto;
        if (!contrato.EstaAbierto)
            return VinculoTenantContratistaErrores.ContratoCerrado;
        // El contacto del contrato es de la Empresa contratista del alta: si ya salió, no se le escribe.
        if (!contrato.SigueLaEmpresaDelContacto())
            return Error.Crear("InvitacionAltaTec.EmpresaFuera", "La Empresa contratista de este contacto ya no está en el contrato de acceso.");
        if (contrato.ContactoCorreo is not { } direccion || !CorreoDeContacto.TieneFormatoValido(direccion))
            return Error.Crear("InvitacionAltaTec.SinContacto", "Falta un correo de contacto válido en el contrato de acceso.");
        return null;
    }

    private sealed record Destino(Guid EmpresaId, string Correo, string Cif);

    private Task<Result> GuardarBajoBloqueoAsync(
        InvitarAlAltaTecCommand request, Destino destino, Guid? versionAReservar, CancellationToken cancellationToken)
    {
        return transaccion.EjecutarConRecuperacionAsync(
            ct => bloqueo.EjecutarConEmpresaBloqueadaAsync(destino.EmpresaId, GuardarAsync, ct),
            cancellationToken);

        async Task<Result> GuardarAsync(CancellationToken ct)
        {
            var actual = await contratos.ObtenerBloqueandoCierreAsync(request.ContratoAccesoId, ct);
            invalidadorAlcance.Invalidar();
            if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(ct))
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
            if (actual is null || !await ContratoAccesoAutorizacion.VisibleAsync(actual.ClienteEmpresarialId, alcanceDatos, ct))
                return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);
            // Releído con las participaciones, ya con el contrato bloqueado: retirar una Empresa contratista lo cambia.
            actual = await contratos.ReleerConParticipacionesPorIdAsync(actual.Id, ct);
            if (actual is null)
                return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);
            if (Validar(actual, request.Version) is { } error)
                return Result.Fallo(error);
            if (!correo.Habilitado || actual.EmpresaContratistaId != destino.EmpresaId || actual.ContactoCorreo != destino.Correo
                || await CifParaInvitarAlAltaTec.ObtenerAsync(sender, actual.Id, ct) != destino.Cif)
                return Result.Fallo(VinculoTenantContratistaErrores.Conflicto);

            var invitacion = await invitaciones.ObtenerAsync(actual.Id, ct);
            var ahora = reloj.GetUtcNow().UtcDateTime;
            if (versionAReservar is null)
            {
                if (invitacion is not null)
                    return ResultadoExistente(invitacion);
                invitacion = InvitacionAltaTecInbound.Solicitar(actual.Id, ahora);
                invitaciones.Agregar(invitacion);
            }
            else if (invitacion is null || invitacion.Version != versionAReservar)
                return ResultadoExistente(invitacion);
            else if (invitacion.Estado == EstadoInvitacionAltaTecInbound.Pendiente && request.VersionInvitacionParaReintento is null)
                invitacion.ReservarEnvio(ahora);
            else if (invitacion.Estado == EstadoInvitacionAltaTecInbound.Fallida && request.VersionInvitacionParaReintento == invitacion.Version)
                invitacion.ReservarReintentoManual(ahora);
            else
                return ResultadoExistente(invitacion);

            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito(invitacion.Version);
        }
    }

    private async Task<Result> ConsultarTrasConflictoAsync(Guid contratoId, CancellationToken ct)
    {
        invalidadorAlcance.Invalidar();
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(ct))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        var contrato = await contratos.ObtenerPorIdAsync(contratoId, ct);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, ct))
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);
        return ResultadoExistente(await invitaciones.ObtenerAsync(contratoId, ct));
    }

    private static Result ResultadoExistente(InvitacionAltaTecInbound? invitacion) => invitacion?.Estado switch
    {
        EstadoInvitacionAltaTecInbound.Enviada => Result.Exito(),
        EstadoInvitacionAltaTecInbound.ResultadoIncierto => Result.Fallo(Incierto),
        _ => Result.Fallo(YaSolicitada)
    };

    private async Task<Result> EnviarAsync(Guid contratoId, string direccion, Guid versionIntento)
    {
        try
        {
            // Confirmada la reserva, cancelar la petición no debe interrumpir el envío ni su cierre.
            var envio = await correo.EnviarAsync(direccion, CancellationToken.None);
            if (envio.EsFallido && !FalloCorreoSinEnvio.Acreditado(envio.Error.Codigo))
                return Result.Fallo(Incierto);

            var cierre = await transaccion.EjecutarConRecuperacionAsync(
                async ct =>
                {
                    var invitacion = await invitaciones.ObtenerAsync(contratoId, ct);
                    if (invitacion is null || invitacion.Version != versionIntento || invitacion.Estado != EstadoInvitacionAltaTecInbound.ResultadoIncierto)
                        return Result.Fallo(Incierto);
                    if (envio.EsExitoso)
                        invitacion.ConfirmarEnvio(reloj.GetUtcNow().UtcDateTime);
                    else
                        invitacion.ConfirmarFalloSinEnvio();
                    await unitOfWork.SaveChangesAsync(ct);
                    return Result.Exito();
                },
                CancellationToken.None);
            return cierre.EsExitoso ? envio : Result.Fallo(Incierto);
        }
        catch (Exception ex)
        {
            logger.LogError("No se pudo confirmar el resultado de la invitación al alta ({TipoExcepcion}).", ex.GetType().Name);
            return Result.Fallo(Incierto);
        }
    }
}
