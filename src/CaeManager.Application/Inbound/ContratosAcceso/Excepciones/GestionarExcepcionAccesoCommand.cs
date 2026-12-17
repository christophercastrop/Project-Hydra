using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Excepciones;

public abstract record CambioExcepcionAcceso
{
    private CambioExcepcionAcceso() { }
    public sealed record Solicitar(Guid ParticipacionId, Guid AsignacionId, DateTime DesdeUtc, DateTime HastaUtc, string Motivo)
        : CambioExcepcionAcceso;
    public sealed record Decidir(Guid SolicitudId, bool Autorizar, string Motivo) : CambioExcepcionAcceso;
    public sealed record Retirar(Guid SolicitudId, DateTime? DecisionVistaEnUtc, string Motivo) : CambioExcepcionAcceso;
}

[AreaDelEncargo("ContratosAcceso")]
public sealed record GestionarExcepcionAccesoCommand(Guid ContratoAccesoId, Guid VersionContrato, CambioExcepcionAcceso Cambio)
    : ICommand<Guid>, IComandoInbound;

public interface ISolicitudesExcepcionAcceso
{
    Task<IReadOnlyList<SolicitudExcepcionAcceso>> ListarAsync(Guid contratoId, CancellationToken ct);
    Task<SolicitudExcepcionAcceso?> ReleerAsync(Guid contratoId, Guid solicitudId, CancellationToken ct);
    void Agregar(SolicitudExcepcionAcceso solicitud);
}

internal static class VinculoExcepcion
{
    internal static async Task<IReadOnlyDictionary<Guid, Guid>> ConfirmadasAsync(ISender mediador,
        ContratoAcceso contrato, CancellationToken ct)
    {
        var filas = await mediador.Send(new ObtenerAsignacionesContratoAccesoQuery(contrato.Id), ct);
        return (filas ?? []).GroupBy(f => f.AsignacionId).Where(g => g.Count() == 1).Select(g => g.Single())
            .Where(f => f.CentroId == contrato.CentroId && f.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .ToDictionary(f => f.AsignacionId, f => f.TrabajadorId);
    }

    internal static AsignacionParaExcepcion? Resolver(ContratoAcceso contrato, Guid participacionId, Guid asignacionId,
        IReadOnlyDictionary<Guid, Guid> confirmadas)
    {
        var participacion = contrato.Participaciones.SingleOrDefault(p => p.Id == participacionId);
        return participacion?.TenantContratistaId is { } origen && confirmadas.TryGetValue(asignacionId, out var trabajador)
            ? new(asignacionId, contrato.TenantId, contrato.CentroId, contrato.Id, origen, trabajador)
            : null;
    }
}

public sealed class GestionarExcepcionAccesoCommandHandler(IContratoAccesoRepository contratos,
    ISolicitudesExcepcionAcceso solicitudes, IContratosAccesoQueryContext consultas, ITenantActual tenant,
    ICurrentUserService usuario, IActorAuditoria auditoria, IAlcanceDatosService alcance,
    IInvalidadorAlcance invalidador, IAutorizacionInbound autorizacion, ITransaccionDeComando transaccion,
    IUnitOfWork unidad, TimeProvider reloj, ISender mediador)
    : IRequestHandler<GestionarExcepcionAccesoCommand, Result<Guid>>
{
    private static Error Conflicto => ConcurrenciaOptimista.Conflicto("la solicitud de excepción");
    private static Error Invalida => Error.Crear("ExcepcionAcceso.Invalida", "Revisa la franja, el motivo y la Asignación individual.");

    public async Task<Result<Guid>> Handle(GestionarExcepcionAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || request.Cambio is CambioExcepcionAcceso.Decidir && !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || await GuardaD12.HayImpersonacionAsync(auditoria) || consultas.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var previo = await consultas.ContratosAcceso.AsNoTracking().SingleOrDefaultAsync(c =>
            c.Id == request.ContratoAccesoId && c.TenantId == propietario && !c.EstaEliminado, cancellationToken);
        if (previo is null || !await PermitidoAsync(previo, cancellationToken))
            return Result.Fallo<Guid>(ContratoAccesoErrores.NoEncontrado);
        if (previo.Version != request.VersionContrato)
            return Result.Fallo<Guid>(Conflicto);

        // La traza de lectura debe confirmarse antes de abrir la transacción de escritura.
        var confirmadas = request.Cambio is CambioExcepcionAcceso.Retirar ? null
            : await VinculoExcepcion.ConfirmadasAsync(mediador, previo, cancellationToken);
        Guid guardado = default;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            var contrato = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(previo.Id, contratos, alcance,
                invalidador, ct, conParticipaciones: true);
            if (contrato is null || contrato.CentroId != previo.CentroId || contrato.ClienteEmpresarialId != previo.ClienteEmpresarialId
                || !await PermitidoAsync(contrato, ct))
                return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
            if (contrato.Version != request.VersionContrato)
                return Result.Fallo(Conflicto);

            var ahora = reloj.GetUtcNow().UtcDateTime;
            SolicitudExcepcionAcceso solicitud;
            if (request.Cambio is CambioExcepcionAcceso.Solicitar alta)
            {
                var asignacion = VinculoExcepcion.Resolver(contrato, alta.ParticipacionId, alta.AsignacionId, confirmadas!);
                if (asignacion is null) return Result.Fallo(Invalida);
                try
                {
                    solicitud = new(contrato, asignacion, alta.ParticipacionId, alta.DesdeUtc, alta.HastaUtc, alta.Motivo, actor, ahora);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Result.Fallo(Invalida); }
                solicitudes.Agregar(solicitud);
            }
            else
            {
                var id = request.Cambio switch
                {
                    CambioExcepcionAcceso.Decidir d => d.SolicitudId,
                    CambioExcepcionAcceso.Retirar r => r.SolicitudId,
                    _ => Guid.Empty
                };
                var existente = await solicitudes.ReleerAsync(contrato.Id, id, ct);
                if (existente is null || existente.TenantId != propietario || existente.CentroId != contrato.CentroId)
                    return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
                solicitud = existente;
                try
                {
                    if (request.Cambio is CambioExcepcionAcceso.Decidir decision)
                    {
                        var asignacion = VinculoExcepcion.Resolver(contrato, solicitud.ParticipacionId, solicitud.AsignacionId, confirmadas!);
                        if (asignacion is null) return Result.Fallo(Conflicto);
                        solicitud.Decidir(contrato, asignacion, decision.Autorizar, decision.Motivo, actor, ahora);
                    }
                    else if (request.Cambio is CambioExcepcionAcceso.Retirar baja
                        && baja.DecisionVistaEnUtc == solicitud.DecididaEnUtc)
                        solicitud.Retirar(baja.Motivo, actor, ahora);
                    else return Result.Fallo(Conflicto);
                }
                catch (ArgumentException) { return Result.Fallo(Invalida); }
                catch (InvalidOperationException) { return Result.Fallo(Conflicto); }
            }

            try { await unidad.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Result.Fallo(Conflicto); }
            catch (DbUpdateException ex) when (ex.InnerException is DbException { SqlState: "23505" or "23514" })
            {
                return Result.Fallo(Conflicto);
            }
            if (!await PermitidoAsync(contrato, ct) || reloj.GetUtcNow().UtcDateTime >= solicitud.HastaUtc)
                return Result.Fallo(Conflicto);
            guardado = solicitud.Id;
            return Result.Exito();
        }, cancellationToken);
        return resultado.EsExitoso ? Result.Exito(guardado) : Result.Fallo<Guid>(resultado.Error);

        async Task<bool> PermitidoAsync(ContratoAcceso contrato, CancellationToken ct)
        {
            invalidador.Invalidar();
            return contrato.TenantId == propietario && tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor
                && !await GuardaD12.HayImpersonacionAsync(auditoria)
                && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
                && (request.Cambio is not CambioExcepcionAcceso.Decidir || await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct))
                && await alcance.CentroParaGestionVisibleAsync(contrato.CentroId, ct)
                && await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcance, ct)
                && await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, ct)
                && await mediador.Send(new LineaInboundVigenteQuery(), ct);
        }
    }
}
