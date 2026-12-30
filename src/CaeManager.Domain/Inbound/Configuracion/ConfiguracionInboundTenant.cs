using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.Configuracion;

/// <summary>
/// Las diez cadenas de reacción de Inbound (plan de backend Inbound § 3.2, C-1 a C-10). El valor es el número de la cadena
/// en ese plan, y su código en el historial es «C-n» (<see cref="CambioConfiguracionInbound.CodigoDe(CadenaInbound)"/>).
/// </summary>
public enum CadenaInbound
{
    /// <summary>C-1: un documento caduca.</summary>
    DocumentoCaducado = 1,

    /// <summary>C-2: se finaliza el contrato de acceso.</summary>
    ContratoFinalizado = 2,

    /// <summary>C-3: nueva versión de la Información del Centro.</summary>
    NuevaVersionInformacionCentro = 3,

    /// <summary>C-4: alta de un Trabajador, vehículo o máquina.</summary>
    AltaDeSujeto = 4,

    /// <summary>C-5: accidente o paralización.</summary>
    AccidenteOParalizacion = 5,

    /// <summary>C-6: se abre un permiso de trabajo.</summary>
    PermisoDeTrabajoAbierto = 6,

    /// <summary>C-7: cambia la actividad o el Centro de una Empresa contratista.</summary>
    CambioDeActividadOCentro = 7,

    /// <summary>C-8: un requisito marcado «bloquea pago» está incumplido.</summary>
    RequisitoQueBloqueaPagoIncumplido = 8,

    /// <summary>C-9: se rompe el SLA de validación o la cola crece.</summary>
    SlaDeValidacionRoto = 9,

    /// <summary>C-10: cierre del día.</summary>
    CierreDelDia = 10,
}

/// <summary>El interruptor de una cadena (plan de backend Inbound § 3.3): apagada, solo proponer o activa.</summary>
public enum ModoCadena
{
    Apagada,
    SoloProponer,
    Activa,
}

/// <summary>
/// Cómo entra la Relación Empresarial que un Tenant TEC crea por CIF (IN-01; DECISION_LOG 2026-11-24, subdecisión 1):
/// con aceptación del Tenant TCE o activa al crearla.
/// </summary>
public enum ModoAltaPorCif
{
    ConAceptacion,
    Automatica,
}

/// <summary>Cómo tramita el Tenant TCE una petición de subcontratación de un Tenant TEC (Q-25).</summary>
public enum ModoAltaSubcontratacion
{
    RequiereConfirmacion,
    Directa,
}

/// <summary>
/// Configuración de Inbound de un Tenant TCE (IN-40a): un solo agregado, versionado y con historial de cada cambio. Una por
/// Tenant TCE (índice único en <c>TenantId</c>), que es su Tenant propietario.
///
/// <para>
/// Incluye los interruptores C-1 a C-10, el alta por CIF (IN-01) y el alta de Empresas subcontratadas (Q-25). El SLA
/// de validación (IN-15), el modo de devolución automática por IA (CA-11) y las reglas de aviso (CA-19, B-31) no entran
/// hasta que se fijen sus valores; el efecto por requisito (IN-06) vive en el requisito, no aquí.
/// </para>
///
/// <para>
/// <b>Por omisión, el comportamiento de hoy.</b> Ninguna cadena existe todavía como reacción encadenada (llegan con la
/// bandeja de salida, IN-41), así que todas nacen <see cref="ModoCadena.Apagada"/>; el alta por CIF nace
/// <see cref="ModoAltaPorCif.ConAceptacion"/> (DECISION_LOG 2026-11-24). Sin fila guardada valen estos mismos valores
/// (<see cref="PorOmision"/>). Esta clase no gobierna nada por sí sola: qué parte de cada cadena obedece a su interruptor
/// lo fija el incremento que construya la cadena.
/// </para>
///
/// <para>
/// <b>Versión e historial.</b> Cada cambio efectivo de un ajuste sube <see cref="NumeroVersion"/> en uno y deja una fila
/// de <see cref="CambioConfiguracionInbound"/> con la versión anterior y la nueva, el ajuste, el valor anterior y el nuevo,
/// quién y cuándo. Poner el valor que ya tenía no cambia nada: ni versión ni historial. Una fila guardada tiene siempre
/// versión 1 o más: existe porque hubo un cambio. La concurrencia entre dos editores la resuelve <see cref="EntidadBase.Version"/>
/// y, en la base, el índice único de la versión nueva del historial.
/// </para>
/// </summary>
public class ConfiguracionInboundTenant : EntidadBase
{
    public const ModoCadena ModoCadenaPorOmision = ModoCadena.Apagada;
    public const ModoAltaPorCif AltaPorCifPorOmision = ModoAltaPorCif.ConAceptacion;
    public const ModoAltaSubcontratacion AltaSubcontratacionPorOmision = ModoAltaSubcontratacion.RequiereConfirmacion;

    private readonly List<CambioConfiguracionInbound> _historial = [];
    // Conjunto explícito por Cliente empresarial del Tenant propietario. Sin fila o sin miembro, queda apagada.
    private Guid[] _revalidacionIdentidad = [];

    /// <summary>La exportación del Tenant propietario recibe una copia de los identificadores de los Clientes empresariales activos para este ajuste.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid[] RevalidacionIdentidad => [.. _revalidacionIdentidad];

    public bool RevalidaAlCambiarIdentidad(Guid clienteEmpresarialId) =>
        _revalidacionIdentidad.Contains(clienteEmpresarialId);

    public bool CambiarRevalidacionIdentidad(Guid clienteEmpresarialId, bool activar, Guid usuarioId, DateTime ahoraUtc)
    {
        if (clienteEmpresarialId == Guid.Empty)
            throw new ArgumentException("Falta la Empresa del contrato.", nameof(clienteEmpresarialId));
        ExigirUsuario(usuarioId);
        ExigirUtc(ahoraUtc);
        if (RevalidaAlCambiarIdentidad(clienteEmpresarialId) == activar)
            return false;

        var cambio = new CambioConfiguracionInbound(Id, NumeroVersion, checked(NumeroVersion + 1),
            CambioConfiguracionInbound.CodigoRevalidacionIdentidad, activar ? "Apagada" : "Activa",
            activar ? "Activa" : "Apagada", usuarioId, ahoraUtc, clienteEmpresarialId);
        _revalidacionIdentidad = activar
            ? [.. _revalidacionIdentidad, clienteEmpresarialId]
            : [.. _revalidacionIdentidad.Where(id => id != clienteEmpresarialId)];
        Registrar(cambio);
        return true;
    }

    /// <summary>Se calcula al guardar el cambio, con la política vigente de cada contrato afectado.</summary>
    public (bool InvalidarCarne, bool RevalidarTodo) EfectosCambioIdentidad(
        Guid clienteEmpresarialId, string anterior, string nuevo)
    {
        var cambio = ValidadorIdentificacion.Normalizar(anterior) != ValidadorIdentificacion.Normalizar(nuevo);
        return (cambio, cambio && RevalidaAlCambiarIdentidad(clienteEmpresarialId));
    }

    /// <summary>0 sin cambios (la de <see cref="PorOmision"/>); sube en uno con cada cambio efectivo.</summary>
    public int NumeroVersion { get; private set; }

    public ModoCadena ModoDocumentoCaducado { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoContratoFinalizado { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoNuevaVersionInformacionCentro { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoAltaDeSujeto { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoAccidenteOParalizacion { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoPermisoDeTrabajoAbierto { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoCambioDeActividadOCentro { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoRequisitoQueBloqueaPagoIncumplido { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoSlaDeValidacionRoto { get; private set; } = ModoCadenaPorOmision;
    public ModoCadena ModoCierreDelDia { get; private set; } = ModoCadenaPorOmision;

    public ModoAltaPorCif AltaPorCif { get; private set; } = AltaPorCifPorOmision;
    public ModoAltaSubcontratacion AltaSubcontratacion { get; private set; } = AltaSubcontratacionPorOmision;

    /// <summary>Preferencia del Tenant TCE para entradas y salidas. Sin configurar por omisión. No habilita purgas.</summary>
    public int? PlazoRegistrosAccesoDias { get; private set; }

    /// <summary>
    /// Los cambios hechos en esta instancia, solo inserción. No lo carga el repositorio: el historial completo se lee de su
    /// tabla. Lo que vale como versión vigente es <see cref="NumeroVersion"/>.
    /// </summary>
    public IReadOnlyList<CambioConfiguracionInbound> Historial => _historial.AsReadOnly();

    private ConfiguracionInboundTenant()
    {
    }

    /// <summary>
    /// La que vale mientras el Tenant TCE no ha cambiado nada, con versión 0. Es también el punto de partida del primer
    /// cambio: tras él, se da de alta.
    /// </summary>
    public static ConfiguracionInboundTenant PorOmision() => new();

    public ModoCadena ModoDe(CadenaInbound cadena) => cadena switch
    {
        CadenaInbound.DocumentoCaducado => ModoDocumentoCaducado,
        CadenaInbound.ContratoFinalizado => ModoContratoFinalizado,
        CadenaInbound.NuevaVersionInformacionCentro => ModoNuevaVersionInformacionCentro,
        CadenaInbound.AltaDeSujeto => ModoAltaDeSujeto,
        CadenaInbound.AccidenteOParalizacion => ModoAccidenteOParalizacion,
        CadenaInbound.PermisoDeTrabajoAbierto => ModoPermisoDeTrabajoAbierto,
        CadenaInbound.CambioDeActividadOCentro => ModoCambioDeActividadOCentro,
        CadenaInbound.RequisitoQueBloqueaPagoIncumplido => ModoRequisitoQueBloqueaPagoIncumplido,
        CadenaInbound.SlaDeValidacionRoto => ModoSlaDeValidacionRoto,
        CadenaInbound.CierreDelDia => ModoCierreDelDia,
        _ => throw new ArgumentOutOfRangeException(nameof(cadena), cadena, "Cadena de Inbound desconocida."),
    };

    /// <summary>
    /// Pone el interruptor de una cadena. Devuelve si hubo cambio: con el mismo modo no sube la versión ni deja historial.
    /// </summary>
    public bool CambiarModo(CadenaInbound cadena, ModoCadena modo, Guid usuarioId, DateTime ahoraUtc)
    {
        if (!Enum.IsDefined(modo))
            throw new ArgumentOutOfRangeException(nameof(modo), modo, "Modo de cadena desconocido.");
        ExigirUsuario(usuarioId);
        ExigirUtc(ahoraUtc);

        var anterior = ModoDe(cadena);
        if (anterior == modo)
            return false;

        var cambio = PrepararCambio(CambioConfiguracionInbound.CodigoDe(cadena), anterior.ToString(), modo.ToString(), usuarioId, ahoraUtc);
        switch (cadena)
        {
            case CadenaInbound.DocumentoCaducado: ModoDocumentoCaducado = modo; break;
            case CadenaInbound.ContratoFinalizado: ModoContratoFinalizado = modo; break;
            case CadenaInbound.NuevaVersionInformacionCentro: ModoNuevaVersionInformacionCentro = modo; break;
            case CadenaInbound.AltaDeSujeto: ModoAltaDeSujeto = modo; break;
            case CadenaInbound.AccidenteOParalizacion: ModoAccidenteOParalizacion = modo; break;
            case CadenaInbound.PermisoDeTrabajoAbierto: ModoPermisoDeTrabajoAbierto = modo; break;
            case CadenaInbound.CambioDeActividadOCentro: ModoCambioDeActividadOCentro = modo; break;
            case CadenaInbound.RequisitoQueBloqueaPagoIncumplido: ModoRequisitoQueBloqueaPagoIncumplido = modo; break;
            case CadenaInbound.SlaDeValidacionRoto: ModoSlaDeValidacionRoto = modo; break;
            case CadenaInbound.CierreDelDia: ModoCierreDelDia = modo; break;
            default: throw new ArgumentOutOfRangeException(nameof(cadena), cadena, "Cadena de Inbound sin columna.");
        }

        Registrar(cambio);
        return true;
    }

    /// <summary>
    /// Pone el modo de alta por CIF. Devuelve si hubo cambio: con el mismo modo no sube la versión ni deja historial.
    /// </summary>
    public bool CambiarAltaPorCif(ModoAltaPorCif modo, Guid usuarioId, DateTime ahoraUtc)
    {
        if (!Enum.IsDefined(modo))
            throw new ArgumentOutOfRangeException(nameof(modo), modo, "Modo de alta por CIF desconocido.");
        ExigirUsuario(usuarioId);
        ExigirUtc(ahoraUtc);

        var anterior = AltaPorCif;
        if (anterior == modo)
            return false;

        var cambio = PrepararCambio(CambioConfiguracionInbound.CodigoAltaPorCif, anterior.ToString(), modo.ToString(), usuarioId, ahoraUtc);
        AltaPorCif = modo;
        Registrar(cambio);
        return true;
    }

    public bool CambiarAltaSubcontratacion(ModoAltaSubcontratacion modo, Guid usuarioId, DateTime ahoraUtc)
    {
        if (!Enum.IsDefined(modo))
            throw new ArgumentOutOfRangeException(nameof(modo), modo, "Modo de alta de Empresas subcontratadas desconocido.");
        ExigirUsuario(usuarioId);
        ExigirUtc(ahoraUtc);
        if (AltaSubcontratacion == modo)
            return false;
        var cambio = PrepararCambio(CambioConfiguracionInbound.CodigoAltaSubcontratacion,
            AltaSubcontratacion.ToString(), modo.ToString(), usuarioId, ahoraUtc);
        AltaSubcontratacion = modo;
        Registrar(cambio);
        return true;
    }

    public bool CambiarPlazoRegistrosAcceso(int? dias, Guid usuarioId, DateTime ahoraUtc)
    {
        if (dias is <= 0)
            throw new ArgumentOutOfRangeException(nameof(dias));
        ExigirUsuario(usuarioId);
        ExigirUtc(ahoraUtc);
        if (PlazoRegistrosAccesoDias == dias)
            return false;
        var cambio = PrepararCambio(CambioConfiguracionInbound.CodigoPlazoRegistrosAcceso,
            Valor(PlazoRegistrosAccesoDias), Valor(dias), usuarioId, ahoraUtc);
        PlazoRegistrosAccesoDias = dias;
        Registrar(cambio);
        return true;

        static string Valor(int? valor) => valor?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "SinConfigurar";
    }

    private static void ExigirUtc(DateTime ahoraUtc)
    {
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante del cambio va en UTC.", nameof(ahoraUtc));
    }

    private static void ExigirUsuario(Guid usuarioId)
    {
        if (usuarioId == Guid.Empty)
            throw new InvalidOperationException("Falta el usuario que cambia la configuración de Inbound.");
    }

    private CambioConfiguracionInbound PrepararCambio(
        string ajuste, string valorAnterior, string valorNuevo, Guid usuarioId, DateTime ahoraUtc) =>
        new(Id, NumeroVersion, checked(NumeroVersion + 1), ajuste, valorAnterior, valorNuevo, usuarioId, ahoraUtc);

    private void Registrar(CambioConfiguracionInbound cambio)
    {
        NumeroVersion = cambio.VersionNueva;
        _historial.Add(cambio);
    }
}
