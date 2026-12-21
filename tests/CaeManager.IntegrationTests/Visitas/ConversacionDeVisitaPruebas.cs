using CaeManager.Application.Common;

namespace CaeManager.IntegrationTests.Visitas;

/// <summary>
/// Dependencias con las que <c>ObtenerDetalleVisitaQueryHandler</c> decide si enlaza la conversación de la Visita. Los arneses
/// que no miden ese enlace lo cierran con el módulo Comunicaciones apagado, que sale antes de leer quién consulta.
/// </summary>
internal static class ConversacionDeVisitaPruebas
{
    public static readonly IDisponibilidadComunicaciones Abiertas = new Disponibilidad(true);
    public static readonly IDisponibilidadComunicaciones Cerradas = new Disponibilidad(false);
    public static readonly ICurrentUserService SinUsuario = new CurrentUserServiceFalso();
    public static readonly ITenantActual SinTenant = new TenantFijo(null);

    private sealed class Disponibilidad(bool activo) : IDisponibilidadComunicaciones
    {
        public bool EstaActivo => activo;
    }

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }
}
