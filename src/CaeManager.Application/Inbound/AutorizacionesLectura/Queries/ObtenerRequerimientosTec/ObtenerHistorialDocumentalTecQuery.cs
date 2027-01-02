using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

/// <summary>Originales del Tenant TEC para el mismo sujeto, tipo y destinatario. No acredita su entrega a un Centro.</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public sealed record ObtenerHistorialDocumentalTecQuery(Guid ContratoAccesoId, Guid RequerimientoId)
    : IRequest<IReadOnlyList<VersionDocumentalTecDto>>;

public sealed record VersionDocumentalTecDto(Guid DocumentoId, Guid Version, DateTime CreadoEnUtc,
    DateOnly FechaEmision, DateOnly? FechaVencimiento, DateTime? SustituidoEnUtc, bool ConArchivo);

public sealed class ObtenerHistorialDocumentalTecQueryHandler(IAutorizacionInbound autorizacion,
    ITenantActual tenant, ICurrentUserService usuario, IActorAuditoria auditoria, ISender mediador,
    ITiposDocumentoQueryContext tipos, IDocumentosQueryContext documentos,
    IAlcanceDatosService alcance, IInvalidadorAlcance invalidador)
    : IRequestHandler<ObtenerHistorialDocumentalTecQuery, IReadOnlyList<VersionDocumentalTecDto>>
{
    public async Task<IReadOnlyList<VersionDocumentalTecDto>> Handle(ObtenerHistorialDocumentalTecQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || request.ContratoAccesoId == Guid.Empty || request.RequerimientoId == Guid.Empty
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return [];

        var clave = await ResolverAsync();
        if (clave is not { } origen)
            return [];

        // La descarga vuelve a pasar por ObtenerDocumentoPorIdQuery. No exponer claves, comentarios ni enlaces.
        var tenantDestino = origen.Destino?.TenantTceId;
        var centroDestino = origen.Destino?.CentroId;
        var consulta = SustitucionesInbound.Versiones(documentos)
            .Where(d => d.DestinatarioTenantTceId == tenantDestino && d.DestinatarioCentroTceId == centroDestino)
            .Where(d => !d.EsRenuncia && d.TenantId == propietario && origen.Tipos.Contains(d.TipoDocumentoId)
                && d.TrabajadorId == origen.Trabajador && d.EmpresaId == origen.Empresa)
            .OrderByDescending(d => d.CreadoEnUtc).ThenByDescending(d => d.Id)
            .Select(d => new VersionDocumentalTecDto(d.Id, d.Version, d.CreadoEnUtc, d.FechaEmision, d.FechaVencimiento,
                d.SustituidoEnUtc, d.ArchivoUrl != null));
        var versiones = await consulta.ToListAsync(ct);
        if (versiones.Count == 0 || await ResolverAsync() is not { } despues
            || despues.Destino != origen.Destino || despues.Trabajador != origen.Trabajador || despues.Empresa != origen.Empresa || !despues.Tipos.SequenceEqual(origen.Tipos))
            return [];
        var actuales = await consulta.ToListAsync(ct);
        return versiones.SequenceEqual(actuales) && await PermitidoAsync() ? actuales : [];

        async Task<(List<Guid> Tipos, Guid? Trabajador, Guid? Empresa, DestinatarioDocumento? Destino)?> ResolverAsync()
        {
            invalidador.Invalidar();
            if (!await PermitidoAsync())
                return null;
            var filas = await mediador.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false)
            { ContratoDelPlanId = request.ContratoAccesoId }, ct);
            var visibles = filas.Where(r => r.ContratoAccesoId == request.ContratoAccesoId && r.Id == request.RequerimientoId)
                .Take(2).ToArray();
            if (visibles.Length != 1 || visibles[0] is not { EsAptitudMedica: false } fila
                || !(fila.AdmiteSubida || fila.HistorialSinSubida)
                || fila.SujetoId == Guid.Empty || fila.Sujeto is not (SujetoRequerimientoTec.Trabajador or SujetoRequerimientoTec.Empresa))
                return null;
            var candidatos = (await tipos.TiposDocumento.AsNoTracking()
                .Where(t => t.TenantId == propietario)
                .Select(TipoPropioParaRequerimientoTec.Proyeccion).ToListAsync(ct))
                .Where(t => NombreTipoDocumento.Corresponden(t.Nombre, fila.TipoDocumentoNombre)).ToList();
            var tipo = CriterioSubidaRequerimientoTec.ResolverTipoPropio(candidatos, fila.TipoDocumentoNombre, fila.Sujeto);
            if (tipo.EsFallido || candidatos.Any(t => t.Id == tipo.Valor && t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud))
                return null;
            // Los mismos tipos que cuenta el requerimiento, sin ninguno de salud.
            var delRequerimiento = candidatos.Where(t => t.EsLegiblePara(fila.TipoDocumentoNombre)
                && t.Sensibilidad != SensibilidadDocumental.CategoriaEspecialSalud).Select(t => t.Id).Order().ToList();
            Guid? trabajador = fila.Sujeto == SujetoRequerimientoTec.Trabajador ? fila.SujetoId : null;
            Guid? empresa = trabajador is null ? fila.SujetoId : null;
            invalidador.Invalidar();
            var visible = trabajador is { } persona
                ? await alcance.TrabajadorVisibleAsync(persona, ct)
                : empresa is { } propia && await alcance.EmpresaVisibleAsync(propia, ct);
            if (!visible || !await PermitidoAsync())
                return null;
            return (delRequerimiento, trabajador, empresa, fila.DestinoPropuesto);
        }

        async Task<bool> PermitidoAsync() => tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            && await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario)
            && !await GuardaD12.HayImpersonacionAsync(auditoria);
    }
}
