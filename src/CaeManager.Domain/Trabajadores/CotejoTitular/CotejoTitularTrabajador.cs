namespace CaeManager.Domain.Trabajadores.CotejoTitular;

// shortcut: sin consumidor. La alerta de titular de la Revisión IA (decisión del 2026-12-06) coteja solo nombre y alias
// con NormalizadorNombrePersona (CotejoTitularDocumento); la fecha de nacimiento de OB-1 está sin decidir
/// <summary>
/// Cotejo determinista del titular de un documento (nombre y fecha de nacimiento leídos) frente al
/// <see cref="Trabajador"/> al que se asigna. Pieza común de Trabajadores (IN-1); la IA solo lee los campos, la
/// comparación es esta, y una persona decide siempre la aceptación o el rechazo del documento.
///
/// <para>Reglas, en este orden:</para>
/// <list type="number">
/// <item>Sin fecha de nacimiento leída, nunca «coincide»: <see cref="MotivoNoCotejable.SinFechaNacimientoLeida"/>.</item>
/// <item>Sin fecha de nacimiento en el Trabajador tampoco se puede afirmar nada:
/// <see cref="MotivoNoCotejable.TrabajadorSinDatosDeCotejo"/>.</item>
/// <item>La fecha manda: si difiere, «no coincide» en <see cref="CampoCotejoTitular.FechaNacimiento"/>, aunque el
/// nombre case o sea ilegible.</item>
/// <item>Con la fecha igual, el nombre: ilegible o con iniciales da <see cref="MotivoNoCotejable.NombreLeidoIlegible"/>
/// (o <see cref="MotivoNoCotejable.TrabajadorSinDatosDeCotejo"/> si lo inservible es el del Trabajador); si no casa,
/// «no coincide» en <see cref="CampoCotejoTitular.Nombre"/>.</item>
/// </list>
///
/// <para>
/// Cómo casa el nombre (<see cref="NormalizadorNombrePersona"/> para cada palabra, sin importar el orden):
/// <list type="bullet">
/// <item>Con nombre y apellidos leídos por separado, el nombre de pila leído tiene exactamente las palabras del
/// Trabajador, y los apellidos leídos o están todos entre los del Trabajador (orden distinto, o uno solo de los dos)
/// o, si el Trabajador tiene guardado un solo apellido, lo contienen con una sola palabra de más (el segundo apellido
/// que no tiene guardado). Se prueba también con los dos campos cambiados, porque hay documentos que los traen al revés.</item>
/// <item>Con todo en un solo campo, están todas las palabras del nombre de pila del Trabajador y, con las que quedan,
/// la misma regla de apellidos.</item>
/// </list>
/// Hace falta al menos un apellido leído que case: el nombre de pila solo no basta. Un segundo nombre de pila leído
/// que el Trabajador no tiene da «no coincide», con los campos separados o en un solo campo, salvo que el Trabajador
/// tenga un único apellido guardado: entonces una palabra de más se toma por el segundo apellido.
/// </para>
///
/// <para>
/// Ningún identificador (DNI, NIE ni número personal extranjero, como el de la seguridad social del país de origen que
/// lleva el A1) entra en el cotejo: la firma no los recibe. Un número distinto del documento de identidad es lo normal
/// y nunca da «no coincide». Tampoco se guarda lo leído: el resultado es lo único que sale de aquí.
/// </para>
/// </summary>
public static class CotejoTitularTrabajador
{
    public static ResultadoCotejoTitular Cotejar(
        string? nombreLeido,
        string? apellidosLeidos,
        DateOnly? fechaNacimientoLeida,
        Trabajador trabajador)
    {
        ArgumentNullException.ThrowIfNull(trabajador);

        if (fechaNacimientoLeida is null)
            return ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.SinFechaNacimientoLeida);

        if (trabajador.FechaNacimiento is null)
            return ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.TrabajadorSinDatosDeCotejo);

        if (fechaNacimientoLeida.Value != trabajador.FechaNacimiento.Value)
            return ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.FechaNacimiento);

        var leido = NormalizadorNombrePersona.Normalizar(nombreLeido);
        var apellidos = NormalizadorNombrePersona.Normalizar(apellidosLeidos);
        if (!leido.EsCotejable || (!string.IsNullOrWhiteSpace(apellidosLeidos) && !apellidos.EsCotejable))
            return ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.NombreLeidoIlegible);

        var nombreTrabajador = NormalizadorNombrePersona.Normalizar(trabajador.Nombre);
        var apellidosTrabajador = NormalizadorNombrePersona.Normalizar(trabajador.Apellidos);
        if (!nombreTrabajador.EsCotejable || !apellidosTrabajador.EsCotejable)
            return ResultadoCotejoTitular.NoCotejable(MotivoNoCotejable.TrabajadorSinDatosDeCotejo);

        var n = nombreTrabajador.Palabras;
        var a = apellidosTrabajador.Palabras;
        var casa = apellidos.EsCotejable
            ? CasaPorCampos(leido.Palabras, apellidos.Palabras, n, a) || CasaPorCampos(apellidos.Palabras, leido.Palabras, n, a)
            : CasaEnUnCampo(leido.Palabras, n, a);

        return casa ? ResultadoCotejoTitular.Coincide : ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre);
    }

    /// <summary>Nombre y apellidos leídos por separado: el nombre de pila, exacto; los apellidos, por inclusión.</summary>
    private static bool CasaPorCampos(
        IReadOnlyList<PalabraNombre> nombreLeido,
        IReadOnlyList<PalabraNombre> apellidosLeidos,
        IReadOnlyList<PalabraNombre> nombrePila,
        IReadOnlyList<PalabraNombre> apellidos) =>
        QuitarContenidas(nombrePila, nombreLeido) is { Count: 0 } && CasanApellidos(apellidosLeidos, apellidos);

    /// <summary>Nombre completo en un solo campo: todo el nombre de pila y, con lo que queda, los apellidos.</summary>
    private static bool CasaEnUnCampo(
        IReadOnlyList<PalabraNombre> leidas,
        IReadOnlyList<PalabraNombre> nombrePila,
        IReadOnlyList<PalabraNombre> apellidos) =>
        QuitarContenidas(nombrePila, leidas) is { Count: > 0 } restantes && CasanApellidos(restantes, apellidos);

    /// <summary>
    /// Los apellidos leídos están todos entre los del Trabajador (orden distinto, o uno solo de los dos), o los del
    /// Trabajador están todos entre los leídos con una sola palabra de más, y solo si el Trabajador tiene guardado un
    /// único apellido (la palabra de más es entonces el segundo apellido que no tiene guardado). Con dos o más
    /// apellidos guardados no se admite ninguna palabra de más: no se puede distinguir de un segundo nombre de pila
    /// (gemelos con la misma fecha), y dar por coincidente a otra persona es peor que pedir revisión.
    /// </summary>
    private static bool CasanApellidos(IReadOnlyList<PalabraNombre> leidos, IReadOnlyList<PalabraNombre> apellidos) =>
        leidos.Count > 0
        && (QuitarContenidas(leidos, apellidos) is not null
            || (apellidos.Count == 1 && QuitarContenidas(apellidos, leidos) is { Count: <= 1 }));

    /// <summary>
    /// Si cada palabra de <paramref name="buscadas"/> casa con una palabra distinta de <paramref name="en"/>, devuelve
    /// las de <paramref name="en"/> que sobran; si alguna no casa, <see langword="null"/>.
    /// </summary>
    private static List<PalabraNombre>? QuitarContenidas(IReadOnlyList<PalabraNombre> buscadas, IReadOnlyList<PalabraNombre> en)
    {
        var disponibles = en.ToList();
        foreach (var buscada in buscadas)
        {
            var indice = disponibles.FindIndex(buscada.Casa);
            if (indice < 0)
                return null;
            disponibles.RemoveAt(indice);
        }

        return disponibles;
    }
}

public enum EstadoCotejoTitular
{
    Coincide,
    NoCoincide,
    NoCotejable,
}

/// <summary>Campo en el que el titular leído no coincide con el Trabajador. La fecha manda sobre el nombre.</summary>
public enum CampoCotejoTitular
{
    FechaNacimiento,
    Nombre,
}

public enum MotivoNoCotejable
{
    /// <summary>No se leyó la fecha de nacimiento: sin ella nunca se afirma que coincide.</summary>
    SinFechaNacimientoLeida,

    /// <summary>El nombre leído está vacío, tiene dígitos o iniciales.</summary>
    NombreLeidoIlegible,

    /// <summary>El Trabajador no tiene fecha de nacimiento o su nombre guardado no sirve para cotejar (iniciales,
    /// vacío o anonimizado).</summary>
    TrabajadorSinDatosDeCotejo,
}

/// <summary>
/// Resultado cerrado del cotejo: <see cref="EstadoCotejoTitular.Coincide"/>; <see cref="EstadoCotejoTitular.NoCoincide"/>
/// con el <see cref="Campo"/>; o <see cref="EstadoCotejoTitular.NoCotejable"/> con el <see cref="Motivo"/>.
/// </summary>
public sealed record ResultadoCotejoTitular
{
    public static readonly ResultadoCotejoTitular Coincide = new(EstadoCotejoTitular.Coincide, null, null);

    private ResultadoCotejoTitular(EstadoCotejoTitular estado, CampoCotejoTitular? campo, MotivoNoCotejable? motivo)
    {
        Estado = estado;
        Campo = campo;
        Motivo = motivo;
    }

    public EstadoCotejoTitular Estado { get; }

    /// <summary>Solo con <see cref="EstadoCotejoTitular.NoCoincide"/>.</summary>
    public CampoCotejoTitular? Campo { get; }

    /// <summary>Solo con <see cref="EstadoCotejoTitular.NoCotejable"/>.</summary>
    public MotivoNoCotejable? Motivo { get; }

    public static ResultadoCotejoTitular NoCoincide(CampoCotejoTitular campo) =>
        new(EstadoCotejoTitular.NoCoincide, campo, null);

    public static ResultadoCotejoTitular NoCotejable(MotivoNoCotejable motivo) =>
        new(EstadoCotejoTitular.NoCotejable, null, motivo);
}
