using CaeManager.Domain.Common;

namespace CaeManager.Domain.BandejaSalida;

/// <summary>
/// Un evento de dominio en la bandeja de salida transaccional (outbox) de su Tenant propietario: el hecho se escribe en la
/// misma transacción que el cambio de dominio que lo produce, y un despachador de fondo lo entrega después a sus
/// suscriptores (IN-41, plan Inbound § 3.1; diseño REC-022, § 5.1).
///
/// <para>
/// <b>Entrega al menos una vez.</b> Un evento reclamado cuyo proceso muere vuelve a estar disponible al vencer su reclamo.
/// La idempotencia del efecto la da <see cref="ProcesamientoEventoBandejaSalida"/>, que cada suscriptor escribe en la misma
/// transacción que su efecto.
/// </para>
///
/// <para>
/// <b>El payload lleva referencias, nunca datos personales</b> (identificadores de agregado, fechas, códigos de catálogo):
/// así la fila no es un almacén paralelo de datos que haya que purgar. <see cref="ClaveIdempotencia"/> es obligatoria y no
/// vacía: con una clave nulable el índice único no impediría nada, porque PostgreSQL trata los NULL como distintos.
/// </para>
///
/// <para>
/// <b>Sin orden garantizado.</b> No hay secuencia: una global revelaría el volumen de eventos de los demás Tenants y, al
/// asignarse al insertar y no al confirmar, tampoco daría el orden de confirmación. El despacho sigue
/// (<see cref="SiguienteIntentoEnUtc"/>, <see cref="OcurridoEnUtc"/>, Id) sin prometer orden; una reacción que necesite
/// orden lo toma del estado de su agregado, no del orden de llegada.
/// </para>
///
/// <para>
/// <b>Ciclo.</b> <see cref="Registrar"/> lo deja <see cref="EstadoEventoBandejaSalida.Pendiente"/>. El despachador lo
/// reclama con un plazo (<see cref="Reclamar"/>), y al terminar lo marca <see cref="EstadoEventoBandejaSalida.Despachado"/>
/// o anota el fallo (<see cref="RegistrarFallo"/>): espera exponencial con techo y, al agotar <see cref="MaximoIntentos"/>,
/// <see cref="EstadoEventoBandejaSalida.Fallido"/>, que se queda en la tabla como evidencia (diseño REC-022, § 5.5). Si
/// ningún suscriptor atiende su tipo, se aplaza sin gastar intento (<see cref="AplazarPorFaltaDeSuscriptor"/>). Solo
/// cambian las columnas del despacho: son las únicas que el runtime puede actualizar.
/// </para>
/// </summary>
public class EventoBandejaSalida : EntidadConTenant
{
    public const int LongitudMaximaTipo = 120;
    public const int LongitudMaximaClaveIdempotencia = 200;
    public const int LongitudMaximaUltimoError = 500;

    /// <summary>Como <c>EventoWebhook</c>: al quinto fallo, Fallido.</summary>
    public const int MaximoIntentos = 5;

    /// <summary>Espera tras el primer fallo; se dobla en cada uno (2, 4, 8, 16 minutos), como la cola del estado materializado.</summary>
    public static readonly TimeSpan EsperaBaseTrasFallo = TimeSpan.FromMinutes(2);

    /// <summary>Techo de la espera entre intentos.</summary>
    public static readonly TimeSpan EsperaMaximaTrasFallo = TimeSpan.FromHours(1);

    /// <summary>
    /// Antigüedad a partir de la cual un evento ya aplazado por falta de suscriptor pasa a Fallido. Holgado frente a un relevo
    /// entre versiones y a una vuelta atrás seguida de otro despliegue.
    /// </summary>
    public static readonly TimeSpan PlazoMaximoSinSuscriptor = TimeSpan.FromDays(7);

    /// <summary>
    /// Clasificación en <see cref="UltimoError"/> de un evento cuyo tipo no atiende ningún suscriptor. Identifica a los
    /// aplazados: el reclamo los deja detrás de los demás.
    /// </summary>
    public const string SinSuscriptor = "Sin suscriptor que atienda el tipo";

    /// <summary>Nombre estable del hecho, con su módulo (p. ej. <c>Inbound.DocumentoValidado</c>).</summary>
    public string Tipo { get; private set; } = null!;

    /// <summary>Versión del esquema del <see cref="Payload"/> para este <see cref="Tipo"/>; empieza en 1.</summary>
    public short VersionEsquema { get; private set; }

    /// <summary>El agregado que produjo el hecho.</summary>
    public Guid AgregadoId { get; private set; }

    /// <summary>JSON con referencias, sin datos personales.</summary>
    public string Payload { get; private set; } = null!;

    /// <summary>Determinista por tipo: dos registros del mismo hecho chocan en el índice único.</summary>
    public string ClaveIdempotencia { get; private set; } = null!;

    public DateTime OcurridoEnUtc { get; private set; }

    public EstadoEventoBandejaSalida Estado { get; private set; }

    public int Intentos { get; private set; }

    /// <summary>A partir de cuándo puede reclamarse (el alta, o el final de la espera tras un fallo).</summary>
    public DateTime SiguienteIntentoEnUtc { get; private set; }

    /// <summary>Hasta cuándo lo tiene reclamado un despachador; vencido, otro puede reclamarlo.</summary>
    public DateTime? ReclamadoHastaUtc { get; private set; }

    public DateTime? DespachadoEnUtc { get; private set; }

    /// <summary>
    /// Clasificación estable del último fallo, sin datos: quién falló y con qué tipo de excepción (p. ej.
    /// <c>Suscriptor Inbound.X: InvalidOperationException</c>). Nunca el mensaje de la excepción, que puede llevar datos
    /// del hecho o de terceros: el detalle va al log, no a la fila.
    /// </summary>
    public string? UltimoError { get; private set; }

    private EventoBandejaSalida()
    {
        // Requerido por EF Core.
    }

    /// <summary>
    /// Registra un hecho. Las validaciones espejan los CHECK de la tabla, para que un hecho mal formado falle aquí, con su
    /// motivo, y no como una violación de restricción al guardar la transacción del comando. El
    /// <see cref="EntidadConTenant.TenantId"/> lo sella el interceptor al guardar, como en toda entidad del Tenant.
    /// </summary>
    public static EventoBandejaSalida Registrar(
        string tipo, short versionEsquema, Guid agregadoId, string payload, string claveIdempotencia, DateTime ocurridoEnUtc)
    {
        ExigirTexto(tipo, LongitudMaximaTipo, nameof(tipo));
        ExigirTexto(claveIdempotencia, LongitudMaximaClaveIdempotencia, nameof(claveIdempotencia));
        if (versionEsquema <= 0)
            throw new ArgumentOutOfRangeException(nameof(versionEsquema), "La versión del esquema empieza en 1.");
        if (agregadoId == Guid.Empty)
            throw new ArgumentException("Un hecho nombra el agregado que lo produjo.", nameof(agregadoId));
        if (!EsObjetoJson(payload))
            throw new ArgumentException("El payload es un objeto JSON con referencias.", nameof(payload));

        return new EventoBandejaSalida
        {
            Tipo = tipo,
            VersionEsquema = versionEsquema,
            AgregadoId = agregadoId,
            Payload = payload,
            ClaveIdempotencia = claveIdempotencia,
            OcurridoEnUtc = ocurridoEnUtc,
            Estado = EstadoEventoBandejaSalida.Pendiente,
            SiguienteIntentoEnUtc = ocurridoEnUtc,
        };
    }

    /// <summary>Pendiente, sin espera por delante y sin un reclamo vigente de otro despachador.</summary>
    public bool EsReclamableEn(DateTime ahoraUtc) =>
        Estado == EstadoEventoBandejaSalida.Pendiente
        && SiguienteIntentoEnUtc <= ahoraUtc
        && (ReclamadoHastaUtc is null || ReclamadoHastaUtc <= ahoraUtc);

    /// <summary>
    /// Lo reserva para un despachador hasta <paramref name="ahoraUtc"/> + <paramref name="plazo"/>. Si el proceso muere con
    /// el evento reclamado, al vencer el plazo otro lo vuelve a reclamar: la entrega es al menos una vez.
    /// </summary>
    public void Reclamar(DateTime ahoraUtc, TimeSpan plazo)
    {
        if (plazo <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(plazo), "El reclamo necesita un plazo positivo.");
        if (!EsReclamableEn(ahoraUtc))
            throw new InvalidOperationException($"El evento en estado {Estado} no se puede reclamar ahora.");

        ReclamadoHastaUtc = ahoraUtc + plazo;
    }

    /// <summary>Todos sus suscriptores, al menos uno, lo procesaron. Solo desde Pendiente.</summary>
    public void MarcarDespachado(DateTime ahoraUtc)
    {
        ExigirPendiente("despachar");
        Estado = EstadoEventoBandejaSalida.Despachado;
        DespachadoEnUtc = ahoraUtc;
        ReclamadoHastaUtc = null;
    }

    /// <summary>
    /// Un suscriptor falló: gasta un intento, libera el reclamo y espera
    /// <see cref="EsperaBaseTrasFallo"/> × 2^(intentos − 1), como mucho <see cref="EsperaMaximaTrasFallo"/>. Al llegar a
    /// <see cref="MaximoIntentos"/> pasa a <see cref="EstadoEventoBandejaSalida.Fallido"/>. <see cref="UltimoError"/> guarda
    /// solo la clasificación, saneada (una línea, sin caracteres de control, recortada sin partir un carácter): no hay
    /// parámetro para el mensaje de la excepción, que va al log.
    /// </summary>
    public void RegistrarFallo(string clasificacion, DateTime ahoraUtc)
    {
        if (string.IsNullOrWhiteSpace(clasificacion))
            throw new ArgumentException("Un fallo se clasifica.", nameof(clasificacion));
        ExigirPendiente("anotar un fallo en");

        Intentos++;
        ReclamadoHastaUtc = null;
        UltimoError = Sanear(clasificacion);

        if (Intentos >= MaximoIntentos)
        {
            Estado = EstadoEventoBandejaSalida.Fallido;
            return;
        }

        var espera = EsperaBaseTrasFallo * Math.Pow(2, Intentos - 1);
        SiguienteIntentoEnUtc = ahoraUtc + (espera < EsperaMaximaTrasFallo ? espera : EsperaMaximaTrasFallo);
    }

    /// <summary>Su último despacho no encontró ningún suscriptor que atienda su tipo.</summary>
    public bool AplazadoSinSuscriptor => UltimoError == SinSuscriptor;

    /// <summary>
    /// Ningún suscriptor atiende su tipo; en un relevo entre versiones puede atenderlo la otra. Libera el reclamo y espera sin
    /// gastar intento: tanto como su antigüedad, entre <see cref="EsperaBaseTrasFallo"/> y <see cref="EsperaMaximaTrasFallo"/>,
    /// así que la espera se dobla sin guardar un contador. Con <see cref="PlazoMaximoSinSuscriptor"/> cumplido pasa a
    /// <see cref="EstadoEventoBandejaSalida.Fallido"/>, pero nunca en su primer aplazamiento: tras una parada larga, un evento
    /// antiguo tiene al menos una espera por delante. Nunca queda Despachado.
    /// </summary>
    public void AplazarPorFaltaDeSuscriptor(DateTime ahoraUtc)
    {
        ExigirPendiente("aplazar");

        var antiguedad = ahoraUtc - OcurridoEnUtc;
        var agotado = AplazadoSinSuscriptor && antiguedad >= PlazoMaximoSinSuscriptor;
        ReclamadoHastaUtc = null;
        UltimoError = SinSuscriptor;

        if (agotado)
        {
            Estado = EstadoEventoBandejaSalida.Fallido;
            return;
        }

        var espera = antiguedad < EsperaBaseTrasFallo ? EsperaBaseTrasFallo
            : antiguedad > EsperaMaximaTrasFallo ? EsperaMaximaTrasFallo
            : antiguedad;
        SiguienteIntentoEnUtc = ahoraUtc + espera;
    }

    private void ExigirPendiente(string accion)
    {
        if (Estado != EstadoEventoBandejaSalida.Pendiente)
            throw new InvalidOperationException($"No se puede {accion} un evento en estado {Estado}.");
    }

    private static void ExigirTexto(string valor, int longitudMaxima, string parametro)
    {
        if (string.IsNullOrWhiteSpace(valor))
            throw new ArgumentException("No puede estar vacío.", parametro);
        if (valor.Length > longitudMaxima)
            throw new ArgumentException($"Como mucho {longitudMaxima} caracteres.", parametro);
    }

    private static bool EsObjetoJson(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        try
        {
            using var documento = System.Text.Json.JsonDocument.Parse(payload);
            return documento.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string Sanear(string texto)
    {
        var limpio = new System.Text.StringBuilder(Math.Min(texto.Length, LongitudMaximaUltimoError));
        var espacioPrevio = false;
        foreach (var caracter in texto)
        {
            var esEspacio = char.IsWhiteSpace(caracter) || char.IsControl(caracter);
            if (esEspacio && espacioPrevio) continue;
            // Recorte en frontera de carácter: la mitad alta de un par surrogado no entra si su pareja ya no cabe.
            if (char.IsHighSurrogate(caracter) && limpio.Length == LongitudMaximaUltimoError - 1) break;
            limpio.Append(esEspacio ? ' ' : caracter);
            espacioPrevio = esEspacio;
            if (limpio.Length == LongitudMaximaUltimoError) break;
        }

        return limpio.ToString().Trim();
    }
}

/// <summary>Estados de un <see cref="EventoBandejaSalida"/>; se guardan como smallint con valores congelados.</summary>
public enum EstadoEventoBandejaSalida : short
{
    Pendiente = 0,
    Despachado = 1,
    Fallido = 2,
}
