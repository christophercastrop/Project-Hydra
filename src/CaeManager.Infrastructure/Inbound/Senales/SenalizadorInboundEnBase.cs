using CaeManager.Application.Inbound.Senales;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Inbound.Senales;

/// <inheritdoc cref="ISenalizadorInbound" />
/// <remarks>
/// Entrega inmediata por la función <c>SECURITY DEFINER</c> <c>app_inbound_senalar(p_tipo, p_id)</c> de la migración <c>AnadeSenalesInbound</c>
/// y no por EF: la señal es del Tenant TCE y el runtime no tiene INSERT sobre <c>SenalesInbound</c>. Mismo patrón que
/// <see cref="Autorizacion.LectorRequerimientosTecEnBase"/>: solo pasa el tipo y el id, parametrizados por EF; el Tenant TEC y
/// el usuario los toma la función del contexto firmado, y sin él falla (42501). Cualquier error se propaga.
/// <para>
/// La función solo inserta (no deja traza de lectura ni toma candados), así que puede ir dentro de una transacción, y entonces
/// la señal se confirma o se deshace con lo que la provocó. Pero en PostgreSQL una sentencia que falla aborta la transacción
/// entera: dentro de la de EF va en un SAVEPOINT, para que un fallo de la señal no arrastre lo que el llamante ya escribió. En
/// una transacción ambiental (System.Transactions), donde no hay SAVEPOINT de EF, se rechaza antes de llamar.
/// </para>
/// <para>
/// La estrategia de reintentos puede repetir la llamada si la conexión cae tras el commit implícito: la función es idempotente
/// mientras la señal siga sin procesar, así que no duplica.
/// </para>
/// </remarks>
public class SenalizadorInboundEnBase(CaeManagerDbContext dbContext) : ISenalizadorInbound
{
    private const string DocumentoSubido = "DocumentoSubido";
    private const string PerfilTrabajadorCambiado = "PerfilTrabajadorCambiado";
    private const string PuntoDeLaSenal = "senal_inbound";

    // El efecto y la marca del suscriptor se confirman juntos. Un fallo debe abortar esta transacción.
    public Task RecuperarSenalAsync(Guid eventoId, CancellationToken cancellationToken) =>
        dbContext.Database.ExecuteSqlAsync($"SELECT public.app_inbound_recuperar_senal({eventoId})", cancellationToken);

    public async Task SenalarDocumentoSubidoAsync(Guid documentoId, CancellationToken cancellationToken = default)
    {
        if (documentoId == Guid.Empty)
            throw new ArgumentException("La señal necesita el id del Documento.", nameof(documentoId));

        await EmitirAsync(DocumentoSubido, documentoId, cancellationToken);
    }

    // La función solo emite este tipo en READ COMMITTED (25000 si no): dentro de una transacción de EF en otro aislamiento, el
    // fallo queda en el SAVEPOINT y se propaga, como cualquier otro.
    public async Task SenalarPerfilTrabajadorCambiadoAsync(Guid trabajadorId, CancellationToken cancellationToken = default)
    {
        if (trabajadorId == Guid.Empty)
            throw new ArgumentException("La señal necesita el id del Trabajador.", nameof(trabajadorId));

        await EmitirAsync(PerfilTrabajadorCambiado, trabajadorId, cancellationToken);
    }

    private async Task EmitirAsync(string tipo, Guid objetoId, CancellationToken cancellationToken)
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "La señal Inbound no puede ir en una transacción ambiental: un fallo abortaría la transacción del llamante " +
                "y no hay SAVEPOINT que lo aísle. Llámala fuera de ella o dentro de una transacción de EF.");

        if (dbContext.Database.CurrentTransaction is not { } transaccion)
        {
            await SenalarAsync(tipo, objetoId, cancellationToken);
            return;
        }

        await transaccion.CreateSavepointAsync(PuntoDeLaSenal, cancellationToken);
        try
        {
            await SenalarAsync(tipo, objetoId, cancellationToken);
        }
        catch
        {
            await transaccion.RollbackToSavepointAsync(PuntoDeLaSenal, CancellationToken.None);
            throw;
        }

        await transaccion.ReleaseSavepointAsync(PuntoDeLaSenal, cancellationToken);
    }

    // El tipo es una de las dos constantes de arriba; va parametrizado por EF igual que el id.
    private Task SenalarAsync(string tipo, Guid objetoId, CancellationToken cancellationToken) =>
        dbContext.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({tipo}, {objetoId})", cancellationToken);
}
