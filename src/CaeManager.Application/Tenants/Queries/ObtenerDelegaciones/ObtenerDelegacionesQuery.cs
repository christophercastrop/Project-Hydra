using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.AbrirAccesoSoporte;
using CaeManager.Domain.Tenants;
using MediatR;
using Microsoft.EntityFrameworkCore;
using CaeManager.Application.Tenants.Encargo;

namespace CaeManager.Application.Tenants.Queries.ObtenerDelegaciones;

/// <summary>
/// Delegaciones en las que participa el tenant de origen del usuario, en
/// cualquiera de los dos papeles: las que ha concedido (es el Cliente
/// Delegante) y las que ha recibido (es la Consultora). Alimenta la pantalla
/// de administración de delegaciones (hallazgo N-4 de Project-Hydra-Negocio/seguridad/INFORME-AUDITORIA-2.md).
///
/// Tenant de <b>origen</b>, no <c>ITenantActual</c>, por el mismo motivo que
/// los comandos de revocación: administrar delegaciones se hace desde la casa
/// de uno, nunca desde un Delegated Workspace ajeno que se esté operando.
///
/// Devuelve también las revocadas — el histórico de quién operó sobre qué es
/// justamente lo que conserva "desactivar, nunca borrar" (ADR-004 § 5.5), y
/// sin verlas no se puede reactivar una.
///
/// Los operadores de cada delegación, en cambio, son solo los que conceden su
/// rol hoy: una <c>AsignacionOperadorDelegado</c> revocada (P8) no aparece,
/// porque la lista es operativa —cada fila se puede retirar— y no distingue
/// estado. La fila revocada se conserva en base de datos con su motivo.
///
/// <para>
/// <b><paramref name="TenantAfectadoId"/>: solo estrecha, nunca amplía.</b> Con un Tenant
/// beneficiario delegado seleccionado, la pantalla pasa su Id y la lista se queda con las
/// delegaciones del Tenant de origen que tienen a ese Tenant en uno de sus dos extremos:
/// en el contexto de una Empresa gestionada, la cartera entera de delegaciones del Operador
/// CAE externo hacia otros Tenants no pinta nada (hallazgo 16 de la revisión 1 a 1 del
/// 2026-10-21). El predicado del Tenant de origen se conserva siempre: el Id seleccionado
/// es una coordenada de contexto, no autoridad, y no puede traer delegaciones en las que la
/// organización de origen no participa (la de Soporte TALVEG sobre ese Tenant, por ejemplo).
/// <c>null</c>, la organización propia: todas.
/// </para>
/// </summary>
[AreaDelEncargo("Tenants")]
public record ObtenerDelegacionesQuery(Guid? TenantAfectadoId = null) : IRequest<IReadOnlyList<DelegacionDto>>;

public record OperadorDelegadoDto(Guid AsignacionId, Guid UsuarioId, string Rol);

public record DelegacionDto(
    Guid Id,
    Guid TenantConsultoraId,
    string ConsultoraNombre,
    Guid TenantClienteId,
    string ClienteNombre,
    bool Activa,
    bool SomosLaConsultora,
    DateTime CreadoEnUtc,
    IReadOnlyList<OperadorDelegadoDto> Operadores,
    PropositoDelegacion Proposito,
    string? MotivoActivacion,
    DateTime? ExpiraEnUtc,
    bool OperacionDelTenantEntero = false)
{
    // OperacionDelTenantEntero: hay hoy una Asignación de Operación vigente del Tenant entero
    // del Operador CAE externo sobre el Tenant beneficiario (TenantsBeneficiariosAutorizados.
    // OperacionesDelTenantEnteroDeLaOrganizacion). Solo entonces el perfil de origen es el rol
    // que se ejerce; si no, la pantalla enseña el rol guardado, y en Soporte TALVEG siempre el de solo lectura
    // (TenantsBeneficiariosAutorizados.RolEjercidoEnTenantBeneficiario).
    // Etiqueta, no autoridad: ninguna puerta lo lee.

    /// <summary>
    /// Una delegación de soporte apagada no está "revocada": está
    /// aprovisionada y sin abrir, que es su estado normal en reposo.
    /// Distinguirlo importa porque el botón que corresponde es otro.
    /// </summary>
    public bool EsSoporte => Proposito == PropositoDelegacion.Soporte;

    public bool VentanaCaducada => ExpiraEnUtc is { } expira && expira <= DateTime.UtcNow;

    public bool AccesoVigente => Activa && !VentanaCaducada;
}

/// <summary>
/// <para>
/// <b>Quién lee.</b> La lista sale siempre acotada al Tenant de origen: cada extremo de la
/// DelegacionTenant (el Tenant propietario y el Operador CAE externo que la recibe) ve solo las
/// suyas, y un tercero no ve ninguna. Sin usuario o sin Tenant de origen, vacía. Lee quien tiene
/// uno de los perfiles que abren un Tenant beneficiario por la vía de Operación (Administrador,
/// Dirección CAE, Coordinador CAE, Consulta y Gestor CAE; decisión de Chris del 2026-10-20) como rol
/// efectivo de la sesión en el Tenant de origen, confirmado en Identity sobre la cuenta activa
/// (<see cref="EquipoDelOperadorCaeExterno.AlcanceDeLecturaAsync"/>): una Sesión Privilegiada de
/// plataforma no tiene rol de negocio, y una sesión limitada a Consulta sobre una cuenta de otro perfil
/// no la confirma Identity. Cliente, Control de acceso o un rol nulo no leen la lista. Leer no es
/// revocar: «Revocar acceso» sigue sin Consulta (<see cref="EquipoDelOperadorCaeExterno.PuedeAsync"/>).
/// </para>
/// <para>
/// <b>Recorte (Outbound).</b> Administrador y Dirección CAE ven todas las del Tenant de origen.
/// Coordinador CAE y Consulta, las que su organización recibe como Operador CAE externo hacia un
/// Tenant propietario que opera entero (Asignación de Operación del Tenant entero; una acotada no lo
/// abre). El Coordinador CAE, además, las de los Tenants propietarios de su cartera viva y de la de los
/// Gestores CAE de su equipo. El Gestor CAE, solo las de su cartera viva: en Outbound la Asignación de
/// Cartera limita su autorización (DECISION_LOG 2026-11-30, «Solo Inbound»). Las que su Tenant de
/// origen concede como Tenant propietario no las ven estos tres perfiles, igual que no las revocan ni
/// las reactivan: solo Administrador y Dirección CAE (decisión de Chris del 2026-12-01, opción A, en el
/// DECISION_LOG de Negocio).
/// </para>
/// <para>
/// La única otra entrada es la concesión AdminPlataforma global vigente
/// (<see cref="IAutorizacionAdminPlataforma"/>, el mismo predicado que <c>EsAdministradorPlataformaQuery</c>),
/// sin recorte de cartera y acotada igual al Tenant de origen: una sesión de plataforma puede no llevar
/// rol de negocio y es quien crea delegaciones desde esta pantalla. Sin el servicio (dobles de
/// prueba), esa entrada queda cerrada.
/// </para>
/// <para>
/// La Query sigue en la lista congelada de la red de lectura: la comprobación de cartera de
/// <c>IAlcanceDatosService</c> acota Clientes empresariales dentro del Tenant activo, y aquí se acotan
/// Tenants propietarios desde el Tenant de origen, con el catálogo de carteras vivas.
/// </para>
/// </summary>
public class ObtenerDelegacionesQueryHandler(
    ITenantsQueryContext dbContext, ICurrentUserService currentUserService, IOperacionesQueryContext operaciones,
    IDirectorioUsuariosService directorioUsuarios, ICatalogoIncorporacionCartera catalogo,
    Usuarios.IDirectorioEquipoCoordinador equipoCoordinador,
    IAutorizacionAdminPlataforma? autorizacionPlataforma = null)
    : IRequestHandler<ObtenerDelegacionesQuery, IReadOnlyList<DelegacionDto>>
{
    public async Task<IReadOnlyList<DelegacionDto>> Handle(
        ObtenerDelegacionesQuery request, CancellationToken cancellationToken)
    {
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        var tenantOrigenId = await currentUserService.ObtenerTenantOrigenIdAsync();
        if (usuarioId is null || tenantOrigenId is null) return [];

        var alcance = await EquipoDelOperadorCaeExterno.AlcanceDeLecturaAsync(
            null, currentUserService, directorioUsuarios, catalogo, equipoCoordinador, operaciones, dbContext, cancellationToken);
        if (alcance is not { TodoElOrigen: true }
            && autorizacionPlataforma is not null
            && await autorizacionPlataforma.PuedeGlobalmenteAsync(usuarioId.Value, cancellationToken))
            alcance = new AlcanceDeLectura(tenantOrigenId.Value, null);
        if (alcance is null || alcance.OrigenTenantId != tenantOrigenId.Value) return [];

        var tenantAfectadoId = request.TenantAfectadoId;
        var delegaciones = await (
            from delegacion in dbContext.DelegacionesTenant
            join consultora in dbContext.Tenants on delegacion.TenantConsultoraId equals consultora.Id
            join cliente in dbContext.Tenants on delegacion.TenantClienteId equals cliente.Id
            where delegacion.TenantConsultoraId == tenantOrigenId.Value || delegacion.TenantClienteId == tenantOrigenId.Value
            where tenantAfectadoId == null || consultora.Id == tenantAfectadoId || cliente.Id == tenantAfectadoId
            orderby delegacion.Activa descending, cliente.Nombre
            select new
            {
                delegacion.Id,
                delegacion.TenantConsultoraId,
                ConsultoraNombre = consultora.Nombre,
                delegacion.TenantClienteId,
                ClienteNombre = cliente.Nombre,
                BeneficiarioId = cliente.Id,
                delegacion.Activa,
                delegacion.CreadoEnUtc,
                delegacion.Proposito,
                delegacion.MotivoActivacion,
                delegacion.ExpiraEnUtc
            })
            .ToListAsync(cancellationToken);

        // Coordinador CAE, Consulta y Gestor CAE: solo como Operador CAE externo y hacia un Tenant propietario que alcanzan.
        if (!alcance.TodoElOrigen)
            delegaciones = delegaciones
                .Where(d => d.TenantConsultoraId == tenantOrigenId.Value && alcance.Alcanza(d.TenantClienteId))
                .ToList();

        if (delegaciones.Count == 0) return [];

        var delegacionIds = delegaciones.Select(d => d.Id).ToList();

        // Las mismas filas que cuentan para el acceso y para /usuarios: en Soporte TALVEG, solo la de la última ventana.
        var operadores = await TenantsBeneficiariosAutorizados.AsignacionesHeredadasQueRigen(dbContext)
            .Where(f => delegacionIds.Contains(f.Concesion.Id))
            .Select(f => new
            {
                DelegacionTenantId = f.Concesion.Id,
                f.Asignacion.Id,
                f.Asignacion.UsuarioId,
                Rol = f.Concesion.Proposito == PropositoDelegacion.Soporte ? RolesSoporte.SoloLectura : f.Asignacion.Rol
            })
            .ToListAsync(cancellationToken);

        var operadoresPorDelegacion = operadores
            .GroupBy(a => a.DelegacionTenantId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<OperadorDelegadoDto>)g
                    .Select(a => new OperadorDelegadoDto(a.Id, a.UsuarioId, a.Rol))
                    .ToList());

        // Pares (Operador CAE, Tenant beneficiario) con operación vigente del Tenant entero: el
        // mismo predicado que da acceso sin cartera (RolEnTenantDelegadoAsync).
        var origen = tenantOrigenId.Value;
        var operacionesDelTenantEntero = (await TenantsBeneficiariosAutorizados
                .OperacionesDelTenantEntero(operaciones, dbContext, DateTime.UtcNow)
                .Where(o => o.OperadorTenantId == origen || o.PropietarioTenantId == origen)
                .Select(o => new { o.OperadorTenantId, o.PropietarioTenantId })
                .ToListAsync(cancellationToken))
            .Select(o => (o.OperadorTenantId, o.PropietarioTenantId))
            .ToHashSet();

        return delegaciones.Select(d => new DelegacionDto(
            d.Id, d.TenantConsultoraId, d.ConsultoraNombre, d.TenantClienteId, d.ClienteNombre,
            d.Activa, d.TenantConsultoraId == tenantOrigenId.Value, d.CreadoEnUtc,
            operadoresPorDelegacion.GetValueOrDefault(d.Id, []),
            d.Proposito, d.MotivoActivacion, d.ExpiraEnUtc,
            operacionesDelTenantEntero.Contains((d.TenantConsultoraId, d.BeneficiarioId)))).ToList();
    }
}
