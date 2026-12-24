using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

internal enum RestriccionCobertura
{
    Ninguna,
    Pendiente,
    Rechazada,
    SinCorrespondencia,
}

/// <summary>La revisión de una capa solo condiciona la evidencia que acreditaba esa capa.</summary>
internal sealed class CoberturasRevalidacionInbound
{
    internal sealed record Fila(Guid ContratoId, Guid RequisitoId, Guid RevisionId, Guid ParticipacionId,
        Guid EvidenciaId, Guid VersionEvidencia, TipoVeredictoInbound? Decision,
        DateTime SolicitadaEnUtc = default, Guid SolicitudId = default);

    private readonly ILookup<(Guid Contrato, Guid Requisito, Guid Evidencia), Fila> _porCobertura;

    internal CoberturasRevalidacionInbound(IEnumerable<Fila> vigentes)
    {
        _porCobertura = vigentes.ToLookup(r => (r.ContratoId, r.RequisitoId, r.EvidenciaId));
    }

    public static async Task<CoberturasRevalidacionInbound?> LeerAsync(IPlantillasRequisitosQueryContext datos,
        IEnumerable<RequisitoPlantilla> requisitos, List<Guid> contratos, CancellationToken ct)
    {
        var actuales = requisitos.DistinctBy(r => r.Id)
            .Select(r => (r.Id, Revision: r.HistorialEdiciones.Revisiones.LastOrDefault(v => v.TambienExistentes)))
            .Where(r => r.Revision is not null)
            .ToDictionary(r => r.Id, r => r.Revision!.RevisionAplicadaId is { } id && id != Guid.Empty
                ? id : throw new InvalidOperationException("La edición aplicable a contratos existentes carece de identificador."));
        if (actuales.Count == 0 || contratos.Count == 0)
            return null;

        var ids = actuales.Values.Distinct().ToArray();
        var filas = await datos.RevalidacionesRequisito
            .Where(s => contratos.Contains(s.ContratoAccesoId) && ids.Contains(s.RevisionId))
            .Select(s => new Fila(s.ContratoAccesoId, s.RequisitoId, s.RevisionId, s.ParticipacionId, s.EvidenciaId, s.VersionEvidencia,
                s.Decisiones.Where(d => d.Estado == EstadoVeredictoInbound.Materializado)
                    .Select(d => (TipoVeredictoInbound?)d.Tipo).FirstOrDefault(), s.SolicitadaEnUtc, s.Id))
            .ToListAsync(ct);
        return new(filas.Where(r => actuales.GetValueOrDefault(r.RequisitoId) == r.RevisionId));
    }

    internal RestriccionCobertura Restriccion(Guid requisitoId, IEvidenciaValorable evidencia, Guid? participacionId)
    {
        if (evidencia.SoloConclusionAptitud || evidencia.Estado != EstadoEvidenciaInbound.Aceptada)
            return RestriccionCobertura.Ninguna;

        var revisiones = _porCobertura[(evidencia.ContratoAccesoId, requisitoId, evidencia.Id)];
        // Conservar un original en un reingreso no puede levantar el bloqueo de la revisión anterior.
        Fila? propia = null;
        var anterior = RestriccionCobertura.Ninguna;
        Fila? ultima = null;
        foreach (var fila in revisiones)
        {
            if (fila.ParticipacionId == participacionId)
            {
                if (propia is not null || fila.VersionEvidencia != evidencia.Version)
                    return RestriccionCobertura.SinCorrespondencia;
                propia = fila;
            }
            else if (fila.VersionEvidencia != evidencia.Version)
                anterior = RestriccionCobertura.SinCorrespondencia;
            else if (anterior != RestriccionCobertura.SinCorrespondencia)
            {
                if (fila.Decision == TipoVeredictoInbound.Rechazado)
                    anterior = RestriccionCobertura.Rechazada;
                else if (ultima is null || fila.SolicitadaEnUtc > ultima.SolicitadaEnUtc
                    || fila.SolicitadaEnUtc == ultima.SolicitadaEnUtc && fila.SolicitudId.CompareTo(ultima.SolicitudId) > 0)
                    ultima = fila;
            }
        }

        return propia switch
        {
            null when anterior == RestriccionCobertura.Ninguna && ultima is { Decision: null } => RestriccionCobertura.Pendiente,
            null => anterior,
            { Decision: TipoVeredictoInbound.Validado } => RestriccionCobertura.Ninguna,
            { Decision: TipoVeredictoInbound.Rechazado } => RestriccionCobertura.Rechazada,
            { Decision: null } => RestriccionCobertura.Pendiente,
            _ => RestriccionCobertura.SinCorrespondencia,
        };
    }
}
