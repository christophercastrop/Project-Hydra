using CaeManager.Domain.Configuracion;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Persistence.Repositories;

public class ParametroSistemaRepository(CaeManagerDbContext dbContext) : IParametroSistemaRepository
{
    /// <summary>
    /// La fila vigente, con seguimiento para poder actualizarla. En un circuito de Blazor el contexto vive todo el circuito:
    /// si otro usuario cambió los umbrales, EF devolvería la instancia ya rastreada con los valores viejos y un
    /// <c>Actualizar</c> a valores iguales a esa copia no emitiría ningún UPDATE aunque la base tenga otros. Por eso se
    /// refrescan los valores desde la base cuando la instancia está sin cambios pendientes.
    /// </summary>
    public async Task<ParametroSistema> ObtenerAsync(CancellationToken cancellationToken = default)
    {
        var parametros = await dbContext.ParametrosSistema.SingleAsync(cancellationToken);

        var entrada = dbContext.Entry(parametros);
        if (entrada.State == EntityState.Unchanged)
            await entrada.ReloadAsync(cancellationToken);

        return parametros;
    }

    /// <remarks>
    /// Sin condición en el WHERE más allá del filtro del Tenant actual, para que la sentencia bloquee la fila también
    /// cuando no acorta: el guardado posterior del plazo no puede cruzarse con otro cambio. La comparación va dentro del
    /// SET y la evalúa PostgreSQL sobre la versión confirmada tras esperar el bloqueo. No pasa por
    /// <c>AuditoriaInterceptor</c>: la subida se deduce del registro del acortamiento que deja el guardado del plazo.
    /// </remarks>
    public async Task<bool> SubirGeneracionPoliticaExtensionSiAcortaAsync(
        int? minutosInactividadSesion, CancellationToken cancellationToken = default)
    {
        // ObtenerAsync solo recarga una fila limpia. Una edición pendiente del circuito impediría
        // comparar con la base y SaveChanges podría incluir ajustes ajenos a este comando.
        if (dbContext.ChangeTracker.Entries<ParametroSistema>().Any(e => e.State != EntityState.Unchanged))
            throw new InvalidOperationException("Hay ajustes pendientes de guardar en el contexto de datos.");

        var filas = await dbContext.ParametrosSistema.ExecuteUpdateAsync(s =>
        {
            if (minutosInactividadSesion is { } minutos)
                s.SetProperty(p => p.GeneracionPoliticaExtension,
                    p => p.MinutosInactividadSesion > minutos
                        ? p.GeneracionPoliticaExtension + 1
                        : p.GeneracionPoliticaExtension);
            else
                // Solo el bloqueo de la fila. El cambio efectivo y su auditoría pasan por SaveChanges.
                s.SetProperty(p => p.ExigeSegundoFactorTodosLosPerfiles, p => p.ExigeSegundoFactorTodosLosPerfiles);
        }, cancellationToken);

        return filas == 1;
    }

    public void Agregar(ParametroSistema parametro) => dbContext.ParametrosSistema.Add(parametro);
}
