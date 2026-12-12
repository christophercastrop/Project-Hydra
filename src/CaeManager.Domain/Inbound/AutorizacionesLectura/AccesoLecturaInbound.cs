using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.AutorizacionesLectura;

/// <summary>Qué hizo el Tenant lector en un <see cref="AccesoLecturaInbound"/>.</summary>
public enum TipoAccesoLecturaInbound
{
    /// <summary>Listó los metadatos de los Documentos autorizados (sin referencia de archivo).</summary>
    Listado,

    /// <summary>Pidió la referencia del archivo de un Documento autorizado.</summary>
    Apertura,

    /// <summary>
    /// Leyó el puesto, las Actividades y los riesgos del perfil de los Trabajadores asignados al contrato (IN-43b, DN-c), sin
    /// referencia de Documento. Lo escribe <c>app_inbound_perfiles_del_contrato</c>.
    /// </summary>
    Perfiles,

    /// <summary>
    /// Leyó las asignaciones de Trabajadores a un contrato de acceso suyo, con nombre y apellidos, y el DNI de las Confirmadas
    /// (DECISION_LOG 2026-12-05, D7), sin referencia de Documento. Lo escribe <c>app_inbound_tce_asignaciones_del_contrato</c>
    /// (v1, ranura anterior) o, desde <c>AnadeLecturaAsignacionesConTestigo</c>, la reserva que consume su v2.
    /// </summary>
    Asignaciones
}

/// <summary>
/// Una lectura entre Tenants (Inbound M1, PR 3; amparo por consentimiento desde B-09a2): el Tenant del Cliente empresarial (<see cref="TenantLectorId"/>) leyó,
/// por un contrato de acceso suyo, Documentos de este Tenant, el de la Empresa contratista, que es su Tenant propietario.
/// Vive aquí, con <see cref="EntidadConTenant.TenantId"/> estándar, para que el Tenant propietario del dato sepa quién
/// leyó qué de lo suyo.
///
/// <para>
/// <b>Solo la escribe la base.</b> La inserta cada llamada que da lectura de las funciones <c>SECURITY DEFINER</c>
/// <c>app_inbound_documentos_autorizados</c> (<see cref="TipoAccesoLecturaInbound.Listado"/>) y
/// <c>app_inbound_archivo_autorizado</c> (<see cref="TipoAccesoLecturaInbound.Apertura"/>), y desde IN-43b
/// <c>app_inbound_perfiles_del_contrato</c> (<see cref="TipoAccesoLecturaInbound.Perfiles"/>: el perfil de los Trabajadores
/// asignados, no Documentos), y <c>app_inbound_tce_asignaciones_del_contrato</c> (<see cref="TipoAccesoLecturaInbound.Asignaciones"/>:
/// las asignaciones de Trabajadores al contrato), con el Tenant lector, el
/// Tenant de origen y el usuario del contexto firmado, nunca de un parámetro. Desde <c>AnadeReservaDeLecturaInbound</c> también
/// la inserta <c>app_inbound_reservar_lectura</c>: una traza reservada, con la transacción que la insertó en la columna
/// <c>XidReserva</c> y su consumo en <c>ConsumidaEnUtc</c>. Desde <c>AnadeLecturaAsignacionesConTestigo</c> la llama la lectura
/// de asignaciones, y <c>app_inbound_tce_asignaciones_del_contrato_v2</c> solo entrega filas contra una reserva confirmada,
/// que marca como consumida. Esas dos columnas solo las escriben
/// funciones de la base y no entran en este modelo; el <c>SELECT</c> de tabla de los roles de aplicación también las cubre. <c>cae_app_runtime</c> y
/// <c>cae_app_soporte</c> solo tienen <c>SELECT</c>: la aplicación lo lee y nadie lo reescribe. Por eso no hay
/// constructor público ni métodos: EF solo la materializa.
/// </para>
///
/// <para>
/// <see cref="UsuarioId"/> es una cuenta de otro Tenant (sin FK), y <see cref="ContratoAccesoId"/> un contrato del
/// Tenant lector, que aquí tampoco admite FK. Lo que amparó la lectura sí es de este Tenant (FK compuesta), y es
/// exactamente uno de los dos (CHECK <c>CK_AccesosLecturaInbound_UnAmparo</c>): <see cref="ConsentimientoId"/> en toda
/// lectura desde B-09a2, o <see cref="AutorizacionId"/> en las anteriores, de la autorización M1 que ya no da lectura.
/// </para>
/// </summary>
public class AccesoLecturaInbound : EntidadConTenant
{
    /// <summary>La autorización M1 que amparó la lectura; null desde B-09a2.</summary>
    public Guid? AutorizacionId { get; private set; }

    /// <summary>El consentimiento único del Tenant TEC que amparó la lectura (B-09a2); null en las lecturas anteriores.</summary>
    public Guid? ConsentimientoId { get; private set; }

    public Guid ContratoAccesoId { get; private set; }
    public Guid TenantLectorId { get; private set; }

    /// <summary>El Tenant de origen del usuario lector cuando no es el propio Tenant lector (el Operador CAE externo Inbound, si lo hay).</summary>
    public Guid? TenantOrigenLectorId { get; private set; }

    public Guid UsuarioId { get; private set; }

    /// <summary>El Documento abierto; null en un <see cref="TipoAccesoLecturaInbound.Listado"/> y en una lectura de <see cref="TipoAccesoLecturaInbound.Perfiles"/> o de <see cref="TipoAccesoLecturaInbound.Asignaciones"/>.</summary>
    public Guid? DocumentoId { get; private set; }

    public TipoAccesoLecturaInbound Tipo { get; private set; }
    public DateTime MomentoUtc { get; private set; }

    private AccesoLecturaInbound()
    {
        // Requerido por EF Core. Las filas las inserta solo la base.
    }
}
