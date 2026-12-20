using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Persistence;

public sealed class DevolucionesFormularioCentroTec(CaeManagerDbContext db) : IDevolucionesFormularioCentroTec
{
    public bool AdmiteOperacionIndependiente =>
        db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null;

    private sealed class FilaCopia
    {
        public Guid Id { get; init; }
        public DateTime GeneradoEnUtc { get; init; }
        public string Idioma { get; init; } = string.Empty;
        public int NumeroVersion { get; init; }
        public bool EdicionAnterior { get; init; }
        public bool ConAvisos { get; init; }
        public Guid[] Trabajadores { get; init; } = [];
        public Guid? DevolucionId { get; init; }
        public int? VersionDevuelta { get; init; }
        public DateTime? SubidoEnUtc { get; init; }
    }

    public async Task<PaginaCopiasFormularioTec> ListarAsync(Guid tenantTecId, ObtenerCopiasFormularioCentroTecQuery consulta, CancellationToken ct)
    {
        const int tamano = 25;
        var fecha = consulta.AntesDe?.GeneradoEnUtc;
        var id = consulta.AntesDe?.GeneracionId;
        var trabajador = consulta.TrabajadorId;
        var filas = await db.Database
            .SqlQuery<FilaCopia>($"""
                SELECT g."Id", g."GeneradoEnUtc", g."Idioma", g."NumeroVersion", v."EdicionAnterior", g."ConAvisos",
                       ARRAY(SELECT a."TrabajadorId" FROM public."AsignacionesTrabajadorContratoAcceso" a
                              WHERE a."TenantId" = g."TenantId" AND a."Id" = ANY(g."Asignaciones")
                              ORDER BY array_position(g."Asignaciones", a."Id")) AS "Trabajadores",
                       d."Id" AS "DevolucionId", d."NumeroVersion" AS "VersionDevuelta", d."SubidoEnUtc"
                  FROM public."GeneracionesFormularioCentroTec" g
                  JOIN LATERAL public.app_inbound_tec_copia_devolvible(g."Id") v ON true
                  LEFT JOIN LATERAL (
                      SELECT u."Id", u."NumeroVersion", u."SubidoEnUtc"
                        FROM public."DevolucionesFormularioCentroTec" u
                       WHERE u."TenantId" = g."TenantId" AND u."GeneracionId" = g."Id"
                       ORDER BY u."NumeroVersion" DESC LIMIT 1
                  ) d ON true
                 WHERE g."TenantId" = {tenantTecId} AND g."ContratoAccesoId" = {consulta.ContratoAccesoId}
                   AND g."RequisitoId" = {consulta.RequisitoId}
                   AND ({fecha}::timestamptz IS NULL OR (g."GeneradoEnUtc", g."Id") < ({fecha}::timestamptz, {id}::uuid))
                   AND ({trabajador}::uuid IS NULL OR EXISTS (
                       SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" a
                        WHERE a."TenantId" = g."TenantId" AND a."Id" = ANY(g."Asignaciones")
                          AND a."TrabajadorId" = {trabajador}::uuid))
                 ORDER BY g."GeneradoEnUtc" DESC, g."Id" DESC LIMIT {tamano + 1}
                """).ToListAsync(ct);
        var pagina = filas.Take(tamano).Select(f => new CopiaFormularioTecDto(f.Id, f.GeneradoEnUtc, f.Idioma, f.NumeroVersion,
            f.EdicionAnterior, f.ConAvisos, f.Trabajadores, f.DevolucionId, f.VersionDevuelta, f.SubidoEnUtc)).ToArray();
        return new(pagina, filas.Count > tamano ? new(pagina[^1].GeneradoEnUtc, pagina[^1].GeneracionId) : null);
    }

    public async Task<EstadoDevolucionCentroTec?> ObtenerAsync(Guid generacionId, CancellationToken ct)
    {
        var ediciones = db.Database
            .SqlQuery<bool>($"SELECT \"EdicionAnterior\" AS \"Value\" FROM public.app_inbound_tec_copia_devolvible({generacionId})");
        // Vigencia, copia y última devolución deben corresponder a la misma lectura de PostgreSQL.
        var filas = await (from copia in db.Set<GeneracionFormularioCentroTec>().AsNoTracking()
                           where copia.Id == generacionId
                           from anterior in ediciones
                           from ultima in db.Set<DevolucionFormularioCentroTec>().AsNoTracking()
                               .Where(d => d.GeneracionId == copia.Id && d.TenantId == copia.TenantId)
                               .OrderByDescending(d => d.NumeroVersion).Take(1).DefaultIfEmpty()
                           select new EstadoDevolucionCentroTec(copia, ultima, anterior))
            .AsSingleQuery().Take(2).ToListAsync(ct);
        return filas.Count == 1 ? filas[0] : null;
    }

    public async Task<bool> GuardarAsync(DevolucionFormularioCentroTec devolucion, CancellationToken ct)
    {
        db.Add(devolucion);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        { SqlState: "23505", ConstraintName: "UX_DevolucionFormularioTec_Version" }
            or PostgresException { SqlState: "23514", ConstraintName: "CK_DevolucionFormularioTec_Vigencia" })
        {
            return false;
        }
    }
}
