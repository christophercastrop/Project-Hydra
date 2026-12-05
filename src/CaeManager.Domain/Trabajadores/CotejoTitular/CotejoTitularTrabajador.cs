namespace CaeManager.Domain.Trabajadores.CotejoTitular;

// shortcut: sin consumidor hasta OB-1, que lo conecta en ComputarMotivos tras SP-0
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
/// Cómo casa el nombre (<see cref="NormalizadorNombrePersona"/> para cada palabra): se juntan las palabras del nombre y
/// de los apellidos leídos, sin importar el orden ni en qué campo vinieran. Todas las palabras del nombre de pila del
/// Trabajador deben estar entre las leídas; con las que quedan, o todas están en los apellidos del Trabajador o todos
/// los apellidos del Trabajador están entre ellas. Así casan el orden de apellidos distinto y el documento que trae un
/// solo apellido de los dos (o dos cuando el Trabajador tiene guardado uno). Hace falta al menos un apellido leído
/// que case: el nombre de pila solo no basta.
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

        var palabrasLeidas = leido.Palabras.Concat(apellidos.Palabras).ToList();
        return CasaNombre(palabrasLeidas, nombreTrabajador.Palabras, apellidosTrabajador.Palabras)
            ? ResultadoCotejoTitular.Coincide
            : ResultadoCotejoTitular.NoCoincide(CampoCotejoTitular.Nombre);
    }

    private static bool CasaNombre(
        List<PalabraNombre> leidas,
        IReadOnlyList<PalabraNombre> nombrePila,
        IReadOnlyList<PalabraNombre> apellidos)
    {
        var restantes = QuitarContenidas(nombrePila, leidas);
        if (restantes is null)
            return false;

        return restantes.Count > 0
            && (QuitarContenidas(restantes, apellidos) is not null || QuitarContenidas(apellidos, restantes) is not null);
    }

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
