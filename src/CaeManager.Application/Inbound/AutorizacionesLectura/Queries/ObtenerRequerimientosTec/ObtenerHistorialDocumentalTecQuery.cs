using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

/// <summary>Originales generales del Tenant TEC que corresponden al sujeto y tipo. No acredita su entrega a un Centro.</summary>
[AreaDelEncargo("AutorizacionesLectura")]
public sealed record ObtenerHistorialDocumentalTecQuery(Guid ContratoAccesoId, Guid RequerimientoId)
    : IRequest<IReadOnlyList<VersionDocumentalTecDto>>;

public sealed record VersionDocumentalTecDto(Guid DocumentoId, Guid Version, DateTime CreadoEnUtc,
    DateOnly FechaEmision, DateOnly? FechaVencimiento, DateTime? SustituidoEnUtc, bool ConArchivo);

internal static class HistorialDocumentalTec
{
    // Sirve también para identificar la evidencia que conserva el Tenant TCE al sustituir el original.
    public static IQueryable<Documento> Versiones(IDocumentosQueryContext documentos) =>
        documentos.Documentos.AsNoTracking().Where(d => !d.EstaEliminado && d.AnonimizadoEnUtc == null && !d.EsRenuncia);
}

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
        var consulta = HistorialDocumentalTec.Versiones(documentos)
            .Where(d => d.TenantId == propietario && d.TipoDocumentoId == origen.Tipo
                && d.TrabajadorId == origen.Trabajador && d.EmpresaId == origen.Empresa)
            .OrderByDescending(d => d.CreadoEnUtc).ThenByDescending(d => d.Id)
            .Select(d => new VersionDocumentalTecDto(d.Id, d.Version, d.CreadoEnUtc, d.FechaEmision, d.FechaVencimiento,
                d.SustituidoEnUtc, d.ArchivoUrl != null));
        var versiones = await consulta.ToListAsync(ct);
        if (versiones.Count == 0 || await ResolverAsync() != origen)
            return [];
        var actuales = await consulta.ToListAsync(ct);
        return versiones.SequenceEqual(actuales) && await PermitidoAsync() ? actuales : [];

        async Task<(Guid Tipo, Guid? Trabajador, Guid? Empresa)?> ResolverAsync()
        {
            invalidador.Invalidar();
            if (!await PermitidoAsync())
                return null;
            var filas = await mediador.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false)
            { ContratoDelPlanId = request.ContratoAccesoId }, ct);
            var visibles = filas.Where(r => r.ContratoAccesoId == request.ContratoAccesoId && r.Id == request.RequerimientoId)
                .Take(2).ToArray();
            if (visibles.Length != 1 || visibles[0] is not { AdmiteSubida: true, EsAptitudMedica: false } fila
                || fila.SujetoId == Guid.Empty || fila.Sujeto is not (SujetoRequerimientoTec.Trabajador or SujetoRequerimientoTec.Empresa))
                return null;
            var candidatos = await tipos.TiposDocumento.AsNoTracking()
                .Where(t => t.Nombre == fila.TipoDocumentoNombre && t.TenantId == propietario)
                .Select(TipoPropioParaRequerimientoTec.Proyeccion).ToListAsync(ct);
            var tipo = CriterioSubidaRequerimientoTec.ResolverTipoPropio(candidatos, fila.TipoDocumentoNombre, fila.Sujeto);
            if (tipo.EsFallido || candidatos.Any(t => t.Id == tipo.Valor && t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud))
                return null;
            Guid? trabajador = fila.Sujeto == SujetoRequerimientoTec.Trabajador ? fila.SujetoId : null;
            Guid? empresa = trabajador is null ? fila.SujetoId : null;
            invalidador.Invalidar();
            var visible = trabajador is { } persona
                ? await alcance.TrabajadorVisibleAsync(persona, ct)
                : empresa is { } propia && await alcance.EmpresaVisibleAsync(propia, ct);
            if (!visible || !await PermitidoAsync())
                return null;
            return (tipo.Valor, trabajador, empresa);
        }

        async Task<bool> PermitidoAsync() => tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            && await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario)
            && !await GuardaD12.HayImpersonacionAsync(auditoria);
    }
}
