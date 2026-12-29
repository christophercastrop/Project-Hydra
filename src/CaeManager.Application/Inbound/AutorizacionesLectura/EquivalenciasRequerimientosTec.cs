namespace CaeManager.Application.Inbound.AutorizacionesLectura;

/// <summary>Permite contar equivalentes solo si el lector devuelve la cobertura de los veredictos por nivel.</summary>
public sealed record EquivalenciasRequerimientosTec(bool Habilitadas = false)
{
    public const string Clave = "Inbound:RequerimientosTec:ContarEquivalentes";
}
