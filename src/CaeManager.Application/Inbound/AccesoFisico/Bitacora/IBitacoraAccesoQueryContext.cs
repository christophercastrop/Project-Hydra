using CaeManager.Domain.Inbound.AccesoFisico;

namespace CaeManager.Application.Inbound.AccesoFisico.Bitacora;

/// <summary>Lectura de la bitácora de control de acceso físico (AF-08). Solo lectura: las filas las escribe AF-06b.</summary>
public interface IBitacoraAccesoQueryContext
{
    IQueryable<RegistroAcceso> RegistrosAcceso { get; }
    IQueryable<Guid> EntradasConCredencialEmitida(Guid centroId);

    /// <summary>
    /// El documento de identidad copiado en esas credenciales. Lo pide solo el informe de permanencia, para los Trabajadores que
    /// ningún otro dato distingue, y de él no saca más que las últimas cifras (minimización).
    /// </summary>
    IQueryable<DocumentoDeCredencial> DocumentosDeCredencial(IReadOnlyCollection<Guid> credencialIds);
}

public sealed record DocumentoDeCredencial(Guid CredencialId, string? DocumentoIdentidad);

public static class OrdenRegistroAcceso
{
    /// <summary>
    /// Se aplica antes de acotar las fechas. Una rectificación posterior también corrige el histórico. Basta con la entrada que
    /// cita: que sea una rectificación, del mismo Centro y del mismo Trabajador, lo exige la base al guardarla, y repetirlo aquí
    /// aparta a PostgreSQL del índice único de rectificaciones.
    /// </summary>
    public static IQueryable<RegistroAcceso> MovimientosEfectivos(this IQueryable<RegistroAcceso> todos) =>
        todos.Where(e => e.Tipo != TipoRegistroAcceso.Rectificacion
            && !todos.Any(r => r.TenantId == e.TenantId && r.EntradaRectificadaId == e.Id));

    /// <summary>Orden total por Trabajador y Centro, también para los empates de las filas históricas.</summary>
    public static IOrderedQueryable<RegistroAcceso> MasRecientesPrimero(this IQueryable<RegistroAcceso> registros) =>
        registros.OrderByDescending(r => r.OcurridoEnUtc)
            .ThenByDescending(r => r.HoraCorregida)
            .ThenByDescending(r => r.RegistradoEnUtc)
            .ThenByDescending(r => r.Id);
}
