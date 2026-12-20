using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.ConfiguracionCentro;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class LectorPreparacionCentro(CaeManagerDbContext db, ILectorPlanificacionCentro plan,
    ILectorMatrizConcurrencia matrices, IPublicacionesFormularioCentro formularios, IDirectorioUsuariosService directorio)
    : ILectorPreparacionCentro
{
    public async Task<PreparacionCentroDto> LeerAsync(Guid tenant, Guid centro, Guid clienteEmpresarial,
        bool incluirReglas, CancellationToken ct)
    {
        var requisitos = await (
            from p in db.PlantillasRequisitos.AsNoTracking()
            join r in db.RequisitosPlantilla.AsNoTracking() on p.Id equals r.PlantillaId
            where p.TenantId == tenant && r.TenantId == tenant && p.Activa && !p.EstaEliminado && r.Activo
                && ((p.Tipo == TipoPlantillaRequisitos.DeCentro && p.CentroId == centro)
                    || (p.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial && p.ClienteEmpresarialId == clienteEmpresarial))
            select new { p.Tipo, Disponible = db.TiposDocumento.Any(t => t.Id == r.TipoDocumentoId && !t.Archivado) })
            .ToListAsync(ct);

        var publicadas = await db.PublicacionesFormularioCentro.AsNoTracking()
            .Where(p => p.TenantId == tenant && p.CentroId == centro && p.RetiradaEnUtc == null).ToListAsync(ct);
        var vigentes = 0;
        foreach (var grupo in publicadas.GroupBy(p => (p.RequisitoId, p.PlantillaDocumentoVersionId)))
        {
            var origen = await formularios.OrigenAsync(centro, grupo.Key.RequisitoId, grupo.Key.PlantillaDocumentoVersionId, ct);
            if (origen is not null)
                vigentes += grupo.Count(p => p.SigueVigente(origen.Requisitos, origen.Tipo, origen.Plantilla, origen.Version));
        }

        int? configuradas = null;
        if (incluirReglas)
        {
            var actividades = await db.Set<ReglaDocumentalPermisoCentro>().AsNoTracking()
                .Where(r => r.TenantId == tenant && r.CentroId == centro).Select(r => r.ActividadId).Distinct().ToArrayAsync(ct);
            var reglas = await plan.ReglasActualesAsync(centro, actividades, ct);
            configuradas = reglas.Count(r => r.Formacion.Length > 0 || r.EntregaEpi.Length > 0);
        }

        var asignadas = await db.UsuariosControlAccesoCentro.AsNoTracking()
            .Where(a => a.TenantId == tenant && a.CentroId == centro).Select(a => a.UsuarioId).ToListAsync(ct);
        var porteria = asignadas.Count > 0 && (await directorio.ObtenerCuentasActivasConRolAsync(
            tenant, AutoridadSobreCuentas.RolControlAcceso, ct)).Intersect(asignadas).Any();
        var zonas = await plan.ZonasAsync(centro, [], ct);
        var matriz = await matrices.ActualAsync(centro, ct);
        return new PreparacionCentroDto(
            requisitos.Count(r => r.Disponible && r.Tipo == TipoPlantillaRequisitos.DeCentro),
            requisitos.Count(r => r.Disponible && r.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial),
            requisitos.Count(r => !r.Disponible), vigentes, publicadas.Count - vigentes,
            zonas.Count, matriz is not null, configuradas, porteria);
    }
}
