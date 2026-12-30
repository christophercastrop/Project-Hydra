using System.Linq.Expressions;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>
/// Copia de lectura de una evidencia con solo las columnas de <see cref="IEvidenciaValorable"/>. El historial de un Centro puede
/// tener decenas de miles de evidencias, y todas cuentan: un rechazo o una versión relevada cambian el resultado, así que se
/// acotan las columnas y no las filas. Es una clase, como la entidad: se compara por referencia y su texto no enumera los datos.
/// </summary>
internal sealed class EvidenciaValorable : IEvidenciaValorable
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid Version { get; init; }
    public required Guid ContratoAccesoId { get; init; }
    public required Guid TenantOrigenId { get; init; }
    public required Guid DocumentoOrigenId { get; init; }
    public required Guid? EvidenciaAnteriorId { get; init; }
    public required Guid? CorrigeEvidenciaId { get; init; }
    public required Guid TipoDocumentoId { get; init; }
    public required Guid? TrabajadorOrigenId { get; init; }
    public required string SujetoNombre { get; init; }
    public required string? SujetoDocumentoIdentidad { get; init; }
    public required DateOnly FechaEmision { get; init; }
    public required DateOnly? FechaVencimiento { get; init; }
    public required bool SoloConclusionAptitud { get; init; }
    public required ConclusionAptitud? ConclusionAptitud { get; init; }
    public required DateTime ValidadaEnUtc { get; init; }
    public required DateTime? SubidoEnUtc { get; init; }
    public required EstadoEvidenciaInbound EstadoGuardado { get; init; }

    /// <summary>
    /// El estado con el que cuenta: el guardado, salvo en un «No apto» en corrección, que cuenta como Aceptado y por eso sigue
    /// bloqueando. Nunca acredita, y solo identifica a la persona mientras la bloquea.
    /// </summary>
    public EstadoEvidenciaInbound Estado => EnCorreccion ? EstadoEvidenciaInbound.Aceptada : EstadoGuardado;

    public bool EnCorreccion { get; private set; }
    internal bool EnRevisionDeIdentidad { get; private set; }

    /// <summary>
    /// La única forma de cargar evidencias para valorarlas. <paramref name="evidencias"/> no puede filtrar por estado: las cadenas
    /// de corrección tienen que llegar enteras, y un eslabón que falta bloquea.
    /// </summary>
    public static async Task<List<EvidenciaValorable>> LeerAsync(IQueryable<EvidenciaInbound> evidencias,
        IQueryable<Guid>? pendientesDeIdentidad, CancellationToken cancellationToken)
    {
        var consulta = evidencias.Select(DeEvidencia);
        List<EvidenciaValorable> leidas;
        if (pendientesDeIdentidad is null)
            leidas = await consulta.ToListAsync(cancellationToken);
        else
        {
            // Una sola instantánea. La cola no filtra ni duplica los eslabones de una corrección.
            var filas = await consulta.Select(e => new { Copia = e, Pendiente = pendientesDeIdentidad.Contains(e.Id) })
                .ToListAsync(cancellationToken);
            leidas = new(filas.Count);
            foreach (var fila in filas)
            {
                fila.Copia.EnRevisionDeIdentidad = fila.Pendiente;
                leidas.Add(fila.Copia);
            }
        }
        MarcarEnCorreccion(leidas);
        return leidas;
    }

    /// <summary>
    /// Un «No apto» Rechazado sigue en corrección hasta que la última evidencia esté Aceptada.
    /// Una conclusión favorable pendiente de revisión de identidad aún no cierra la cadena.
    /// </summary>
    private static void MarcarEnCorreccion(IReadOnlyList<EvidenciaValorable> evidencias)
    {
        var rechazados = evidencias.Where(e => e.EstadoGuardado != EstadoEvidenciaInbound.Aceptada && ValoradorRequisitoInbound.EsNoApto(e)).ToList();
        if (rechazados.Count == 0)
            return;
        // La base impide corregir dos veces la misma. Si aun así hubiera dos, no se elige una: bloquea.
        var correcciones = evidencias.Where(e => e.CorrigeEvidenciaId is not null).ToLookup(e => e.CorrigeEvidenciaId!.Value);
        foreach (var noApto in rechazados)
        {
            var ultima = noApto;
            var vistas = new HashSet<Guid>();
            while (vistas.Add(ultima.Id) && correcciones[ultima.Id].Take(2).ToList() is [var siguiente])
                ultima = siguiente;
            noApto.EnCorreccion = ultima.EstadoGuardado != EstadoEvidenciaInbound.Aceptada
                || correcciones[ultima.Id].Any()
                || (ultima.EnRevisionDeIdentidad && !ValoradorRequisitoInbound.EsNoApto(ultima));
        }
    }

    /// <summary>La proyección, traducible a SQL. Los filtros van antes, sobre la entidad.</summary>
    public static Expression<Func<EvidenciaInbound, EvidenciaValorable>> DeEvidencia { get; } = e => new EvidenciaValorable
    {
        Id = e.Id,
        TenantId = e.TenantId,
        Version = e.Version,
        ContratoAccesoId = e.ContratoAccesoId,
        TenantOrigenId = e.TenantOrigenId,
        DocumentoOrigenId = e.DocumentoOrigenId,
        EvidenciaAnteriorId = e.EvidenciaAnteriorId,
        CorrigeEvidenciaId = e.CorrigeEvidenciaId,
        TipoDocumentoId = e.TipoDocumentoId,
        TrabajadorOrigenId = e.TrabajadorOrigenId,
        SujetoNombre = e.SujetoNombre,
        SujetoDocumentoIdentidad = e.SujetoDocumentoIdentidad,
        FechaEmision = e.FechaEmision,
        FechaVencimiento = e.FechaVencimiento,
        SoloConclusionAptitud = e.SoloConclusionAptitud,
        ConclusionAptitud = e.ConclusionAptitud,
        ValidadaEnUtc = e.ValidadaEnUtc,
        SubidoEnUtc = e.SubidoEnUtc,
        EstadoGuardado = e.Estado,
    };
}
