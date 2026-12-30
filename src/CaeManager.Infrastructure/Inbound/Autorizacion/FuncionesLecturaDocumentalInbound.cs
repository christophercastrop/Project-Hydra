using System.Linq.Expressions;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <summary>Solo construye expresiones para el lector guardado. No recibe ningún contexto ni ejecuta consultas.</summary>
public abstract class FuncionesLecturaDocumentalInbound
{
    protected FuncionesLecturaDocumentalInbound()
    {
        if (GetType().Assembly != typeof(FuncionesLecturaDocumentalInbound).Assembly)
            throw new InvalidOperationException("Las expresiones documentales son exclusivas del lector Inbound.");
    }

    private static IQueryable<FilaAutorizacionContrato> Autorizacion(Guid contratoAccesoId) =>
        throw new InvalidOperationException("La autorización solo se evalúa en PostgreSQL.");

    private static IQueryable<FilaDocumentoContrato> Documentos(Guid contratoAccesoId) =>
        throw new InvalidOperationException("El listado solo se evalúa en PostgreSQL.");

    private static IQueryable<FilaDocumentoContrato> DocumentosConCadena(Guid contratoAccesoId) =>
        throw new InvalidOperationException("La cadena solo se evalúa en PostgreSQL.");

    private static bool BloquearTrabajador(Guid tenantOrigen, Guid contratoId, Guid documentoId, Guid trabajadorId) =>
        throw new InvalidOperationException("El bloqueo solo se ejecuta en PostgreSQL.");

    internal static void MapearLecturaDocumentalInbound(ModelBuilder builder)
    {
        builder.Entity<FilaAutorizacionContrato>().HasNoKey().ToTable((string?)null);
        builder.Entity<FilaDocumentoContrato>().HasNoKey().ToTable((string?)null);
        builder.HasDbFunction(() => Autorizacion(default)).HasSchema("public").HasName("app_inbound_autorizacion_del_contrato");
        builder.HasDbFunction(() => Documentos(default)).HasSchema("public").HasName("app_inbound_documentos_autorizados_v2");
        builder.HasDbFunction(() => DocumentosConCadena(default)).HasSchema("public").HasName("app_inbound_documentos_autorizados_v3");
        builder.HasDbFunction(() => BloquearTrabajador(default, default, default, default))
            .HasSchema("public").HasName("app_inbound_bloquear_trabajador_del_documento");
    }

    // Partir de los ids parametrizados evita que la RLS de ContratosAcceso oculte un contexto sin firma.
    // MultipleParameters y no Parameter: EF 10 con Npgsql no traduce unnest junto a una función tabular en FromExpression.
    // El lector acota ambos juegos de parámetros por lotes antes de construir las expresiones.
    protected Expression<Func<IQueryable<Guid>>> ContratosVigentes(Guid[] ids) =>
        () => from id in EF.MultipleParameters(ids).AsQueryable()
              from autorizacion in Autorizacion(id)
              where autorizacion.VigenteHoy
              select id;

    protected IQueryable<bool> BloqueoDelOriginal(IQueryable<ContratoAcceso> contratos,
        Guid tenantOrigen, Guid contratoId, Guid documentoId, Guid trabajadorId) =>
        from c in contratos
        where c.Id == contratoId
        select BloquearTrabajador(tenantOrigen, c.Id, documentoId, trabajadorId);

    // La consulta parte del contrato visible por RLS. Solo proyecta el número del original autorizado.
    protected IQueryable<string?> NumeroDelOriginal(IQueryable<ContratoAcceso> contratos,
        Guid contratoId, Guid documentoId, Guid trabajadorId) =>
        from c in contratos
        where c.Id == contratoId
        from d in Documentos(c.Id)
        where d.DocumentoId == documentoId && d.TrabajadorId == trabajadorId
        select d.TrabajadorDni;

    protected Expression<Func<IQueryable<DocumentoPorContrato>>> Originales(Guid[] ids) =>
        () => from id in EF.MultipleParameters(ids).AsQueryable()
              from d in Documentos(id)
              orderby id, d.TrabajadorId != null, d.TrabajadorId, d.TipoDocumentoNombre, d.FechaEmision, d.DocumentoId
              select new DocumentoPorContrato(id, new DocumentoInboundDto(
                  d.DocumentoId, d.TrabajadorId, d.TrabajadorNombre, d.TrabajadorApellidos, d.TrabajadorDni, d.TipoDocumentoNombre,
                  d.FechaEmision, d.FechaVencimiento, (EstadoVigenciaDocumento)d.EstadoVigencia, d.SoloConclusionAptitud,
                  d.SubidoPorQuienLee, d.SubidoUtc)
              {
                  AmbitoOriginal = (AmbitoDocumentoRequisito)d.AmbitoOriginal,
                  EvidenciaAnteriorId = d.EvidenciaAnteriorId
              });

    protected Expression<Func<IQueryable<DocumentoPorContrato>>> OriginalesConCadena(Guid[] ids) =>
        () => from id in EF.MultipleParameters(ids).AsQueryable()
              from d in DocumentosConCadena(id)
              select new DocumentoPorContrato(id, new DocumentoInboundDto(
                  d.DocumentoId, d.TrabajadorId, d.TrabajadorNombre, d.TrabajadorApellidos, d.TrabajadorDni, d.TipoDocumentoNombre,
                  d.FechaEmision, d.FechaVencimiento, (EstadoVigenciaDocumento)d.EstadoVigencia, d.SoloConclusionAptitud,
                  d.SubidoPorQuienLee, d.SubidoUtc)
              {
                  AmbitoOriginal = (AmbitoDocumentoRequisito)d.AmbitoOriginal,
                  EvidenciaAnteriorId = d.EvidenciaAnteriorId
              });

    protected sealed record DocumentoPorContrato(Guid ContratoAccesoId, DocumentoInboundDto Documento);

    private sealed class FilaAutorizacionContrato
    {
        public bool VigenteHoy { get; init; }
    }

    private sealed class FilaDocumentoContrato
    {
        public Guid DocumentoId { get; init; }
        public Guid? TrabajadorId { get; init; }
        public string? TrabajadorNombre { get; init; }
        public string? TrabajadorApellidos { get; init; }
        public string? TrabajadorDni { get; init; }
        public string TipoDocumentoNombre { get; init; } = string.Empty;
        public DateOnly FechaEmision { get; init; }
        public DateOnly? FechaVencimiento { get; init; }
        public int EstadoVigencia { get; init; }
        public bool SoloConclusionAptitud { get; init; }
        public bool SubidoPorQuienLee { get; init; }
        public DateTime SubidoUtc { get; init; }
        public int AmbitoOriginal { get; init; }
        public Guid? EvidenciaAnteriorId { get; init; }
    }
}
