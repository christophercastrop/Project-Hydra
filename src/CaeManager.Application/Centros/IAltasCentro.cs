namespace CaeManager.Application.Centros;

public enum MotivoAltaCentro
{
    Ordinaria,
    ConActividad,
    SinActividad,
    ActividadDesconocida,
}

/// <summary>La fecha de creación o, tras una exención, la de restauración determina la Asignación de Operación.</summary>
public sealed record AltaCentroDelMes(
    Guid ClienteEmpresarialId, string Nombre, DateTime AltaUtc, MotivoAltaCentro Motivo)
{
    // Las fotos anteriores solo identificaban el alta por sus datos visibles y la fecha.
    [System.Text.Json.Serialization.JsonInclude]
    internal Guid? CentroId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Cobrable => Motivo != MotivoAltaCentro.SinActividad;
}

/// <summary>Incluye los cierres posteriores al mes que se vuelve a medir para no duplicar un alta ya cobrada.</summary>
public interface IHistorialAltasCentro
{
    Task<IReadOnlyDictionary<(int Anyo, int Mes), IReadOnlyList<AltaCentroDelMes>?>> LeerAsync(
        (int Anyo, int Mes) desde, IReadOnlySet<Guid> clientesVisibles, CancellationToken ct);

    /// <summary>Recupera los cobros identificados de las fotos reabiertas sin dar el mes por cerrado.</summary>
    Task<IReadOnlyList<AltaCentroDelMes>> LeerCobrosReabiertosAsync(
        (int Anyo, int Mes) desde, (int Anyo, int Mes) hasta, IReadOnlySet<Guid> clientesVisibles, CancellationToken ct);
}

/// <summary>Altas de los Clientes empresariales ya autorizados, respetando el cierre mensual si existe.</summary>
public interface IAltasCentro
{
    Task<IReadOnlyList<AltaCentroDelMes>?> LeerAsync(DateTime inicio, DateTime corte,
        IReadOnlyList<Guid> clientesVisibles, CancellationToken ct);
}

public interface IAltasCentroEnVivo
{
    Task<IReadOnlyList<AltaCentroDelMes>> MedirAltasAsync(DateTime inicio, DateTime corte,
        IReadOnlyList<Guid> clientesVisibles, CancellationToken ct);
}
