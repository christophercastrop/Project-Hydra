using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ICotejoCifInbound" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> de la migración <c>AnadeCotejoCifInbound</c> y no por EF, con el mismo patrón que
/// <see cref="LectorDocumentosInboundEnBase"/>: solo pasa el CIF, parametrizado por EF; el Tenant TCE y el Usuario los toma la
/// función del contexto firmado. Traduce sus rechazos a <see cref="RespuestaCotejoCif"/> sin añadir información:
/// <list type="bullet">
/// <item>54000 (límite por Usuario o por Tenant TCE): <see cref="ResultadoCotejoCif.LimiteSuperado"/>, sin decir cuál.</item>
/// <item>42501 (sin contexto firmado o sin la línea Inbound vigente): <see cref="ResultadoCotejoCif.Denegado"/>.</item>
/// <item>22023 (identificador sin la forma que espera la función, p. ej. un número de soporte de la TIE): la función lo
/// rechaza antes de trazar y contar, y aquí es «sin coincidencia», igual que un CIF que no existe.</item>
/// </list>
/// Cualquier otro error (también el 25000 de un aislamiento distinto de READ COMMITTED) se propaga: es un fallo, no una
/// respuesta del cotejo.
/// <para>
/// La estrategia de reintentos del contexto (<c>EnableRetryOnFailure</c>) puede repetir la llamada si la conexión cae después
/// del commit implícito de la sentencia y antes de que llegue la respuesta: ese cotejo queda trazado y contado dos veces.
/// Se acepta porque solo cuenta de más (nunca deja un cotejo sin traza ni fuera de los límites) y no revela nada.
/// </para>
/// </remarks>
public class CotejoCifInboundEnBase(CaeManagerDbContext dbContext) : ICotejoCifInbound
{
    private const string LimiteSuperado = "54000";
    private const string SinPermiso = "42501";
    private const string ParametroNoValido = "22023";

    public async Task<RespuestaCotejoCif> CotejarAsync(string cifNormalizado, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cifNormalizado);
        ExigirFueraDeTransaccion();

        List<FilaCotejo> filas;
        try
        {
            filas = await dbContext.Database.SqlQuery<FilaCotejo>($"SELECT * FROM app_inbound_empresa_por_cif({cifNormalizado})").ToListAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == LimiteSuperado)
        {
            return RespuestaCotejoCif.LimiteSuperado;
        }
        catch (PostgresException ex) when (ex.SqlState == SinPermiso)
        {
            return RespuestaCotejoCif.Denegado;
        }
        catch (PostgresException ex) when (ex.SqlState == ParametroNoValido)
        {
            return RespuestaCotejoCif.SinCoincidencia;
        }

        return filas.SingleOrDefault() is { RazonSocial: { } razonSocial, Cif: { } cif }
            ? RespuestaCotejoCif.Coincidencia(razonSocial, cif)
            : RespuestaCotejoCif.SinCoincidencia;
    }

    // La traza y el contador de ConsultasCifInbound los inserta la propia función en la sentencia que da el cotejo. Dentro de
    // una transacción del llamante, su rollback los borraría y quedaría un cotejo sin registro que tampoco cuenta para los
    // límites. Además, un cotejo por transacción es lo que hace que los dos candados de la función no formen ciclo. Se
    // rechaza antes de llamar, tanto la transacción de EF como una ambiental (System.Transactions), en la que Npgsql se alista solo.
    private void ExigirFueraDeTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "El cotejo de CIF deja su traza y su contador en ConsultasCifInbound y no puede ir dentro de una " +
                "transacción: un rollback del llamante borraría la traza de un cotejo que sí se dio. Llámalo fuera de la transacción.");
    }

    // Forma de la fila que devuelve la función: los nombres de propiedad son los de sus columnas de salida.
    private sealed class FilaCotejo
    {
        public string? RazonSocial { get; init; }
        public string? Cif { get; init; }
    }
}
