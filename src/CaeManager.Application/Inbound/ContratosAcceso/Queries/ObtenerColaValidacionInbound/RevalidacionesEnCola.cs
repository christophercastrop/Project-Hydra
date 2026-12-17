using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;

public sealed record RevalidacionPendienteInboundDto(Guid RevalidacionId, Guid RequisitoId, Guid RevisionId,
    Guid VersionEvidencia, DateTime SolicitadaEnUtc, string? Criterio, IReadOnlyList<VigenciaNivel> Vigencias,
    int ToleranciaDias, bool BloqueaAcceso, bool BloqueaPago)
{
    // Formato v1 independiente del idioma, de la serialización de transporte y del orden de las vigencias.
    internal string HuellaNivel()
    {
        using var buffer = new MemoryStream();
        using (var escritor = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            escritor.Write("nivel-revalidacion-1");
            escritor.Write(RequisitoId.ToByteArray());
            escritor.Write(RevisionId.ToByteArray());
            escritor.Write(Criterio is not null);
            escritor.Write(Criterio ?? "");
            escritor.Write(ToleranciaDias);
            escritor.Write(BloqueaAcceso);
            escritor.Write(BloqueaPago);
            foreach (var vigencia in Vigencias.OrderBy(v => v.Modo).ThenBy(v => v.Meses))
            {
                escritor.Write((int)vigencia.Modo);
                escritor.Write(vigencia.Meses ?? -1);
            }
        }
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(buffer.ToArray()));
    }
}

internal static class RevalidacionesEnCola
{
    internal static IQueryable<RevalidacionRequisitoInbound> Pendientes(IPlantillasRequisitosQueryContext datos) =>
        datos.RevalidacionesRequisito.Where(s => !s.Decisiones.Any(d =>
            d.Estado == EstadoVeredictoInbound.EnVentana || d.Estado == EstadoVeredictoInbound.Materializado));

    internal static async Task<Dictionary<(Guid Contrato, Guid Documento), List<RevalidacionPendienteInboundDto>>> LeerAsync(
        IQueryable<ContratoAcceso> legibles, Dictionary<Guid, Guid> versiones,
        IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>> originales,
        IContratosAccesoQueryContext contratos, IPlantillasRequisitosQueryContext plantillas,
        ITiposDocumentoQueryContext tipos, IEvidenciasInboundQueryContext evidencias,
        CatalogoValidacionInbound catalogo, IEnumerable<(Guid Contrato, Guid Tec, Guid? Sujeto, Guid Tipo)> conclusiones,
        DateOnly hoy, CancellationToken ct, Guid[]? decisionesEnVentana = null)
    {
        Dictionary<(Guid, Guid), List<RevalidacionPendienteInboundDto>> resultado = [];
        var ids = versiones.Keys.Where(id => originales.TryGetValue(id, out var lista) && lista.Count > 0).ToArray();
        if (ids.Length == 0)
            return resultado;

        var actuales = (await legibles.AsNoTracking().Where(c => ids.Contains(c.Id)).Where(ContratoAcceso.EstaVigenteEn(hoy))
            .Include(c => c.Participaciones).ToListAsync(ct))
            .Where(c => c.Version == versiones[c.Id]).ToDictionary(c => c.Id);
        if (actuales.Count == 0)
            return resultado;

        var reservados = conclusiones.ToLookup(e => (e.Contrato, e.Tec, e.Sujeto), e => e.Tipo);
        var definiciones = await ValoradorRequisitoInbound.PrepararExigenciasAsync(contratos, plantillas, tipos, null,
            actuales.Values.ToList(), hoy, false, ct, soloDefinicion: true);
        var exigencias = definiciones(hoy);
        var solicitudes = decisionesEnVentana is { } decisiones
            ? plantillas.RevalidacionesRequisito.Where(s => s.Decisiones.Any(d =>
                decisiones.Contains(d.Id) && d.Estado == EstadoVeredictoInbound.EnVentana))
            : Pendientes(plantillas);
        var filas = await (from s in solicitudes
                           join e in evidencias.EvidenciasInbound on s.EvidenciaId equals e.Id
                           where ids.Contains(s.ContratoAccesoId) && s.TenantId == e.TenantId
                               && s.ContratoAccesoId == e.ContratoAccesoId && s.TenantOrigenId == e.TenantOrigenId
                               && s.DocumentoOrigenId == e.DocumentoOrigenId && s.VersionEvidencia == e.Version
                               && s.TipoDocumentoId == e.TipoDocumentoId && s.HuellaSha256 == e.HuellaSha256
                               && s.FechaEmision == e.FechaEmision && s.FechaVencimiento == e.FechaVencimiento
                               && e.Estado == EstadoEvidenciaInbound.Aceptada && !e.SoloConclusionAptitud
                           orderby s.SolicitadaEnUtc, s.Id
                           select new
                           {
                               s.Id,
                               s.ContratoAccesoId,
                               s.ParticipacionId,
                               s.TenantOrigenId,
                               s.DocumentoOrigenId,
                               s.TipoDocumentoId,
                               s.RequisitoId,
                               s.RevisionId,
                               s.VersionEvidencia,
                               s.SolicitadaEnUtc,
                               e.TrabajadorOrigenId,
                               e.FechaEmision,
                               e.FechaVencimiento,
                               e.SubidoEnUtc
                           }).ToListAsync(ct);

        foreach (var grupo in filas.GroupBy(s => s.ContratoAccesoId))
        {
            if (!actuales.TryGetValue(grupo.Key, out var contrato) || contrato.TenantContratistaId is not { } tec
                || contrato.ParticipacionVigenteDe(tec, hoy) is not { } participacion)
                continue;

            var documentos = originales[grupo.Key].ToLookup(d => d.DocumentoId);
            Dictionary<(EntidadRequisito, Guid?), Dictionary<Guid, NivelExigido>> porSujeto = [];
            foreach (var s in grupo)
            {
                ct.ThrowIfCancellationRequested();
                if (tec != s.TenantOrigenId || participacion.Id != s.ParticipacionId
                    || !participacion.AdmiteSubida(s.SubidoEnUtc)
                    || documentos[s.DocumentoOrigenId].ToArray() is not [var original]
                    || original.SoloConclusionAptitud || original.TrabajadorId != s.TrabajadorOrigenId
                    || original.FechaEmision != s.FechaEmision || original.FechaVencimiento != s.FechaVencimiento
                    || original.SubidoUtc != s.SubidoEnUtc
                    || catalogo.Resolver(original) is not { RevelaSalud: false, SoloConclusionAptitud: false } tipo
                    || tipo.Id != s.TipoDocumentoId)
                    continue;

                var entidad = original.TrabajadorId is null ? EntidadRequisito.Empresa : EntidadRequisito.Trabajador;
                var sujeto = (entidad, original.TrabajadorId);
                if (!porSujeto.TryGetValue(sujeto, out var niveles))
                    porSujeto[sujeto] = niveles = exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, entidad, original.TrabajadorId)
                        .SelectMany(p => p.Niveles).Where(n => n.Requisito is not null).ToDictionary(n => n.Requisito!.Id);
                if (!niveles.TryGetValue(s.RequisitoId, out var nivel) || nivel.Requisito is not { } requisito || !nivel.TiposQueLoCubren.Contains(tipo.Id)
                    || requisito.HistorialEdiciones.Revisiones.LastOrDefault(v => v.TambienExistentes)?.RevisionAplicadaId != s.RevisionId
                    || exigencias.ReservadoPorTipo(nivel, reservados[(contrato.Id, tec, original.TrabajadorId)]))
                    continue;

                var clave = (contrato.Id, original.DocumentoId);
                if (!resultado.TryGetValue(clave, out var lista))
                    resultado[clave] = lista = [];
                var tolerancia = exigencias.Tipo(requisito.TipoDocumentoId) is { } pedido && ReglaToleranciaRequisito.AdmiteTolerancia(pedido)
                    && exigencias.Tipo(tipo.Id) is { } aportado && ReglaToleranciaRequisito.AdmiteTolerancia(aportado)
                    ? nivel.ToleranciaDias : 0;
                lista.Add(new(s.Id, requisito.Id, s.RevisionId, s.VersionEvidencia, s.SolicitadaEnUtc,
                    requisito.Criterio, nivel.Vigencias, tolerancia, nivel.BloqueaAcceso, nivel.BloqueaPago));
            }
        }

        return resultado;
    }
}
