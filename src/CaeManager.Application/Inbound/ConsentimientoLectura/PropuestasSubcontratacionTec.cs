using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

public interface IPropuestasSubcontratacionTec
{
    void Agregar(PropuestaSubcontratacionTec propuesta);
    Task<bool> ConfirmadaAsync(Guid id, Guid tenantTecId, Guid actor, DateTime? retirada, CancellationToken ct);
    Task<PropuestaSubcontratacionTec?> ParaRetirarAsync(Guid id, Guid tenantTecId, CancellationToken ct);
    Task<IReadOnlyList<ResumenPropuestaTec>> ConsultarAsync(Guid tenantTecId, Guid? contratoId, bool incluirRetiradas,
        Guid? despuesDe, CancellationToken ct);
}

public abstract record OperacionPropuestaTec
{
    private OperacionPropuestaTec() { }

    public sealed record Proponer(Guid ContratoAccesoId, Guid EmpresaPropuestaId, DateOnly FechaAltaSolicitada,
        string ContactoNombre, string ContactoCorreo) : OperacionPropuestaTec
    {
        public override string ToString() => nameof(Proponer);
    }

    public sealed record Retirar(Guid PropuestaId) : OperacionPropuestaTec;
}

[AreaDelEncargo("AutorizacionesLectura")]
public sealed record GestionarPropuestaSubcontratacionTecCommand(OperacionPropuestaTec Operacion) : ICommand<Guid>;

public static class PropuestaTecErrores
{
    public static readonly Error NoDisponible = Error.Crear("PropuestaTec.NoDisponible",
        "No encontramos una propuesta pendiente que puedas retirar.");
    public static readonly Error Datos = Error.Crear("PropuestaTec.Datos",
        "Revisa las Empresas, la fecha de alta y los datos de contacto.");
    public static readonly Error Cambio = Error.Crear("PropuestaTec.Cambio",
        "Comprueba la vigencia del contrato y si ya hay una propuesta pendiente para esta Empresa.");
}

public sealed class GestionarPropuestaSubcontratacionTecCommandHandler(
    IAutorizacionInbound autorizacion, ISesionPrivilegiadaActual sesion, IActorAuditoria auditoria,
    ICurrentUserService usuario, ITenantActual tenant, IAdministradorDelTenantPropietario administrador,
    ILectorContratosVinculadosTec contratos, IEmpresasQueryContext empresas, IPropuestasSubcontratacionTec propuestas,
    ITransaccionDeComando transaccion, IUnitOfWork unidad, IDescarteCambiosPendientes descarte, TimeProvider reloj)
    : IRequestHandler<GestionarPropuestaSubcontratacionTecCommand, Result<Guid>>
{
    private Task<Result<Guid>> AutoridadAsync(CancellationToken ct) =>
        AutoridadDecisionTenantTec.ComprobarAsync(autorizacion, sesion, auditoria, usuario, tenant, administrador, ct);

    public async Task<Result<Guid>> Handle(GestionarPropuestaSubcontratacionTecCommand request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadAsync(cancellationToken);
        if (autoridad.EsFallido)
            return Result.Fallo<Guid>(autoridad.Error);
        if (tenant.TenantId is not { } propio)
            return Result.Fallo<Guid>(PropuestaTecErrores.NoDisponible);

        Guid? guardada = null;
        DateTime? retirada = null;
        try
        {
            var resultado = await transaccion.EjecutarConRecuperacionAsync(EjecutarAsync, cancellationToken);
            return resultado.EsFallido ? Result.Fallo<Guid>(resultado.Error) : (Result<Guid>)resultado;
        }
        catch (ConfirmacionDeComandoInciertaException) when (guardada.HasValue)
        {
            // Una propuesta sin testigo de auditoría se atribuye solo por el Id generado en este intento.
            // Para retirar se exige además el instante y el Actor real de la retirada.
            var vigente = await AutoridadAsync(CancellationToken.None);
            if (vigente.EsFallido || vigente.Valor != autoridad.Valor || tenant.TenantId != propio
                || !await propuestas.ConfirmadaAsync(guardada.Value, propio, autoridad.Valor, retirada, CancellationToken.None))
                throw;
            return Result.Exito(guardada.Value);
        }

        async Task<Result> EjecutarAsync(CancellationToken ct)
        {
            guardada = null;
            retirada = null;
            Guid id;
            var vigente = await AutoridadAsync(ct);
            if (vigente.EsFallido || vigente.Valor != autoridad.Valor || tenant.TenantId != propio)
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

            if (request.Operacion is OperacionPropuestaTec.Proponer alta)
            {
                if (!await contratos.ContratoAdmiteAsignacionesAsync(alta.ContratoAccesoId, ct))
                    return Result.Fallo(DecisionesTenantTecErrores.ContratoNoEncontrado);

                var contrato = (await contratos.ContratosVinculadosAsync(ct))
                    .SingleOrDefault(c => c.ContratoAccesoId == alta.ContratoAccesoId);
                if (contrato is null || contrato.TenantTceId == propio)
                    return Result.Fallo(DecisionesTenantTecErrores.ContratoNoEncontrado);
                if (contrato.Estado != "Activo" || contrato.FechaCierreReal.HasValue
                    || contrato.FechaInicio > DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime)
                    || contrato.FechaFin < alta.FechaAltaSolicitada
                    || !(await contratos.ContratosConParticipacionVigenteAsync(ct)).Contains(contrato.ContratoAccesoId))
                    return Result.Fallo(PropuestaTecErrores.Cambio);

                var locales = await empresas.Empresas.AsNoTracking()
                    .Where(e => e.TenantId == propio && !e.EstaEliminado && (e.EsPropia || e.Id == alta.EmpresaPropuestaId))
                    .Take(3).ToListAsync(ct);
                if (locales.Count != 2 || locales.Count(e => e.EsPropia) != 1)
                    return Result.Fallo(PropuestaTecErrores.Datos);

                PropuestaSubcontratacionTec propuesta;
                try
                {
                    propuesta = new(contrato.TenantTceId, contrato.ContratoAccesoId, contrato.CentroId,
                        locales.Single(e => e.EsPropia), locales.Single(e => !e.EsPropia), alta.ContactoNombre,
                        alta.ContactoCorreo, alta.FechaAltaSolicitada, autoridad.Valor, reloj.GetUtcNow().UtcDateTime);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Result.Fallo(PropuestaTecErrores.Datos);
                }
                propuestas.Agregar(propuesta);
                id = propuesta.Id;
            }
            else if (request.Operacion is OperacionPropuestaTec.Retirar baja)
            {
                // El Tenant TEC conserva el control de su propuesta incluso si terminó la Participación.
                var propuesta = await propuestas.ParaRetirarAsync(baja.PropuestaId, propio, ct);
                var ahora = reloj.GetUtcNow().UtcDateTime;
                if (propuesta is null || propuesta.RetiradaEnUtc.HasValue || ahora < propuesta.PropuestaEnUtc)
                    return Result.Fallo(PropuestaTecErrores.NoDisponible);
                propuesta.Retirar(autoridad.Valor, ahora);
                retirada = ahora;
                id = propuesta.Id;
            }
            else
                return Result.Fallo(PropuestaTecErrores.Datos);

            try
            {
                await unidad.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ConsentimientoLecturaErrores.EsCarrera(ex))
            {
                descarte.DescartarCambiosPendientes();
                return Result.Fallo(request.Operacion is OperacionPropuestaTec.Retirar
                    ? PropuestaTecErrores.NoDisponible : PropuestaTecErrores.Cambio);
            }

            guardada = id;
            return Result.Exito(id);
        }
    }
}

public sealed record ResumenPropuestaTec(Guid Id, Guid ContratoAccesoId, Guid CentroId, Guid TenantTceId,
    Guid EmpresaPropuestaId, DateOnly FechaAltaSolicitada, DateTime PropuestaEnUtc, DateTime? RetiradaEnUtc);

public sealed record PaginaPropuestasTec(IReadOnlyList<ResumenPropuestaTec> Propuestas, Guid? Siguiente);

[AreaDelEncargo("AutorizacionesLectura")]
public sealed record ObtenerPropuestasSubcontratacionTecQuery(Guid? ContratoAccesoId = null, bool IncluirRetiradas = false,
    Guid? DespuesDe = null) : IRequest<PaginaPropuestasTec?>;

public sealed class ObtenerPropuestasSubcontratacionTecQueryHandler(
    IAutorizacionInbound autorizacion, ISesionPrivilegiadaActual sesion, IActorAuditoria auditoria,
    ICurrentUserService usuario, ITenantActual tenant, IAdministradorDelTenantPropietario administrador,
    IPropuestasSubcontratacionTec propuestas)
    : IRequestHandler<ObtenerPropuestasSubcontratacionTecQuery, PaginaPropuestasTec?>
{
    public const int TamanoPagina = 100;

    public async Task<PaginaPropuestasTec?> Handle(ObtenerPropuestasSubcontratacionTecQuery request, CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacion, sesion, auditoria, usuario, tenant, administrador, cancellationToken);
        if (autoridad.EsFallido || tenant.TenantId is not { } propio)
            return null;

        var filas = await propuestas.ConsultarAsync(propio, request.ContratoAccesoId, request.IncluirRetiradas,
            request.DespuesDe, cancellationToken);
        return new(filas.Take(TamanoPagina).ToArray(), filas.Count > TamanoPagina ? filas[TamanoPagina - 1].Id : null);
    }
}
