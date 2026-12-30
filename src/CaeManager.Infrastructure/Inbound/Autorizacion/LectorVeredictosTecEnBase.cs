using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ILectorVeredictosTec" />
/// <remarks>
/// Las funciones de veredictos v2 y v5 son <c>SECURITY DEFINER</c>. Las evidencias viven en los
/// Tenants TCE y la RLS <c>aislamiento_tenant</c> las oculta, como debe, a la conexión del Tenant TEC. No pasa ningún
/// parámetro: el Tenant TEC y el usuario los toma la función del contexto firmado. Mismo patrón que
/// <see cref="LectorDocumentosInboundEnBase"/>. No deja traza (no lee Documentos ni datos personales del Tenant TCE), así que,
/// a diferencia de las lecturas X-1, puede ir dentro de una transacción. Un estado que no sea uno de los dos veredictos lanza
/// en vez de leerse como otro (la función ya filtra a esos dos); una causa sin equivalente Inbound llega como nula.
/// <c>EXECUTE</c> para <c>cae_app_runtime</c> desde <c>LecturaVeredictosTecPorAsignacion</c>, la migración que le dio
/// consumidor (<c>ObtenerRequerimientosTecQuery</c>) y la autoridad que le faltaba (Trabajador vivo con asignación Confirmada).
/// </remarks>
public class LectorVeredictosTecEnBase(CaeManagerDbContext dbContext) : ILectorVeredictosTec
{
    public bool DevuelveCoberturaPorEquivalencia => true;

    public async Task<IReadOnlyList<VeredictoTecDto>> VeredictosAsync(CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Database.SqlQuery<FilaVeredicto>($"SELECT * FROM app_inbound_tec_veredictos_v2()").ToListAsync(cancellationToken);

        return filas.Select(Convertir).ToList();
    }

    public async Task<IReadOnlyList<VeredictoConEnlaceTec>> VeredictosConEnlacesAsync(CancellationToken cancellationToken = default)
    {
        var filas = await dbContext.Set<FilaEnlazada>().ToListAsync(cancellationToken);
        return filas.Select(f => new VeredictoConEnlaceTec(Convertir(f), f.DocumentoAnteriorId)
        {
            GeneralesAdmitidos = f.GeneralesAdmitidos,
            RequisitosPorEquivalencia = f.RequisitosPorEquivalencia,
            EquivalenciaReservada = f.EquivalenciaReservada,
            Baja = f.TipoPropioBajaId is { } tipo && f.CreadoBajaEnUtc is { } alta
                ? new(tipo, f.TrabajadorBajaId, f.EmpresaBajaId, alta) : null
        }).ToList();
    }

    internal static void Mapear(ModelBuilder builder) =>
        builder.Entity<FilaEnlazada>().HasNoKey().ToTable((string?)null)
            .ToFunction("app_inbound_tec_veredictos_v5", f => f.HasSchema("public"));

    private static VeredictoTecDto Convertir(FilaVeredicto f) => new(
        f.ContratoAccesoId, f.DocumentoOrigenId, f.TipoDocumentoId,
        PorNombre<EstadoVeredictoTec>(f.Estado)
            ?? throw new InvalidOperationException($"El estado «{f.Estado}» no es un veredicto."),
        // Omitir una causa sin equivalente Inbound en vez de invalidar la lectura entera del Tenant TEC.
        f.CausaRechazo is null ? null : PorNombre<CausaRechazoEvidenciaInbound>(f.CausaRechazo),
        f.MotivoRechazo, f.FechaVeredictoUtc, f.FechaEmision, f.FechaVencimiento, f.TipoTceAdmiteTolerancia)
    {
        Revisiones = LeerRevisiones(f.Revisiones)
    };

    private static IReadOnlyList<RevisionNivelTecDto>? LeerRevisiones(string? json)
    {
        if (json is null)
            return null;

        using var documento = System.Text.Json.JsonDocument.Parse(json);
        var revisiones = new List<RevisionNivelTecDto>();
        foreach (var fila in documento.RootElement.EnumerateArray())
        {
            var estado = fila.GetProperty("Estado").GetString();
            var fecha = fila.GetProperty("FechaUtc").GetDateTimeOffset().UtcDateTime;
            revisiones.Add(new(fila.GetProperty("RequisitoId").GetGuid(),
                PorNombre<EstadoRevisionNivelTec>(estado ?? "")
                    ?? throw new InvalidOperationException("Estado de revisión de requisito desconocido."), fecha,
                fila.GetProperty("Conservada").GetBoolean()));
        }
        return revisiones;
    }

    // Solo el nombre exacto de un valor definido: Enum.TryParse aceptaría también un número o una lista con comas.
    private static T? PorNombre<T>(string valor) where T : struct, Enum =>
        Enum.GetValues<T>().Where(v => v.ToString() == valor).Select(v => (T?)v).SingleOrDefault();

    // La forma de las filas que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaEnlazada : FilaVeredicto
    {
        public Guid? DocumentoAnteriorId { get; init; }
        public Guid? TipoPropioBajaId { get; init; }
        public Guid? TrabajadorBajaId { get; init; }
        public Guid? EmpresaBajaId { get; init; }
        public DateTime? CreadoBajaEnUtc { get; init; }
        public Guid[] GeneralesAdmitidos { get; init; } = [];
        public Guid[] RequisitosPorEquivalencia { get; init; } = [];
        public bool EquivalenciaReservada { get; init; }
    }

    private class FilaVeredicto
    {
        public Guid ContratoAccesoId { get; init; }
        public Guid DocumentoOrigenId { get; init; }
        public Guid TipoDocumentoId { get; init; }
        public string Estado { get; init; } = string.Empty;
        public string? CausaRechazo { get; init; }
        public string? MotivoRechazo { get; init; }
        public DateTime FechaVeredictoUtc { get; init; }
        public DateOnly? FechaEmision { get; init; }
        public DateOnly? FechaVencimiento { get; init; }
        public bool TipoTceAdmiteTolerancia { get; init; }
        public string? Revisiones { get; init; }
    }
}
