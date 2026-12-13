namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>Conservar no transporta las notas. Fijar admite un valor nulo para vaciarlas.</summary>
public readonly record struct CambioNotasContrato
{
    public static CambioNotasContrato Conservar => new();
    public static CambioNotasContrato Fijar(string? valor) => new(valor);

    public bool SeFijan { get; }
    public string? Valor { get; }

    private CambioNotasContrato(string? valor)
    {
        SeFijan = true;
        Valor = valor;
    }
}
