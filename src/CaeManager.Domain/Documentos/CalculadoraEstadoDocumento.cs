namespace CaeManager.Domain.Documentos;

/// <summary>
/// Calcula el estado de vigencia de un Documento. Es el corazón del producto:
/// alimenta los semáforos de tabla, los KPIs del Dashboard y las Alertas.
/// Lógica pura, sin dependencias — igual que las fórmulas del Excel original,
/// pero centralizada y con umbrales configurables (ver Project-Hydra-Negocio/tecnico/DATABASE.md).
/// </summary>
public static class CalculadoraEstadoDocumento
{
    /// <summary>
    /// Recibe la vigencia explícita del Documento, no una fecha nullable: una
    /// fecha nula significaba a la vez «no caduca» y «nadie lo ha anotado», y
    /// las dos salían como <see cref="EstadoDocumento.SinCaducidad"/>. Ahora:
    /// <list type="bullet">
    /// <item><c>NoCaduca</c> → <see cref="EstadoDocumento.SinCaducidad"/>.</item>
    /// <item><c>SinConfirmar</c> → <see cref="EstadoDocumento.SinConfirmar"/>:
    /// no se sabe, y «no lo sé» no es «vigente».</item>
    /// <item><c>VenceEnFecha</c> → semáforo por días restantes y umbrales. La
    /// fecha puede venir del vencimiento automático del TipoDocumento o de una
    /// fecha introducida a mano; participa igual.</item>
    /// </list>
    /// </summary>
    public static EstadoDocumento Calcular(
        VigenciaDocumento vigencia,
        DateOnly hoy,
        int umbralAmbarDias,
        int umbralRojoDias,
        int? toleranciaMensualDias = null)
    {
        if (vigencia.Estado == EstadoVigenciaDocumento.NoCaduca)
            return EstadoDocumento.SinCaducidad;

        if (vigencia.FechaVencimiento is not { } fechaVencimiento)
            return EstadoDocumento.SinConfirmar;

        var diasRestantes = fechaVencimiento.DayNumber - hoy.DayNumber;

        // Solo los tipos con VigenciaMeses == 1 reciben un plazo. El día del vencimiento sigue siendo válido.
        if (toleranciaMensualDias is { } dias)
            return diasRestantes >= 0 ? EstadoDocumento.Vigente
                : -diasRestantes <= dias ? EstadoDocumento.EnToleranciaMensual
                : EstadoDocumento.Vencido;

        if (diasRestantes < 0)
            return EstadoDocumento.Vencido;

        if (diasRestantes <= umbralRojoDias)
            return EstadoDocumento.Urgente;

        if (diasRestantes <= umbralAmbarDias)
            return EstadoDocumento.Proximo;

        return EstadoDocumento.Vigente;
    }

    /// <summary>
    /// Atajo para las proyecciones que leen las dos columnas del Documento
    /// (<c>EstadoVigencia</c>, <c>FechaVencimiento</c>) en vez del agregado.
    /// Rehidrata con la misma validación: una fila incoherente revienta.
    /// </summary>
    public static EstadoDocumento Calcular(
        EstadoVigenciaDocumento estadoVigencia,
        DateOnly? fechaVencimiento,
        DateOnly hoy,
        int umbralAmbarDias,
        int umbralRojoDias,
        int? toleranciaMensualDias = null) =>
        Calcular(VigenciaDocumento.Rehidratar(estadoVigencia, fechaVencimiento), hoy, umbralAmbarDias, umbralRojoDias, toleranciaMensualDias);

    /// <summary>
    /// Decide la vigencia con la que nace o se renueva un Documento. Es la
    /// única regla para todos los productores (alta, renovación, IA,
    /// importación, plantillas):
    /// <list type="bullet">
    /// <item>TipoDocumento con vencimiento automático → vence en la fecha que
    /// llegue antes: la escrita o la calculada (<c>fechaEmision + vigenciaMeses</c>).
    /// La calculada es el máximo: una fecha escrita posterior no alarga la
    /// vigencia, y «no caduca» no tiene efecto. Si falta una de las dos, vale
    /// la otra (decisión de Chris, 2026-12-20).</item>
    /// <item>Si no, una fecha anotada a mano → vence esa fecha.</item>
    /// <item>Si no, «no caduca» solo si alguien lo ha confirmado
    /// expresamente (<paramref name="noCaducaConfirmado"/>).</item>
    /// <item>Si no, <see cref="VigenciaDocumento.SinConfirmar"/>. Nunca se
    /// deduce «no caduca» de la ausencia de fecha.</item>
    /// </list>
    /// </summary>
    public static VigenciaDocumento ResolverVigencia(
        bool aplicaVencimientoAutomatico,
        int? vigenciaMeses,
        DateOnly fechaEmision,
        DateOnly? fechaVencimientoManual,
        bool noCaducaConfirmado)
    {
        if (aplicaVencimientoAutomatico)
            return VigenciaDocumento.DesdeFechaOpcional(
                LaQueLlegaAntes(fechaVencimientoManual, CalcularFechaVencimiento(fechaEmision, vigenciaMeses)));

        if (fechaVencimientoManual is not null && noCaducaConfirmado)
            throw new ArgumentException(
                "Un documento no puede tener fecha de vencimiento y a la vez estar confirmado como que no caduca.",
                nameof(noCaducaConfirmado));

        if (fechaVencimientoManual is { } fecha)
            return VigenciaDocumento.VenceEl(fecha);

        return noCaducaConfirmado ? VigenciaDocumento.NoCaduca : VigenciaDocumento.SinConfirmar;
    }

    /// <summary>
    /// La fecha de vencimiento propia de un Documento ya guardado cuyo tipo vence
    /// automáticamente: la guardada, si no es la calculada con su emisión y el
    /// plazo de ahora. Quien corrige el mismo registro sin volver a escribirla se la
    /// pasa a <see cref="ResolverVigencia"/>, para que mover la emisión no alargue
    /// un vencimiento que constaba. También cuenta la posterior a la calculada: si
    /// el plazo del tipo se acortó, la fecha escrita sigue siendo un límite. La que
    /// se calculó con el plazo anterior no se distingue de una escrita.
    /// </summary>
    public static DateOnly? FechaVencimientoPropia(
        DateOnly fechaEmision, DateOnly? fechaVencimiento, int? vigenciaMeses) =>
        fechaVencimiento == CalcularFechaVencimiento(fechaEmision, vigenciaMeses) ? null : fechaVencimiento;

    /// <summary>
    /// Si al tomar la emisión leída la vigencia la sigue fijando solo el plazo del tipo: ni el vencimiento leído ni el
    /// propio del Documento (<see cref="FechaVencimientoPropia"/>) llegan antes que el calculado. Es la condición para
    /// aceptar una lectura sin que una persona mire sus fechas.
    /// </summary>
    public static bool LaVigenciaLaFijaElPlazo(
        DateOnly fechaEmision, DateOnly? fechaVencimiento, DateOnly? emisionLeida, DateOnly? vencimientoLeido, int? vigenciaMeses)
    {
        var propia = FechaVencimientoPropia(fechaEmision, fechaVencimiento, vigenciaMeses);
        if (propia < CalcularFechaVencimiento(fechaEmision, vigenciaMeses))
            return false;

        return emisionLeida is not { } leida
            || !(propia < CalcularFechaVencimiento(leida, vigenciaMeses) || vencimientoLeido < CalcularFechaVencimiento(leida, vigenciaMeses));
    }

    private static DateOnly? LaQueLlegaAntes(DateOnly? una, DateOnly? otra) =>
        una is null || otra < una ? otra ?? una : una;

    /// <summary>
    /// Calcula la fecha de vencimiento de un documento a partir de su fecha de
    /// emisión y la vigencia en meses del TipoDocumento. La periodicidad especial
    /// de un Centro no se pasa aquí en lugar de esa vigencia: solo puede adelantar
    /// el vencimiento guardado, y eso lo decide
    /// <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/>.
    /// </summary>
    public static DateOnly? CalcularFechaVencimiento(DateOnly fechaEmision, int? vigenciaMeses) =>
        vigenciaMeses.HasValue ? fechaEmision.AddMonths(vigenciaMeses.Value) : null;
}
