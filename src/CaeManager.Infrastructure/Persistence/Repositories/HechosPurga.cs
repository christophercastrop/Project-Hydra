using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Domain.Retencion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

/// <summary>
/// Hechos inmutables de la solicitud, en la misma transacción del Tenant propietario. Una fila por objetivo.
/// El despacho comprueba la correspondencia con la solicitud. Nunca autoriza ni inicia una supresión.
/// Ni el nombre de archivo ni los datos del Trabajador se copian al evento.
/// </summary>
internal sealed record ObjetivoPurgaRegistrado(
    Guid SolicitudId, Guid ObjetivoId, int Cantidad, Guid? ApunteId, int Candidatos) : IEventoDominio
{
    public const string TipoEvento = "Retencion.ObjetivoPurgaRegistrado";

    [JsonIgnore] public string Tipo => TipoEvento;
    [JsonIgnore] public short VersionEsquema => 1;
    [JsonIgnore] public Guid AgregadoId => SolicitudId;
    [JsonIgnore] public string ClaveIdempotencia => $"{SolicitudId:N}:{ObjetivoId:N}";

    public static ObjetivoPurgaRegistrado Leer(Guid solicitudId, short version, string payload)
    {
        if (version != 1 || JsonSerializer.Deserialize<ObjetivoPurgaRegistrado>(payload) is not { } fila
            || fila.SolicitudId != solicitudId || fila.ObjetivoId == Guid.Empty || fila.ApunteId == Guid.Empty
            || fila.Cantidad <= 0 || fila.Candidatos < fila.Cantidad)
            throw new InvalidOperationException("El registro de la purga no concuerda con la solicitud.");
        return fila;
    }

    public void Registrar(CaeManagerDbContext db) =>
        new RegistroDeEventos(db, TimeProvider.System).Registrar(this);

    public static async Task<List<ObjetivoPurgaRegistrado>> LeerLoteAsync(
        CaeManagerDbContext db, Guid tenantId, Guid solicitudId, CancellationToken ct)
    {
        var registros = await db.EventosDeTipo(TipoEvento)
            .Where(e => e.TenantId == tenantId && e.AgregadoId == solicitudId)
            .Select(e => new { e.VersionEsquema, e.Payload, e.ClaveIdempotencia }).ToListAsync(ct);
        var lote = new List<ObjetivoPurgaRegistrado>();
        foreach (var registro in registros)
        {
            var fila = Leer(solicitudId, registro.VersionEsquema, registro.Payload);
            if (fila.ClaveIdempotencia != registro.ClaveIdempotencia || fila.Cantidad != registros.Count
                || (lote.Count > 0 && fila.Candidatos != lote[0].Candidatos))
                throw new InvalidOperationException("El lote de purga está incompleto o es incoherente.");
            lote.Add(fila);
        }
        return lote;
    }
}

public sealed class ComprobarObjetivoPurga(CaeManagerDbContext db, TimeProvider reloj) : ISuscriptorDeEventos
{
    public string Nombre => "Retencion.ComprobarObjetivoPurga";

    public bool Atiende(string tipo) => tipo == ObjetivoPurgaRegistrado.TipoEvento;

    public async Task<DateTime> ProcesarAsync(EventoLeido evento, CancellationToken cancellationToken)
    {
        var fila = ObjetivoPurgaRegistrado.Leer(evento.AgregadoId, evento.VersionEsquema, evento.Payload);
        var solicitud = await db.SolicitudesPurga.AsNoTracking().SingleAsync(s => s.Id == fila.SolicitudId, cancellationToken);
        var correcto = fila.ApunteId is null
            ? solicitud.TipoDato == TipoDatoPurgable.TrabajadoresDadosDeBaja
                && fila.Cantidad == solicitud.RegistrosAfectados && fila.Candidatos == fila.Cantidad
            : solicitud is { TipoDato: TipoDatoPurgable.Documentos, Estado: EstadoSolicitudPurga.Ejecutada }
                && fila.Candidatos <= solicitud.RegistrosAfectados
                && await db.DocumentosPropuestosPurga.AnyAsync(p => p.TenantId == solicitud.TenantId
                    && p.SolicitudPurgaId == solicitud.Id && p.DocumentoId == fila.ObjetivoId, cancellationToken);
        if (!correcto)
            throw new InvalidOperationException("El objetivo de purga no concuerda con la solicitud.");
        return reloj.GetUtcNow().UtcDateTime;
    }
}
