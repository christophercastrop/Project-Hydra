using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Domain.Contactos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Contactos;

public sealed class NombresDeEmpresaPropia(IContactosAgendaQueryContext contactos, IEmpresasQueryContext empresas,
    ITenantActual tenant) : INombresDeEmpresaPropia
{
    public async Task<NombresParaPlantilla> ObtenerAsync(Guid empresaId, bool representanteLegal, bool responsablePrl, CancellationToken ct)
    {
        if ((!representanteLegal && !responsablePrl) || tenant.TenantId is not { } propietario || propietario == Guid.Empty)
            return new(null, null);
        var nombres = await (from c in contactos.ContactosAgenda
                             join r in contactos.ContactosAgendaRoles on c.Id equals r.ContactoAgendaId
                             join e in empresas.Empresas on c.EmpresaId equals e.Id
                             where e.TenantId == propietario && e.Id == empresaId && e.EsPropia && !e.EstaEliminado
                                && c.TenantId == propietario && !c.EstaEliminado
                                && (responsablePrl && r.Rol == RolContacto.ResponsablePrl
                                    || representanteLegal && r.Rol == RolContacto.RepresentanteLegal)
                             select new { r.Rol, c.Nombre }).ToListAsync(ct);
        string? Unico(RolContacto rol)
        {
            var valores = nombres.Where(n => n.Rol == rol).ToArray();
            return valores.Length == 1 ? valores[0].Nombre : null;
        }
        return new(Unico(RolContacto.RepresentanteLegal), Unico(RolContacto.ResponsablePrl));
    }
}
