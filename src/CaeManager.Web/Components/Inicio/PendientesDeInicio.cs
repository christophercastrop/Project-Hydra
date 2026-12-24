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

    /// <summary>Sustituye lo declarado; <c>null</c> lo retira.</summary>
    public void Declarar(PendienteDeInicio? pendiente)
    {
        if (Actual == pendiente)
            return;

        Actual = pendiente;
        alCambiar();
    }
}
