using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

public sealed class LecturaPerfilAsignadoEnBase(CaeManagerDbContext db) : ILecturaPerfilAsignado
{
    public async Task<DeclaracionAsignada?> LeerAsync(Guid contratoId, Guid trabajadorId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La lectura del Perfil requiere una traza independiente.");
        // La clave del Tenant propietario da como máximo una fila. Si RLS la oculta,
        // DefaultIfEmpty conserva una entrada para que la función compruebe la firma
        // y devuelva 42501 en vez de confundir la falta de contexto con un Perfil ausente.
        var filas = await db.Tenants.Where(t => t.Id == db.TenantPropietarioId)
            .Select(t => (Guid?)t.Id).DefaultIfEmpty()
            .SelectMany(_ => Perfil(contratoId, trabajadorId)).ToListAsync(ct);
        return filas.SingleOrDefault() is { } fila
            ? new(fila.TenantTceId, fila.ContratoId, fila.TenantOrigenId, fila.Dia,
                new(fila.TrabajadorId, fila.CodigoPuesto, fila.CodigosActividades, fila.CodigosRiesgos))
            : null;
    }

    internal async Task<IReadOnlyList<PerfilLeidoParaSimulacion>> LeerLoteAsync(
        (Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La lectura del Perfil requiere una traza independiente.");
        if (db.TenantPropietarioId is not { } tenant || tenant == Guid.Empty)
            throw new InvalidOperationException("Falta el Tenant propietario del contrato de acceso.");
        var contratos = pares.Select(p => p.Contrato).ToArray();
        var personas = pares.Select(p => p.Trabajador).ToArray();
        // Una sola fila del catálogo por lote para no repetir la traza por cada contrato.
        // La función comprueba el contexto firmado, la asignación y el consentimiento por pareja.
        var filas = await db.Tenants.Where(t => t.Id == tenant)
            .SelectMany(t => Perfiles(contratos, personas)).ToListAsync(ct);
        if (filas.Count == 0)
            return [];

        var dia = filas.Select(f => f.Dia).Distinct().Single();
        var revisiones = (await db.CorreccionesPerfilTrabajador.AsNoTracking()
            .Where(c => contratos.Contains(c.ContratoAccesoId) && personas.Contains(c.TrabajadorOrigenId)
                && c.VigenteDesde <= dia)
            .GroupBy(c => new { c.TenantId, c.ContratoAccesoId, c.TenantOrigenId, c.TrabajadorOrigenId })
            .Select(g => g.OrderByDescending(c => c.Revision).First()).ToListAsync(ct))
            .ToDictionary(c => (c.TenantId, c.ContratoAccesoId, c.TenantOrigenId, c.TrabajadorOrigenId));
        var puestos = filas.Select(f => f.CodigoPuesto).Distinct().ToArray();
        var actividades = filas.SelectMany(f => f.CodigosActividades).Distinct().ToArray();
        var riesgos = filas.SelectMany(f => f.CodigosRiesgos).Distinct().ToArray();
        // Igual que en RequisitosDePerfil y app_inbound_capas_de_proceso, la plantilla
        // debe seguir activa. El código declarado puede ser anterior a su retirada
        // del catálogo o, en el caso del puesto, a su incorporación al catálogo.
        var puesto = await db.CatalogoPuestos.Where(p => puestos.Contains(p.Codigo))
            .ToDictionaryAsync(p => p.Codigo, p => p.Id, ct);
        var actividad = await db.CatalogoActividades.Where(a => actividades.Contains(a.Codigo))
            .ToDictionaryAsync(a => a.Codigo, a => a.Id, ct);
        var riesgo = await db.CatalogoRiesgos.Where(r => riesgos.Contains(r.Codigo))
            .ToDictionaryAsync(r => r.Codigo, r => r.Id, ct);

        return filas.Select(f =>
        {
            var correccion = revisiones.GetValueOrDefault((f.TenantTceId, f.ContratoId, f.TenantOrigenId, f.TrabajadorId));
            // Un código sin traducir impide certificar un cálculo incompleto.
            return correccion is { Retirada: false }
                ? new PerfilLeidoParaSimulacion(f.TenantTceId, f.ContratoId, f.TenantOrigenId, f.TrabajadorId,
                    correccion.PuestoId, correccion.ActividadIds, correccion.RiesgoIds)
                : new PerfilLeidoParaSimulacion(f.TenantTceId, f.ContratoId, f.TenantOrigenId, f.TrabajadorId,
                    puesto.GetValueOrDefault(f.CodigoPuesto),
                    f.CodigosActividades.Where(actividad.ContainsKey).Select(a => actividad[a]).ToArray(),
                    f.CodigosRiesgos.Where(riesgo.ContainsKey).Select(r => riesgo[r]).ToArray());
        }).ToList();
    }

    private static IQueryable<Fila> Perfil(Guid contratoId, Guid trabajadorId) =>
        throw new InvalidOperationException("La lectura de Perfil solo se ejecuta en PostgreSQL.");

    private static IQueryable<Fila> Perfiles(Guid[] contratos, Guid[] trabajadores) =>
        throw new InvalidOperationException("La lectura de Perfil solo se ejecuta en PostgreSQL.");

    internal static void Mapear(ModelBuilder builder)
    {
        builder.Entity<Fila>().HasNoKey().ToTable((string?)null);
        builder.HasDbFunction(() => Perfil(default, default)).HasSchema("public").HasName("app_inbound_perfil_asignado");
        builder.HasDbFunction(() => Perfiles(default!, default!)).HasSchema("public").HasName("app_inbound_perfiles_asignados");
    }

    private sealed record Fila(Guid TenantTceId, Guid ContratoId, Guid TenantOrigenId, DateOnly Dia,
        Guid TrabajadorId, string CodigoPuesto, string[] CodigosActividades, string[] CodigosRiesgos);
}
