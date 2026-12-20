using CaeManager.Application.Tenants.Encargo;
using MediatR;

namespace CaeManager.Application.Common;

public sealed record ReferenciaAdjuntoRecibido(Guid ConversacionId, Guid AdjuntoId, Guid Version);

/// <summary>Fecha de ingesta del PDF declarado. No certifica contenido, identidad del remitente ni fecha de envío.</summary>
public sealed record ProcedenciaAdjuntoDto(ReferenciaAdjuntoRecibido Referencia, Guid MensajeId, DateTime FechaIngestaUtc);

[AreaDelEncargo("Comunicaciones")]
public sealed record ObtenerProcedenciaAdjuntoQuery(Guid TenantPropietarioId, Guid EmpresaId, ReferenciaAdjuntoRecibido Referencia)
    : IRequest<ProcedenciaAdjuntoDto?>;
