using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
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
    // que se ejerce; si no, la pantalla enseña el rol guardado (TenantsBeneficiariosAutorizados.RolEjercidoEnTenantBeneficiario).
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
/// suyas, y un tercero no ve ninguna. Además, sin usuario o sin Tenant de origen, vacía; y vacía
/// también si el perfil de la sesión en el Tenant de origen
/// (<see cref="ICurrentUserService.ObtenerPerfilQueDecideAlcanceAsync"/>, la sesión y no Identity)
/// no es uno de los cuatro roles que tienen alguna autoridad sobre lo que la pantalla enseña:
/// Administrador, Dirección CAE, Coordinador CAE y Gestor CAE (los de
/// <see cref="EquipoDelOperadorCaeExterno"/>, que revocan; el Administrador del Tenant propietario
/// es además quien reactiva y retira personas). Consulta, Cliente, Control de acceso o un rol nulo
/// no leen la lista. La única otra entrada es la concesión AdminPlataforma global vigente
/// (<see cref="IAutorizacionAdminPlataforma"/>, el mismo predicado que <c>EsAdministradorPlataformaQuery</c>):
/// una sesión de plataforma puede no llevar el rol Administrador y es quien crea delegaciones
/// desde esta pantalla. Sin el servicio (dobles de prueba), esa entrada queda cerrada.
/// </para>
/// <para>
/// Hoy no recorta por Asignación de Cartera: un Gestor CAE o un Coordinador CAE del Operador CAE
/// externo ve todas las delegaciones de su organización, aunque revocar ya se acote a su cartera viva
/// (<see cref="EquipoDelOperadorCaeExterno"/>). Si la lectura debe acotarse igual está pendiente de
/// decisión: la lectura de Q25 que quita la cartera como límite vale solo para Inbound (DECISION_LOG
/// 2026-11-30). Por eso la Query no llama a la comprobación de cartera y sigue en la lista congelada
/// de la red de lectura, con este motivo.
/// </para>
/// </summary>
public class ObtenerDelegacionesQueryHandler(
    ITenantsQueryContext dbContext, ICurrentUserService currentUserService, IOperacionesQueryContext operaciones,
    IAutorizacionAdminPlataforma? autorizacionPlataforma = null)
    : IRequestHandler<ObtenerDelegacionesQuery, IReadOnlyList<DelegacionDto>>
{
    private static readonly string[] RolesQueLeen =
    [
        EquipoDelOperadorCaeExterno.Administrador, EquipoDelOperadorCaeExterno.DireccionCae,
        EquipoDelOperadorCaeExterno.CoordinadorCae, EquipoDelOperadorCaeExterno.GestorCae,
    ];

    public async Task<IReadOnlyList<DelegacionDto>> Handle(
        ObtenerDelegacionesQuery request, CancellationToken cancellationToken)
    {
        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        var tenantOrigenId = await currentUserService.ObtenerTenantOrigenIdAsync();
        if (usuarioId is null || tenantOrigenId is null) return [];
        if (!await PuedeLeerAsync(usuarioId.Value, cancellationToken)) return [];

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

        if (delegaciones.Count == 0) return [];

        var delegacionIds = delegaciones.Select(d => d.Id).ToList();

        var operadores = await dbContext.AsignacionesOperadorDelegado
            .Where(a => delegacionIds.Contains(a.DelegacionTenantId))
            .Select(a => new { a.DelegacionTenantId, a.Id, a.UsuarioId, a.Rol })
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

    private async Task<bool> PuedeLeerAsync(Guid usuarioId, CancellationToken cancellationToken) =>
        await currentUserService.ObtenerPerfilQueDecideAlcanceAsync() is { } perfil && RolesQueLeen.Contains(perfil)
        || autorizacionPlataforma is not null && await autorizacionPlataforma.PuedeGlobalmenteAsync(usuarioId, cancellationToken);
}
