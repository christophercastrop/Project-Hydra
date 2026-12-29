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
/// Guarda un único pendiente: hoy solo lo declara un componente.
/// </summary>
public sealed class PendientesDeInicio(Action alCambiar)
{
    public PendienteDeInicio? Actual { get; private set; }

    /// <summary>Un componente todavía no sabe si tiene algo que declarar: el Inicio no puede decir que no hay nada pendiente.</summary>
    public bool SinRespuesta { get; private set; }

    /// <summary>
    /// Un componente no ha podido saber si tiene algo que declarar. El Inicio no dice que no hay nada pendiente, pero tampoco
    /// nombra al módulo ni enlaza a él: puede que la organización no lo use.
    /// </summary>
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
        alCambiar();
    }

    public void ResolverTrabajoAlAlcance(bool hay)
    {
        if (!BuscandoTrabajoAlAlcance && HayTrabajoAlAlcance == hay)
            return;

        BuscandoTrabajoAlAlcance = false;
        HayTrabajoAlAlcance = hay;
        alCambiar();
    }

    public void MarcarSinComprobar(bool sinComprobar)
    {
        if (SinComprobar == sinComprobar)
            return;

        SinComprobar = sinComprobar;
        alCambiar();
    }

    public void EsperarRespuesta(bool esperando)
    {
        if (SinRespuesta == esperando)
            return;

        SinRespuesta = esperando;
        alCambiar();
    }

    /// <summary>Sustituye lo declarado; <c>null</c> lo retira.</summary>
    public void Declarar(PendienteDeInicio? pendiente)
    {
        if (Actual == pendiente)
            return;

        Actual = pendiente;
        alCambiar();
    }
}
