using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.AccesoFisico;

/// <summary>
/// Una fila de la bitácora de control de acceso físico (plan de control de acceso físico, AF-06): una entrada o una salida
/// de un Trabajador de una Empresa contratista en un Centro del Tenant TCE, que es su Tenant propietario.
///
/// <para>
/// <b>Solo inserción.</b> No hay ningún método que cambie una fila ya escrita ni borrado lógico: una corrección es otra
/// fila. La tabla lo impone también en la base (el runtime solo tiene <c>SELECT</c> e <c>INSERT</c> y un trigger rechaza
/// <c>UPDATE</c> y <c>DELETE</c>). El plazo de conservación y la purga están sin decidir (D-11): esta entidad no los
/// modela. Atender una supresión anonimizando <see cref="SujetoNombre"/> (como prevé el plan) exigirá una excepción acotada
/// a esa columna en el trigger, en su propia migración; hoy nadie puede reescribirla.
/// </para>
///
/// <para>
/// <b>Procedencia sin FK hacia el otro Tenant.</b> <see cref="TenantOrigenId"/> (el Tenant TEC de la Empresa contratista) y
/// <see cref="TrabajadorOrigenId"/> son identificadores del otro Tenant, como en <see cref="CredencialAcceso"/>, y el nombre
/// es una instantánea del momento del registro (<see cref="SujetoNombre"/>), porque la bitácora tiene que sobrevivir a que el
/// Trabajador cambie o desaparezca en su Tenant. El Centro, el contrato de acceso, la Empresa contratista y la credencial sí
/// son del Tenant TCE y llevan FK compuesta con <c>TenantId</c>.
/// </para>
///
/// <para>
/// <b>Quién registra.</b> Exactamente uno de <see cref="RegistradoPorUsuarioId"/> (una persona del Tenant TCE en la portería)
/// o <see cref="PuntoDeAccesoId"/> (un lector de tercero, AF-13a). El cierre automático (<see cref="TipoRegistroAcceso.SalidaAutomatica"/>,
/// AF-10) no tiene ninguno de los dos, y su Medio y su actor están sin fijar: esta fábrica no lo crea, y la base tampoco
/// (<c>CK_RegistrosAcceso_TipoValido</c> no incluye el valor) hasta que AF-10 lo decida en su propia migración. La regla «no hay salida sin entrada abierta»
/// (D-4) necesita leer otras filas y la aplica el comando de AF-06b, no la entidad.
/// </para>
/// </summary>
public class RegistroAcceso : EntidadConTenant, CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria
{
    // El nombre del Trabajador (de otro Tenant) no llega en claro al historial de auditoría, como en CredencialAcceso.
    IReadOnlyCollection<string> CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(SujetoNombre)];

    public const int LongitudMaximaSujetoNombre = CredencialAcceso.LongitudMaximaSujetoNombre;

    public Guid CentroId { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid EmpresaContratistaId { get; private set; }

    public Guid CredencialId { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    public Guid TrabajadorOrigenId { get; private set; }
    public string SujetoNombre { get; private set; } = string.Empty;

    public TipoRegistroAcceso Tipo { get; private set; }
    public MedioRegistroAcceso Medio { get; private set; }

    /// <summary>Lo que decía la evaluación cuando se registró; no se recalcula después.</summary>
    public VeredictoRegistroAcceso VeredictoAlRegistrar { get; private set; }

    /// <summary>Hora del dispositivo que registró (sin conexión puede ir desviada): la que ordena la bitácora.</summary>
    public DateTime OcurridoEnUtc { get; private set; }

    /// <summary>Hora del servidor al guardar la fila.</summary>
    public DateTime RegistradoEnUtc { get; private set; }

    public Guid? RegistradoPorUsuarioId { get; private set; }

    /// <summary>
    /// Lector de tercero (AF-13a). Sin FK: la tabla de puntos de acceso todavía no existe.
    /// </summary>
    // shortcut: PuntoDeAccesoId sin FK hasta que AF-13a cree PuntosDeAcceso; esa migración añade la FK compuesta (TenantId, PuntoDeAccesoId).
    public Guid? PuntoDeAccesoId { get; private set; }

    /// <summary>La pone quien origina el evento (portería, dispositivo sin conexión o lector); única por Tenant.</summary>
    public Guid ClaveIdempotencia { get; private set; }

    /// <summary>Fecha de los datos de la instantánea con la que decidió el dispositivo sin conexión (AF-12a).</summary>
    public DateTime? FechaDatosInstantaneaUtc { get; private set; }

    private RegistroAcceso()
    {
        // Requerido por EF Core.
    }

    /// <summary>Dónde: el Centro, el contrato de acceso que ampara la entrada y la Empresa contratista, todos del Tenant TCE.</summary>
    public sealed record LugarRegistroAcceso(Guid CentroId, Guid ContratoAccesoId, Guid EmpresaContratistaId);

    /// <summary>Quién entra o sale: la credencial leída y la instantánea de su sujeto en el Tenant TEC.</summary>
    public sealed record Sujeto(Guid CredencialId, Guid TenantOrigenId, Guid TrabajadorOrigenId, string Nombre);

    public static RegistroAcceso Registrar(
        TipoRegistroAcceso tipo,
        MedioRegistroAcceso medio,
        LugarRegistroAcceso lugar,
        Sujeto sujeto,
        VeredictoRegistroAcceso veredictoAlRegistrar,
        DateTime ocurridoEnUtc,
        DateTime registradoEnUtc,
        Guid? registradoPorUsuarioId,
        Guid? puntoDeAccesoId,
        Guid claveIdempotencia,
        DateTime? fechaDatosInstantaneaUtc = null)
    {
        ArgumentNullException.ThrowIfNull(lugar);
        ArgumentNullException.ThrowIfNull(sujeto);
        if (!Enum.IsDefined(tipo))
            throw new ArgumentException("El tipo de registro no es válido.", nameof(tipo));
        if (tipo == TipoRegistroAcceso.SalidaAutomatica)
            throw new ArgumentException(
                "La salida automática la registra el cierre automático (AF-10), que todavía no tiene Medio ni actor fijados.", nameof(tipo));
        if (!Enum.IsDefined(medio))
            throw new ArgumentException("El medio de registro no es válido.", nameof(medio));
        if (!Enum.IsDefined(veredictoAlRegistrar))
            throw new ArgumentException("El veredicto al registrar no es válido.", nameof(veredictoAlRegistrar));

        ExigirId(lugar.CentroId, "el Centro");
        ExigirId(lugar.ContratoAccesoId, "el contrato de acceso");
        ExigirId(lugar.EmpresaContratistaId, "la Empresa contratista");
        ExigirId(sujeto.CredencialId, "la credencial");
        ExigirId(sujeto.TenantOrigenId, "el Tenant de la Empresa contratista");
        ExigirId(sujeto.TrabajadorOrigenId, "el Trabajador");
        ExigirId(claveIdempotencia, "la clave de idempotencia");
        if (string.IsNullOrWhiteSpace(sujeto.Nombre))
            throw new ArgumentException("El registro necesita el nombre de su sujeto.", nameof(sujeto));
        if (sujeto.Nombre.Trim().Length > LongitudMaximaSujetoNombre)
            throw new ArgumentException($"El nombre del sujeto no puede superar {LongitudMaximaSujetoNombre} caracteres.", nameof(sujeto));

        // Exactamente uno: una persona en la portería o un punto de acceso, nunca los dos ni ninguno.
        if (registradoPorUsuarioId == Guid.Empty || puntoDeAccesoId == Guid.Empty)
            throw new ArgumentException("Quien registra no puede ser un identificador vacío.");
        if (registradoPorUsuarioId.HasValue == puntoDeAccesoId.HasValue)
            throw new ArgumentException("El registro lo hace una persona o un punto de acceso: exactamente uno de los dos.");

        if (medio == MedioRegistroAcceso.SinConexion && fechaDatosInstantaneaUtc is null)
            throw new ArgumentException(
                "Un registro sin conexión necesita la fecha de los datos de la instantánea con la que decidió.", nameof(fechaDatosInstantaneaUtc));

        ExigirUtc(ocurridoEnUtc, nameof(ocurridoEnUtc));
        ExigirUtc(registradoEnUtc, nameof(registradoEnUtc));
        if (fechaDatosInstantaneaUtc is { } fecha)
            ExigirUtc(fecha, nameof(fechaDatosInstantaneaUtc));

        return new RegistroAcceso
        {
            CentroId = lugar.CentroId,
            ContratoAccesoId = lugar.ContratoAccesoId,
            EmpresaContratistaId = lugar.EmpresaContratistaId,
            CredencialId = sujeto.CredencialId,
            TenantOrigenId = sujeto.TenantOrigenId,
            TrabajadorOrigenId = sujeto.TrabajadorOrigenId,
            SujetoNombre = sujeto.Nombre.Trim(),
            Tipo = tipo,
            Medio = medio,
            VeredictoAlRegistrar = veredictoAlRegistrar,
            OcurridoEnUtc = ocurridoEnUtc,
            RegistradoEnUtc = registradoEnUtc,
            RegistradoPorUsuarioId = registradoPorUsuarioId,
            PuntoDeAccesoId = puntoDeAccesoId,
            ClaveIdempotencia = claveIdempotencia,
            FechaDatosInstantaneaUtc = fechaDatosInstantaneaUtc,
        };
    }

    private static void ExigirId(Guid id, string que)
    {
        if (id == Guid.Empty)
            throw new ArgumentException($"El registro de acceso necesita {que}.");
    }

    private static void ExigirUtc(DateTime momento, string parametro)
    {
        if (momento.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Las horas de la bitácora van en UTC.", parametro);
    }
}

public enum TipoRegistroAcceso
{
    Entrada = 0,
    Salida = 1,

    /// <summary>Cierre automático pasado un plazo por Centro (AF-10). Todavía no se crea: ver <see cref="RegistroAcceso"/>.</summary>
    SalidaAutomatica = 2,
}

public enum MedioRegistroAcceso
{
    PorteriaWeb = 0,

    /// <summary>Dispositivo de portería sin conexión (AF-12): lleva la fecha de los datos de su instantánea.</summary>
    SinConexion = 1,

    /// <summary>Lector o torno de tercero por la API (AF-13).</summary>
    LectorTercero = 2,

    Manual = 3,
}

/// <summary>
/// El veredicto de la comprobación en el momento del registro (los mismos valores autorizantes de AF-05b). Una salida se
/// admite aunque ya no esté autorizado (D-4), y un evento sin conexión que hoy no se habría admitido se guarda marcado.
/// </summary>
public enum VeredictoRegistroAcceso
{
    Autorizado = 0,
    AutorizadoEnTolerancia = 1,
    NoAutorizado = 2,
}
