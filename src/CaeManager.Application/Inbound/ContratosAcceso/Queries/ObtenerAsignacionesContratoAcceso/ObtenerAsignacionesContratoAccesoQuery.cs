using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;

/// <summary>
/// Una asignación de un Trabajador del Tenant TEC al contrato, tal como la ve el Gestor CAE del Tenant TCE.
/// </summary>
/// <param name="AsignacionId">La que pide <c>DecidirAsignacionTrabajadorCommand</c> para confirmarla o rechazarla.</param>
/// <param name="Dni">Para cotejar antes de decidir y tras confirmar. Nulo en los rechazos.</param>
/// <param name="CentroId">El Centro del contrato al que se asignó, que es el que el contrato tiene hoy.</param>
/// <param name="DecididaEnUtc">Cuándo la decidió el Tenant TCE; null mientras está por confirmar.</param>
public record AsignacionContratoAccesoDto(
    Guid AsignacionId, Guid TrabajadorId, string Nombre, string Apellidos, string? Dni, EstadoAsignacionTrabajadorContrato Estado,
    Guid CentroId, DateTime AsignadaEnUtc, DateTime? DecididaEnUtc)
{
    public string? EmpresaEmpleadora { get; init; }
    public string? ReferenciaEmpleadora { get; init; }
}

/// <summary>
/// Las asignaciones de Trabajadores del Tenant TEC a un contrato de acceso del Tenant TCE, por confirmar, Confirmadas y
/// Rechazadas (asignaciones confirmables, DL 4792–4796): la lectura de <c>DecidirAsignacionTrabajadorCommand</c>.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerAsignacionesContratoAccesoQuery(Guid ContratoAccesoId) : IRequest<IReadOnlyList<AsignacionContratoAccesoDto>?>;

/// <summary>
/// <b>Autorización.</b> La de la decisión que alimenta: <see cref="CapacidadInbound.GestionarInbound"/> (quien solo lee Inbound
/// no ve a quién se asignó antes de confirmarlo), actor del lado de gestión (un usuario de portal no) y contrato dentro del
/// ámbito efectivo (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>) con su Centro visible, como
/// <c>ObtenerCredencialesContratoAccesoQuery</c>. Sin la capacidad, fuera del lado de gestión, con un contrato que no existe o
/// que no se ve: <c>null</c>, la misma respuesta para todo, sin oráculo de qué contratos hay, y sin llamar a la base del
/// Tenant TEC. Lo único que escribe es la traza de la lectura (DN-c), y la escriben las funciones de la base, no este handler.
/// <para>
/// <b>Qué devuelve.</b> Lo que da <see cref="ILectorAsignacionesContratoTce"/>: con el gate C1 a C3 del contrato, las
/// asignaciones al Centro actual del contrato, de Trabajadores no eliminados ni anonimizados, en los tres estados, con
/// nombre y apellidos: las sin retirar y las Rechazadas aunque el Tenant TEC las haya retirado después (D2). Sin el gate, una lista vacía.
/// La identidad de cotejo y la Empresa empleadora solo se muestran en las pendientes y confirmadas.
/// La función excluye las retiradas salvo el historial de rechazo, que aquí también se protege.
/// </para>
/// <para>
/// <b>Huecos declarados.</b> (1) Vehículos y máquinas no tienen modelo de asignación: no salen. (2) Una asignación por
/// confirmar o Confirmada que el Tenant TEC retira deja de salir, y la lista no dice si una Rechazada se retiró después.
/// (3) El gate C1 a C3 incluye el contrato en curso: antes de su <c>FechaInicio</c> la lista sale vacía aunque la decisión
/// sí se pueda tomar.
/// </para>
/// <para>
/// <b>Traza (DN-c).</b> Cada lectura que el gate da deja una fila <c>Asignaciones</c> en <c>AccesosLecturaInbound</c> del
/// Tenant TEC, como la lectura de perfiles, y desde la traza confirmada (<c>AnadeLecturaAsignacionesConTestigo</c>) esa fila se
/// confirma, como reserva, antes de que la lectura entregue datos. Las dos llamadas tienen que ir en transacciones distintas:
/// por eso el lector rechaza toda transacción del llamante y este handler no puede ir dentro de una.
/// </para>
/// </summary>
public class ObtenerAsignacionesContratoAccesoQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ILectorAsignacionesContratoTce lector)
    : IRequestHandler<ObtenerAsignacionesContratoAccesoQuery, IReadOnlyList<AsignacionContratoAccesoDto>?>
{
    public async Task<IReadOnlyList<AsignacionContratoAccesoDto>?> Handle(
        ObtenerAsignacionesContratoAccesoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return null;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return null;

        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.Id == request.ContratoAccesoId)
            .Select(c => new { c.Id, c.CentroId, c.ClienteEmpresarialId })
            .FirstOrDefaultAsync(cancellationToken);
        if (contrato is null
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(contrato.CentroId, cancellationToken))
            return null;

        var filas = await lector.AsignacionesDelContratoAsync(contrato.Id, cancellationToken);
        return filas
            .Where(f => f.CentroId == contrato.CentroId)
            .Select(f =>
            {
                var estado = Enum.TryParse<EstadoAsignacionTrabajadorContrato>(f.Estado, ignoreCase: false, out var leido)
                             && Enum.IsDefined(leido)
                    ? leido
                    : throw new InvalidOperationException(
                        $"app_inbound_tce_asignaciones_del_contrato_v2 devolvió un estado inesperado: {f.Estado}.");
                var cotejo = estado is EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
                    or EstadoAsignacionTrabajadorContrato.Confirmada;
                return new AsignacionContratoAccesoDto(
                    f.AsignacionId, f.TrabajadorId, f.Nombre, f.Apellidos, cotejo ? f.Dni : null,
                    estado, f.CentroId, f.AsignadaEnUtc, f.DecididaEnUtc)
                {
                    EmpresaEmpleadora = cotejo ? f.EmpresaEmpleadora : null,
                    ReferenciaEmpleadora = cotejo ? f.ReferenciaEmpleadora : null,
                };
            })
            .ToList();
    }
}
