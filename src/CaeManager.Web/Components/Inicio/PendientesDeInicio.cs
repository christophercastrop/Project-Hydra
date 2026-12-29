namespace CaeManager.Web.Components.Inicio;

/// <summary>
/// Lo que un módulo ha dejado por hacer (o todavía comprueba) y la cola «Requiere atención» no cuenta: con algo declarado,
/// el Inicio no dice que no hay nada pendiente.
/// </summary>
/// <param name="Texto">Frase completa, ya traducida.</param>
/// <param name="Ruta">Dónde se atiende.</param>
/// <param name="TextoEnlace">Verbo con objeto del enlace a <paramref name="Ruta"/>.</param>
public sealed record PendienteDeInicio(string Texto, string Ruta, string TextoEnlace);

/// <summary>
/// Vía por la que un <see cref="ComponenteDeInicio"/> cuenta al Inicio su pendiente a partir de la lectura que ya hace, sin que
/// el Inicio repita la consulta ni conozca el módulo. Llega como valor en cascada desde <see cref="ComponentesDeInicio"/>.
/// Cada componente escribe solo en lo suyo (<see cref="De"/>): lo que uno declara o retira no toca lo que ha dicho otro.
/// </summary>
public sealed class PendientesDeInicio(Action alCambiar)
{
    private readonly List<PendientesDeComponente> _componentes = [];

    /// <summary>Lo declarado por todos, en el orden en que cada componente se presentó.</summary>
    public IReadOnlyList<PendienteDeInicio> Declarados => [.. _componentes.SelectMany(c => c.Declarados)];

    public bool BuscandoTrabajoAlAlcance => _componentes.Any(c => c.BuscandoTrabajoAlAlcance);
    public bool HayTrabajoAlAlcance => _componentes.Any(c => c.HayTrabajoAlAlcance);

    /// <summary>Un componente todavía no sabe si tiene algo que declarar. El Inicio espera su respuesta.</summary>
    public bool SinRespuesta => _componentes.Any(c => c.SinRespuesta);

    /// <summary>
    /// Un componente no ha podido saber si tiene algo que declarar. El Inicio no dice que no hay nada pendiente, pero tampoco
    /// nombra al módulo ni enlaza a él: puede que la organización no lo use.
    /// </summary>
    public bool SinComprobar => _componentes.Any(c => c.SinComprobar);

    /// <summary>
    /// Alguien ha cambiado, desde el propio Inicio, datos que otros componentes pueden haber leído ya. Quien dependa de ellos
    /// los vuelve a leer: el Inicio no se recarga solo. Quien se suscribe se da de baja al desmontarse.
    /// </summary>
    public event Action? DatosCambiados;

    public void AvisarDeCambio() => DatosCambiados?.Invoke();

    // Al reintentar una región se conserva el registro de DI, pero cambia la instancia.
    // La anterior puede seguir escribiendo en su objeto sin afectar al nuevo.
    public PendientesDeComponente AlMontar(ComponenteDeInicio registro)
    {
        var indice = _componentes.FindIndex(c => ReferenceEquals(c.Componente, registro));
        if (indice < 0) return De(registro);
        var nuevo = new PendientesDeComponente(registro, alCambiar);
        _componentes[indice] = nuevo;
        return nuevo;
    }

    /// <summary>Lo que ha dicho <paramref name="componente"/>, y solo él. Siempre el mismo objeto para el mismo componente.</summary>
    public PendientesDeComponente De(object componente)
    {
        ArgumentNullException.ThrowIfNull(componente);
        var suyo = _componentes.FirstOrDefault(c => ReferenceEquals(c.Componente, componente));
        if (suyo is null)
            _componentes.Add(suyo = new(componente, alCambiar));
        return suyo;
    }
}

/// <summary>Lo que un componente del Inicio cuenta de sí mismo. Se obtiene con <see cref="PendientesDeInicio.De"/>.</summary>
public sealed class PendientesDeComponente
{
    private readonly Action _alCambiar;

    internal PendientesDeComponente(object componente, Action alCambiar)
    {
        Componente = componente;
        _alCambiar = alCambiar;
    }

    internal object Componente { get; }
    public IReadOnlyList<PendienteDeInicio> Declarados { get; private set; } = [];
    public bool SinRespuesta { get; private set; }
    public bool SinComprobar { get; private set; }

    /// <summary>Un componente todavía no sabe si quien mira tiene trabajo suyo a su alcance.</summary>
    public bool BuscandoTrabajoAlAlcance { get; private set; }

    /// <summary>
    /// Un componente tiene trabajo de quien mira: el Inicio no le dice que no tiene cartera, aunque su panel no tenga nada que
    /// resumir (una organización solo Inbound).
    /// </summary>
    public bool HayTrabajoAlAlcance { get; private set; }

    public void BuscarTrabajoAlAlcance()
    {
        if (BuscandoTrabajoAlAlcance)
            return;

        BuscandoTrabajoAlAlcance = true;
        _alCambiar();
    }

    public void ResolverTrabajoAlAlcance(bool hay)
    {
        if (!BuscandoTrabajoAlAlcance && HayTrabajoAlAlcance == hay)
            return;

        BuscandoTrabajoAlAlcance = false;
        HayTrabajoAlAlcance = hay;
        _alCambiar();
    }

    public void MarcarSinComprobar(bool sinComprobar)
    {
        if (SinComprobar == sinComprobar)
            return;

        SinComprobar = sinComprobar;
        _alCambiar();
    }

    public void EsperarRespuesta(bool esperando)
    {
        if (SinRespuesta == esperando)
            return;

        SinRespuesta = esperando;
        _alCambiar();
    }

    /// <summary>Sustituye lo que este componente tenía declarado; sin nada, lo retira.</summary>
    public void Declarar(params IReadOnlyList<PendienteDeInicio> pendientes)
    {
        if (Declarados.SequenceEqual(pendientes))
            return;

        Declarados = [.. pendientes];
        _alCambiar();
    }
}
