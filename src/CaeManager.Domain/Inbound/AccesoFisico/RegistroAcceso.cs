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
/// (<c>CK_RegistrosAcceso_TipoValido</c> no incluye el valor) hasta que AF-10 lo decida en su propia migración.
/// </para>
///
/// <para>
/// <b>No hay salida sin entrada abierta.</b> Una salida solo nace de <see cref="RegistrarSalida"/>, que recibe la última fila
/// del Trabajador en el Centro y exige que sea una entrada; el lugar lo toma de esa entrada. D-4 dispensa a la salida del
/// veredicto (se admite aunque el Trabajador ya no esté autorizado), no de la entrada. Buscar esa última fila lo hace el
/// comando de AF-06b, porque necesita leer otras filas.
/// </para>
/// </summary>
public class RegistroAcceso : EntidadConTenant, CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria,
    CaeManager.Domain.Auditoria.IAccionAuditoriaAlta
{
    // El nombre del Trabajador (de otro Tenant) no llega en claro al historial de auditoría, como en CredencialAcceso.
    IReadOnlyCollection<string> CaeManager.Domain.Auditoria.IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(SujetoNombre)];

    // La fila es solo inserción: su único guardado es el alta, y la acción sale del tipo. Un tipo sin acción propia (el
    // cierre automático de AF-10, que esta entidad aún no crea) deja el «Creado» genérico.
    string? CaeManager.Domain.Auditoria.IAccionAuditoriaAlta.AccionAuditoriaAlta => Tipo switch
    {
        TipoRegistroAcceso.Entrada => CaeManager.Domain.Auditoria.RegistroAuditoria.AccionEntradaRegistrada,
        TipoRegistroAcceso.Rectificacion => CaeManager.Domain.Auditoria.RegistroAuditoria.AccionEntradaRectificada,
        TipoRegistroAcceso.Salida => CaeManager.Domain.Auditoria.RegistroAuditoria.AccionSalidaRegistrada,
        _ => null,
    };

    public const int LongitudMaximaSujetoNombre = CredencialAcceso.LongitudMaximaSujetoNombre;

    public Guid CentroId { get; private set; }
    public Guid ContratoAccesoId { get; private set; }
    public Guid EmpresaContratistaId { get; private set; }

    /// <summary>
    /// La participación de <see cref="EmpresaContratistaId"/> en <see cref="ContratoAccesoId"/> que ampara el registro (IN-44,
    /// parte 2b2). Desde la parte 2c2 la escribe el dominio: la entrada lleva la participación vigente del Tenant TEC de la
    /// credencial que dio el veredicto (<see cref="LugarRegistroAcceso"/>), y la salida copia la de su entrada abierta, aunque
    /// esa participación ya esté retirada (D-4: la salida se registra siempre, en el lugar de la entrada). Si llega null
    /// (la ranura anterior del relevo azul/verde, o un llamante que no la pasa), la pone la
    /// base al insertar (disparador <c>TR_RegistrosAcceso_Participacion</c>), con la participación no anulada de esa Empresa
    /// contratista en el contrato que ya había empezado el día de negocio del registro: la activa o, si ya salió, la más
    /// reciente; si ninguna había empezado, la activa no eliminada y, si no, la más reciente; en ese caso aquí queda null
    /// hasta recargar la fila. La FK compuesta obliga a que sea una participación de ese contrato y de esa Empresa
    /// contratista, el disparador rechaza una anulada y un CHECK exige que la fila guardada tenga una. Residual declarado: con
    /// una participación escrita, la base no comprueba que sea la del Tenant TEC del Trabajador (<see cref="TenantOrigenId"/>)
    /// ni que esté vigente el día del registro; eso lo garantiza solo quien registra (<c>RegistradorAcceso</c>, el único que
    /// construye el lugar de una entrada).
    /// </summary>
    public Guid? ParticipacionContratoAccesoId { get; private set; }

    public Guid CredencialId { get; private set; }
    public Guid TenantOrigenId { get; private set; }
    public Guid TrabajadorOrigenId { get; private set; }
    public string SujetoNombre { get; private set; } = string.Empty;

    public TipoRegistroAcceso Tipo { get; private set; }
    public Guid? EntradaRectificadaId { get; private set; }

    /// <summary>La entrada se conserva. La hora de esta fila es la de la rectificación, nunca una hora de salida.</summary>
    public static RegistroAcceso Rectificar(RegistroAcceso entrada, DateTime ahoraUtc, Guid usuarioId, Guid clave)
    {
        if (!EsEntradaAbierta(entrada))
            throw new InvalidOperationException("Solo se rectifica una entrada abierta.");
        var registro = Crear(TipoRegistroAcceso.Rectificacion, MedioRegistroAcceso.Manual,
            new LugarRegistroAcceso(entrada.CentroId, entrada.ContratoAccesoId, entrada.EmpresaContratistaId, entrada.ParticipacionContratoAccesoId),
            new Sujeto(entrada.CredencialId, entrada.TenantOrigenId, entrada.TrabajadorOrigenId, entrada.SujetoNombre),
            VeredictoRegistroAcceso.NoAutorizado, ahoraUtc, ahoraUtc, usuarioId, null, clave, null);
        registro.EntradaRectificadaId = entrada.Id;
        return registro;
    }

    public MedioRegistroAcceso Medio { get; private set; }

    /// <summary>Lo que decía la evaluación cuando se registró; no se recalcula después.</summary>
    public VeredictoRegistroAcceso VeredictoAlRegistrar { get; private set; }

    /// <summary>Hora efectiva que ordena la bitácora. La salida nunca es anterior a su entrada.</summary>
    public DateTime OcurridoEnUtc { get; private set; }

    /// <summary>Se ajustó la hora efectiva para que el movimiento siguiera al anterior. Se conserva la hora de registro.</summary>
    public bool HoraCorregida { get; private set; }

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
    public sealed record LugarRegistroAcceso(
        Guid CentroId, Guid ContratoAccesoId, Guid EmpresaContratistaId, Guid? ParticipacionContratoAccesoId = null);

    /// <summary>Quién entra o sale: la credencial leída y la instantánea de su sujeto en el Tenant TEC.</summary>
    public sealed record Sujeto(Guid CredencialId, Guid TenantOrigenId, Guid TrabajadorOrigenId, string Nombre);

    /// <summary>
    /// Registro bajo el cerrojo del Trabajador en el Centro. El reloj del servidor puede retroceder o repetir un instante.
    /// La hora efectiva ordena los movimientos incluso si hay dos entradas seguidas. Si la última fila quedó con una hora
    /// futura, los movimientos siguientes van detrás de ella hasta que el reloj la alcance; RegistradoEnUtc guarda la hora real.
    /// </summary>
    public static RegistroAcceso RegistrarEnPorteria(
        RegistroAcceso? ultimo, TipoRegistroAcceso tipo, MedioRegistroAcceso medio, LugarRegistroAcceso? lugarEntrada,
        Sujeto sujeto, VeredictoRegistroAcceso veredicto, DateTime ahoraUtc, Guid usuarioId, Guid claveIdempotencia,
        DateTime? fechaDatosInstantaneaUtc)
    {
        var registro = tipo == TipoRegistroAcceso.Salida
            ? RegistrarSalida(ultimo, medio, sujeto, veredicto, ahoraUtc, ahoraUtc, usuarioId, null, claveIdempotencia, fechaDatosInstantaneaUtc)
            : Registrar(tipo, medio, lugarEntrada ?? throw new ArgumentNullException(nameof(lugarEntrada)), sujeto,
                veredicto, ahoraUtc, ahoraUtc, usuarioId, null, claveIdempotencia, fechaDatosInstantaneaUtc);

        // Una salida corregida ya desempata frente a una entrada sin corregir (B-2). En los demás empates
        // avanzamos un microsegundo completo: PostgreSQL descarta las fracciones y el Id no indica el orden de llegada.
        const long precision = TimeSpan.TicksPerMicrosecond;
        if (ultimo is not null && registro.OcurridoEnUtc.Ticks / precision <= ultimo.OcurridoEnUtc.Ticks / precision
            && !(registro.HoraCorregida && !ultimo.HoraCorregida))
        {
            registro.OcurridoEnUtc = ultimo.OcurridoEnUtc.AddTicks(precision - ultimo.OcurridoEnUtc.Ticks % precision);
            registro.HoraCorregida = true;
        }
        return registro;
    }

    /// <summary>Una entrada. La salida va por <see cref="RegistrarSalida"/>, que exige la entrada abierta.</summary>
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
        if (tipo == TipoRegistroAcceso.Rectificacion)
            throw new ArgumentException("La rectificación necesita la entrada original.", nameof(tipo));
        if (tipo == TipoRegistroAcceso.Salida)
            throw new ArgumentException("Una salida se registra con RegistrarSalida, sobre la entrada abierta.", nameof(tipo));
        return Crear(tipo, medio, lugar, sujeto, veredictoAlRegistrar, ocurridoEnUtc, registradoEnUtc, registradoPorUsuarioId,
            puntoDeAccesoId, claveIdempotencia, fechaDatosInstantaneaUtc);
    }

    /// <summary>Si la última fila del Trabajador en el Centro deja una entrada abierta.</summary>
    public static bool EsEntradaAbierta(RegistroAcceso? ultimoDelTrabajadorEnElCentro) =>
        ultimoDelTrabajadorEnElCentro is { Tipo: TipoRegistroAcceso.Entrada };

    /// <summary>
    /// La salida con una credencial que no vale para entrar (revocada, en estado Caducada, serie antigua o token caducado; DI-4
    /// y la decisión del 2026-11-25) exige, además, que la entrada abierta se registrara con esa misma credencial; la de otra
    /// credencial del mismo Trabajador no basta.
    /// </summary>
    public static bool EsEntradaAbiertaDeLaCredencial(RegistroAcceso? ultimoDelTrabajadorEnElCentro, Guid credencialId) =>
        EsEntradaAbierta(ultimoDelTrabajadorEnElCentro) && ultimoDelTrabajadorEnElCentro!.CredencialId == credencialId;

    /// <summary>
    /// La salida de un Trabajador con la entrada abierta en el Centro: <paramref name="ultimoDelTrabajadorEnElCentro"/> tiene que
    /// ser su última fila allí y una entrada, del mismo Trabajador del mismo Tenant TEC. El lugar (Centro, contrato de acceso y
    /// Empresa contratista) es el de esa entrada; el veredicto, el del momento de salir, que puede ser No autorizado (D-4).
    /// Si la hora recibida es anterior a la de la entrada, la salida toma la hora de esta y queda con <see cref="HoraCorregida"/>
    /// (B-2). En portería, <see cref="RegistrarEnPorteria"/> resuelve también el empate si la entrada ya estaba corregida.
    /// </summary>
    public static RegistroAcceso RegistrarSalida(
        RegistroAcceso? ultimoDelTrabajadorEnElCentro,
        MedioRegistroAcceso medio,
        Sujeto sujeto,
        VeredictoRegistroAcceso veredictoAlRegistrar,
        DateTime ocurridoEnUtc,
        DateTime registradoEnUtc,
        Guid? registradoPorUsuarioId,
        Guid? puntoDeAccesoId,
        Guid claveIdempotencia,
        DateTime? fechaDatosInstantaneaUtc = null)
    {
        ArgumentNullException.ThrowIfNull(sujeto);
        if (!EsEntradaAbierta(ultimoDelTrabajadorEnElCentro))
            throw new InvalidOperationException("No hay salida sin una entrada abierta del Trabajador en el Centro.");
        var entrada = ultimoDelTrabajadorEnElCentro!;
        if (sujeto.TenantOrigenId != entrada.TenantOrigenId || sujeto.TrabajadorOrigenId != entrada.TrabajadorOrigenId)
            throw new ArgumentException("La salida es del mismo Trabajador, del mismo Tenant TEC, que la entrada abierta.", nameof(sujeto));

        var salida = Crear(TipoRegistroAcceso.Salida, medio,
            new LugarRegistroAcceso(
                entrada.CentroId, entrada.ContratoAccesoId, entrada.EmpresaContratistaId, entrada.ParticipacionContratoAccesoId), sujeto,
            veredictoAlRegistrar, ocurridoEnUtc, registradoEnUtc, registradoPorUsuarioId, puntoDeAccesoId, claveIdempotencia,
            fechaDatosInstantaneaUtc);
        if (salida.OcurridoEnUtc < entrada.OcurridoEnUtc)
        {
            salida.OcurridoEnUtc = entrada.OcurridoEnUtc;
            salida.HoraCorregida = true;
        }
        return salida;
    }

    private static RegistroAcceso Crear(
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
        DateTime? fechaDatosInstantaneaUtc)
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
        if (lugar.ParticipacionContratoAccesoId == Guid.Empty)
            throw new ArgumentException("La participación del registro no puede ser un identificador vacío.", nameof(lugar));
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

        // La base exige un único autor y, sin conexión, la fecha de los datos de la instantánea.
        // Solo el dominio exige un punto de acceso al lector de tercero y prohíbe la fecha de la instantánea con conexión.
        // shortcut: faltan los CHECK de estas dos reglas, añadirlos con AF-13a
        if (medio == MedioRegistroAcceso.LectorTercero && puntoDeAccesoId is null)
            throw new ArgumentException("Un lector de tercero registra con su punto de acceso.", nameof(puntoDeAccesoId));
        if (medio == MedioRegistroAcceso.SinConexion && fechaDatosInstantaneaUtc is null)
            throw new ArgumentException(
                "Un registro sin conexión necesita la fecha de los datos de la instantánea con la que decidió.", nameof(fechaDatosInstantaneaUtc));
        if (medio != MedioRegistroAcceso.SinConexion && fechaDatosInstantaneaUtc is not null)
            throw new ArgumentException(
                "Solo un registro sin conexión lleva la fecha de los datos de una instantánea.", nameof(fechaDatosInstantaneaUtc));

        ExigirUtc(ocurridoEnUtc, nameof(ocurridoEnUtc));
        ExigirUtc(registradoEnUtc, nameof(registradoEnUtc));
        if (fechaDatosInstantaneaUtc is { } fecha)
            ExigirUtc(fecha, nameof(fechaDatosInstantaneaUtc));

        return new RegistroAcceso
        {
            CentroId = lugar.CentroId,
            ContratoAccesoId = lugar.ContratoAccesoId,
            EmpresaContratistaId = lugar.EmpresaContratistaId,
            ParticipacionContratoAccesoId = lugar.ParticipacionContratoAccesoId,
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
    Rectificacion = 3,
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

/// <summary>
/// La lectura de la bitácora que necesita la comprobación de la portería, sin ninguna vía para escribir: comprobar no escribe
/// nada (O6), y solo mira si hay una entrada abierta que la credencial puede cerrar, para ofrecer la salida y decir su hora.
/// </summary>
public interface ILectorUltimoRegistroAcceso
{
    /// <summary>Solo para cerrar con otro carné una estancia abierta. Al guardar se bloquea la ficha hasta confirmar.</summary>
    Task<bool> CoincideIdentidadDeSalidaAsync(Guid entradaId, Guid credencialId, int serie, bool bloquear, CancellationToken ct);
    /// <summary>Última fila del Trabajador de ese Tenant TEC en el Centro por hora efectiva, corrección, registro e Id.</summary>
    Task<RegistroAcceso?> UltimoDelTrabajadorEnCentroAsync(
        Guid centroId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);
}

/// <summary>
/// La bitácora del Tenant TCE activo (filtro de Tenant y RLS). Solo lee y añade: no hay ninguna vía que cambie o borre una fila.
/// Las lecturas van sin seguimiento: el contexto de la portería es el del circuito y vive mucho.
/// </summary>
public interface IRegistroAccesoRepository : ILectorUltimoRegistroAcceso
{
    Task<RegistroAcceso?> ObtenerPorClaveAsync(Guid claveIdempotencia, CancellationToken cancellationToken = default);

    /// <summary>
    /// El movimiento inmediatamente anterior a <paramref name="registro"/> del mismo Trabajador en el mismo Centro, en el orden
    /// de la bitácora. El de una salida es la entrada que cerró. Los posteriores tienen siempre una hora efectiva mayor
    /// (<see cref="RegistroAcceso.RegistrarEnPorteria"/>), así que no cambia al añadir filas.
    /// </summary>
    Task<RegistroAcceso?> AnteriorDelTrabajadorEnCentroAsync(RegistroAcceso registro, CancellationToken cancellationToken = default);

    /// <summary>
    /// Serializa, hasta el final de la transacción en curso, los registros de un mismo Trabajador en un mismo Centro: Tenant TCE,
    /// Centro, Tenant TEC y Trabajador. Sin él, dos puestos leían la misma entrada abierta y cada uno guardaba su salida. Solo
    /// vale dentro de una transacción; fuera de ella la implementación lanza, para que un uso sin transacción no pase por
    /// protegido.
    /// </summary>
    Task BloquearDelTrabajadorEnCentroAsync(
        Guid tenantTceId, Guid centroId, Guid tenantOrigenId, Guid trabajadorOrigenId, CancellationToken cancellationToken = default);

    /// <summary>Solo para la entrada, tras bloquear al usuario de portería y antes de bloquear la credencial.</summary>
    Task BloquearVigenciaDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Impide regenerar o revocar la credencial hasta el final de la transacción. Devuelve falso si la fila no es visible.
    /// La comprobación de la serie debe releer la credencial después de tomar este bloqueo compartido.
    /// </summary>
    Task<bool> BloquearCredencialAsync(Guid tenantTceId, Guid credencialId, CancellationToken cancellationToken = default);

    void Agregar(RegistroAcceso registro);

    /// <summary>
    /// Guarda lo añadido. <c>false</c> si otra fila con la misma clave de idempotencia se escribió antes (violación del índice
    /// único, 23505): el lote fallido se descarta y quien llama lee la fila ganadora. Si la base rechaza la participación del
    /// registro (la Empresa contratista no participa en el contrato, o la participación citada no es de ese contrato y esa
    /// Empresa o está anulada), descarta el lote y lanza <see cref="RegistroSinParticipacionException"/>. Si el Centro dejó
    /// de estar vigente antes de guardar una entrada, lanza <see cref="EntradaEnCentroDeBajaException"/>.
    /// </summary>
    Task<bool> GuardarAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// La base no admite el registro porque ninguna participación del contrato de acceso lo ampara (IN-44, parte 2c2). No es
/// un fallo técnico: quien registra recibe un error de dominio y no queda fila.
/// </summary>
public sealed class RegistroSinParticipacionException(Exception causa)
    : InvalidOperationException("Ninguna participación del contrato de acceso ampara el registro.", causa);

public sealed class EntradaEnCentroDeBajaException()
    : InvalidOperationException("El Centro dejó de estar vigente antes de registrar la entrada.");
