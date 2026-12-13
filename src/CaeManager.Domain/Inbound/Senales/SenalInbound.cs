using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Senales;

/// <summary>De qué avisa una <see cref="SenalInbound"/>. Lista cerrada: la repite el CHECK <c>CK_SenalesInbound_Tipo</c>.</summary>
public enum TipoSenalInbound
{
    /// <summary>
    /// El Tenant TEC ha subido un Documento que el Tenant TCE puede leer por el contrato de la señal (X-1). El id es el del
    /// Documento en el Tenant TEC.
    /// </summary>
    DocumentoSubido,

    /// <summary>
    /// El Tenant TEC ha declarado o cambiado el perfil (puesto, Actividades o riesgos) de un Trabajador asignado y confirmado
    /// en el contrato de la señal, que el Tenant TCE puede leer por X-1 (IN-43b). El id es el del Trabajador en el Tenant TEC.
    /// </summary>
    PerfilTrabajadorCambiado,
}

/// <summary>
/// Aviso sin datos del Tenant TEC al Tenant TCE (X-3, B-12; D-3 del plan de Inbound): «hay algo nuevo en el Tenant TEC que
/// puedes leer por este contrato». Vive en el Tenant TCE, que es quien la consume; su Tenant propietario es el Tenant TCE.
///
/// <para>
/// <b>Solo ids.</b> Lleva el tipo, el id del objeto en el Tenant TEC (<see cref="ObjetoId"/>), el Tenant TEC
/// (<see cref="TenantOrigenId"/>) y el contrato de acceso propio por el que se lee (<see cref="ContratoAccesoId"/>). Ni datos
/// personales, ni texto libre, ni usuario: lo que haya que saber se lee después por X-1, con su traza en el Tenant TEC.
/// </para>
///
/// <para>
/// <b>Solo la escribe la base.</b> Tanto <c>app_inbound_senalar(tipo, id)</c> como la recuperación de Documentos
/// por <c>app_inbound_recuperar_senal(evento)</c> calculan a qué Tenants TCE avisar con la condición de X-1
/// (<c>app_inbound_lectura_del_contrato</c> y
/// <c>app_inbound_documentos_del_contrato</c> para un Documento, o <c>app_inbound_trabajadores_con_perfil_del_contrato</c>,
/// la misma de la lectura, para el perfil declarado de un Trabajador), nunca por parámetro. <c>cae_app_runtime</c> no tiene <c>INSERT</c> ni
/// <c>DELETE</c>: el Tenant TCE la lee y la marca como procesada (<see cref="MarcarProcesada"/>), una vez. Por eso no hay
/// constructor público.
/// </para>
/// </summary>
public class SenalInbound : EntidadConTenant
{
    /// <summary>El Tenant TEC que avisa. Sin FK: es otro Tenant.</summary>
    public Guid TenantOrigenId { get; private set; }

    /// <summary>El contrato de acceso de este Tenant TCE por el que se lee el objeto (FK compuesta).</summary>
    public Guid ContratoAccesoId { get; private set; }

    public TipoSenalInbound Tipo { get; private set; }

    /// <summary>
    /// El id del objeto en el Tenant TEC: un Documento en <see cref="TipoSenalInbound.DocumentoSubido"/> y un Trabajador en
    /// <see cref="TipoSenalInbound.PerfilTrabajadorCambiado"/>. Sin FK.
    /// </summary>
    public Guid ObjetoId { get; private set; }

    public DateTime CreadaEnUtc { get; private set; }

    /// <summary>Cuándo la procesó el Tenant TCE. Se escribe una sola vez.</summary>
    public DateTime? ProcesadaEnUtc { get; private set; }

    public bool EstaProcesada => ProcesadaEnUtc is not null;

    private SenalInbound()
    {
        // Requerido por EF Core. La fila nace en las funciones de señalización.
    }

    /// <summary>
    /// Marca la señal como procesada. Una sola vez y nunca antes de que naciera; lo repiten el disparador
    /// <c>TR_SenalesInbound_SoloSeProcesa</c> y el CHECK <c>CK_SenalesInbound_ProcesadaNoAnterior</c>.
    /// </summary>
    public void MarcarProcesada(DateTime ahoraUtc)
    {
        if (EstaProcesada)
            throw new InvalidOperationException("La señal ya estaba procesada.");
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante debe estar en UTC.", nameof(ahoraUtc));
        if (ahoraUtc < CreadaEnUtc)
            throw new ArgumentException("La señal no se procesa antes de nacer.", nameof(ahoraUtc));

        ProcesadaEnUtc = ahoraUtc;
    }
}
