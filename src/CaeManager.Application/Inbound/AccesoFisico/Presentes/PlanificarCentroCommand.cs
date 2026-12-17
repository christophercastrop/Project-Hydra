using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record PlanificarCentroCommand(Guid CentroId, OperacionPlanificacion Operacion) : ICommand<Guid>, IComandoInbound;

public abstract record OperacionPlanificacion;
public sealed record ConfigurarDocumentosPermiso(Guid? RevisionEsperadaId,
    ContratosAcceso.AptosHoy.SimulacionDocumentalPermiso Seleccion) : OperacionPlanificacion;
public sealed record SolicitarPermisoTrabajo(Guid TrabajoId, Guid VersionTrabajo, Guid TrabajadorOrigenId,
    TipoPermisoTrabajo Tipo, DateTime DesdeUtc, DateTime HastaUtc) : OperacionPlanificacion;
public sealed record RetirarSolicitudPermisoTrabajo(Guid SolicitudId) : OperacionPlanificacion;
public sealed record CrearZona(string Nombre) : OperacionPlanificacion;
public sealed record RenombrarZona(Guid ZonaId, Guid Version, string Nombre) : OperacionPlanificacion;
public sealed record RetirarZona(Guid ZonaId, Guid Version) : OperacionPlanificacion;
public sealed record FranjaPrevista(Guid ZonaId, DateTime DesdeUtc, DateTime HastaUtc);
public sealed record ProgramarTrabajo(Guid ContratoId, Guid ParticipacionId, Guid ActividadContratoId, FranjaPrevista Franja)
    : OperacionPlanificacion;
public sealed record ReprogramarTrabajo(Guid TrabajoId, Guid Version, FranjaPrevista Franja) : OperacionPlanificacion;
public sealed record CancelarTrabajo(Guid TrabajoId, Guid Version) : OperacionPlanificacion;
public sealed record AcordarMedida(Guid MatrizId, Guid PrimerTrabajoId, Guid PrimeraVersion, Guid SegundoTrabajoId,
    Guid SegundaVersion, string Medida) : OperacionPlanificacion;

public interface ILectorReglasDocumentalesPermiso
{
    Task<List<ReglaDocumentalPermisoCentro>> ReglasActualesAsync(Guid centro, Guid[] actividades, CancellationToken ct);
}

public interface IPlanificacionCentro : ILectorReglasDocumentalesPermiso
{
    void Agregar(ReglaDocumentalPermisoCentro regla);
    Task<ZonaTrabajoCentro?> ZonaAsync(Guid centro, Guid id, CancellationToken ct);
    Task<TrabajoProgramadoCentro?> TrabajoAsync(Guid centro, Guid id, CancellationToken ct);
    Task<SolicitudPermisoTrabajoCentro?> SolicitudAsync(Guid centro, Guid id, CancellationToken ct);
    void Agregar(SolicitudPermisoTrabajoCentro solicitud);
    Task<ContratoAcceso?> ContratoAsync(Guid centro, Guid clienteEmpresarial, Guid id, CancellationToken ct);
    Task<ActividadContrato?> ActividadAsync(Guid contrato, Guid id, CancellationToken ct);
    void Agregar(ZonaTrabajoCentro zona);
    void Agregar(TrabajoProgramadoCentro trabajo);
    void Agregar(MedidaConcurrenciaCentro medida);
    Task<bool> GuardarAsync(CancellationToken ct);
}

public sealed class PlanificarCentroCommandHandler(IAutorizacionInbound autorizacion,
    IMatricesConcurrenciaCentro matrices, IPlanificacionCentro plan, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    ITenantActual tenant, ICurrentUserService usuario, ISender mediador, ITransaccionDeComando transaccion, TimeProvider reloj)
    : IRequestHandler<PlanificarCentroCommand, Result<Guid>>
{
    public static readonly Error NoDisponible = Error.Crear("PlanificacionCentro.NoDisponible",
        "No se puede configurar la coordinación preventiva de este Centro.");
    public static readonly Error Cambio = Error.Crear("PlanificacionCentro.Cambio",
        "Revisa la versión, la vigencia del contrato y los trabajos pendientes de la zona.");
    public static readonly Error NoValida = Error.Crear("PlanificacionCentro.NoValida",
        "Revisa el nombre de la zona, el horario del trabajo o el texto de la medida.");

    public async Task<Result<Guid>> Handle(PlanificarCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);
        if (request.CentroId == Guid.Empty || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo<Guid>(NoDisponible);
        var centro = request.CentroId;
        Guid id = default;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            invalidador.Invalidar();
            if (await matrices.ClienteEmpresarialAsync(centro, ct) is not { } clienteEmpresarial
                || !await PermitidoAsync(clienteEmpresarial, ct))
                return Result.Fallo(NoDisponible);
            await matrices.BloquearAsync(centro, ct);
            invalidador.Invalidar();
            if (await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
                || !await PermitidoAsync(clienteEmpresarial, ct))
                return Result.Fallo(NoDisponible);
            try
            {
                var ahora = reloj.GetUtcNow().UtcDateTime;
                switch (request.Operacion)
                {
                    case ConfigurarDocumentosPermiso configurar:
                        {
                            if (configurar.Seleccion is not { Valida: true } seleccion)
                                return Result.Fallo(NoValida);
                            var previa = (await plan.ReglasActualesAsync(centro, [seleccion.ActividadId], ct))
                                .SingleOrDefault(r => r.Tipo == seleccion.Tipo);
                            if (previa?.Id != configurar.RevisionEsperadaId
                                || previa is not null && (previa.TenantId != propietario || previa.CentroId != centro))
                                return Result.Fallo(Cambio);
                            var regla = ReglaDocumentalPermisoCentro.Configurar(centro, seleccion.ActividadId, seleccion.Tipo,
                                previa, seleccion.Formacion, seleccion.EntregaEpi, actor, ahora);
                            plan.Agregar(regla);
                            id = regla.Id;
                            break;
                        }
                    case CrearZona crear:
                        var nueva = new ZonaTrabajoCentro(centro, crear.Nombre, actor, ahora);
                        plan.Agregar(nueva);
                        id = nueva.Id;
                        break;
                    case RenombrarZona editar:
                        var zona = await plan.ZonaAsync(centro, editar.ZonaId, ct);
                        if (zona is null || zona.Version != editar.Version)
                            return Result.Fallo(Cambio);
                        zona.Renombrar(editar.Nombre, actor, ahora);
                        id = zona.Id;
                        break;
                    case RetirarZona retirar:
                        var antigua = await plan.ZonaAsync(centro, retirar.ZonaId, ct);
                        if (antigua is null || antigua.Version != retirar.Version)
                            return Result.Fallo(Cambio);
                        antigua.Retirar(actor, ahora);
                        id = antigua.Id;
                        break;
                    case SolicitarPermisoTrabajo pedir:
                        if (await plan.TrabajoAsync(centro, pedir.TrabajoId, ct) is not { } trabajo
                            || trabajo.Version != pedir.VersionTrabajo
                            || await plan.ContratoAsync(centro, clienteEmpresarial, trabajo.ContratoAccesoId, ct) is not { } contrato
                            || await plan.ActividadAsync(contrato.Id, trabajo.ActividadContratoId, ct) is not { } actividad
                            || await plan.ZonaAsync(centro, trabajo.ZonaId, ct) is not { } ubicacion)
                            return Result.Fallo(Cambio);
                        var solicitud = new SolicitudPermisoTrabajoCentro(trabajo, pedir.VersionTrabajo, contrato,
                            actividad, ubicacion, pedir.TrabajadorOrigenId, pedir.Tipo, pedir.DesdeUtc, pedir.HastaUtc, actor, ahora);
                        plan.Agregar(solicitud);
                        id = solicitud.Id;
                        break;
                    case RetirarSolicitudPermisoTrabajo retirada:
                        if (await plan.SolicitudAsync(centro, retirada.SolicitudId, ct) is not { } anterior)
                            return Result.Fallo(Cambio);
                        anterior.Retirar(actor, ahora);
                        id = anterior.Id;
                        break;
                    case CancelarTrabajo cancelar:
                        var pendiente = await plan.TrabajoAsync(centro, cancelar.TrabajoId, ct);
                        if (pendiente is null || pendiente.Version != cancelar.Version)
                            return Result.Fallo(Cambio);
                        pendiente.Cancelar(actor, ahora);
                        id = pendiente.Id;
                        break;
                    case AcordarMedida acuerdo:
                        if (await matrices.ActualAsync(centro, ct) is not { } matriz || matriz.Id != acuerdo.MatrizId
                            || await VigenteAsync(clienteEmpresarial, acuerdo.PrimerTrabajoId, acuerdo.PrimeraVersion, ct) is not { } primero
                            || await VigenteAsync(clienteEmpresarial, acuerdo.SegundoTrabajoId, acuerdo.SegundaVersion, ct) is not { } segundo)
                            return Result.Fallo(Cambio);
                        var medida = MedidaConcurrenciaCentro.Acordar(matriz, primero, segundo, acuerdo.Medida,
                            actor, reloj.GetUtcNow().UtcDateTime);
                        plan.Agregar(medida);
                        id = medida.Id;
                        break;
                    case ProgramarTrabajo alta:
                        id = await ProgramarAsync(clienteEmpresarial, alta, null, ahora, ct);
                        break;
                    case ReprogramarTrabajo mover:
                        var actual = await plan.TrabajoAsync(centro, mover.TrabajoId, ct);
                        if (actual is null || actual.Version != mover.Version)
                            return Result.Fallo(Cambio);
                        id = await ProgramarAsync(clienteEmpresarial, new(actual.ContratoAccesoId,
                            actual.ParticipacionContratoAccesoId, actual.ActividadContratoId, mover.Franja), actual, ahora, ct);
                        break;
                    default:
                        return Result.Fallo(NoValida);
                }
            }
            catch (ArgumentException) { return Result.Fallo(NoValida); }
            catch (InvalidOperationException) { return Result.Fallo(Cambio); }

            if (id == Guid.Empty || !await plan.GuardarAsync(ct))
                return Result.Fallo(Cambio);
            invalidador.Invalidar();
            if (await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
                || !await PermitidoAsync(clienteEmpresarial, ct))
                return Result.Fallo(NoDisponible);
            return Result.Exito();
        }, cancellationToken);
        return resultado.EsExitoso ? Result.Exito(id) : Result.Fallo<Guid>(resultado.Error);

        async Task<TrabajoProgramadoCentro?> VigenteAsync(Guid clienteEmpresarial, Guid trabajo, Guid version, CancellationToken ct)
        {
            if (await plan.TrabajoAsync(centro, trabajo, ct) is not { } t || t.Version != version
                || await plan.ContratoAsync(centro, clienteEmpresarial, t.ContratoAccesoId, ct) is not { } contrato
                || contrato.Participaciones.SingleOrDefault(p => p.Id == t.ParticipacionContratoAccesoId) is not { } participacion
                || await plan.ActividadAsync(contrato.Id, t.ActividadContratoId, ct) is not { } actividad
                || await plan.ZonaAsync(centro, t.ZonaId, ct) is not { } zona)
                return null;
            return t.SigueVigente(contrato, participacion, actividad, zona) ? t : null;
        }

        async Task<Guid> ProgramarAsync(Guid clienteEmpresarial, ProgramarTrabajo alta, TrabajoProgramadoCentro? actual,
            DateTime ahora, CancellationToken ct)
        {
            if (alta.Franja is not { } f
                || await plan.ContratoAsync(centro, clienteEmpresarial, alta.ContratoId, ct) is not { } contrato
                || contrato.Participaciones.SingleOrDefault(p => p.Id == alta.ParticipacionId) is not { } participacion
                || await plan.ActividadAsync(contrato.Id, alta.ActividadContratoId, ct) is not { } actividad
                || await plan.ZonaAsync(centro, f.ZonaId, ct) is not { } zona)
                return Guid.Empty;
            if (actual is null)
            {
                actual = new(contrato, participacion, actividad, zona, f.DesdeUtc, f.HastaUtc, actor, ahora);
                plan.Agregar(actual);
            }
            else
                actual.Reprogramar(contrato, participacion, actividad, zona, f.DesdeUtc, f.HastaUtc, actor, ahora);
            return actual.Id;
        }

        async Task<bool> PermitidoAsync(Guid clienteEmpresarial, CancellationToken ct) =>
            tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            && (request.Operacion is not ConfigurarDocumentosPermiso
                || await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct))
            && (request.Operacion is not (SolicitarPermisoTrabajo or RetirarSolicitudPermisoTrabajo or ConfigurarDocumentosPermiso)
                || await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct))
            && await ContratoAccesoAutorizacion.GestionableAsync(clienteEmpresarial, alcance, ct)
            && await alcance.CentroVisibleAsync(centro, ct)
            && await mediador.Send(new LineaInboundVigenteQuery(), ct);
    }
}
