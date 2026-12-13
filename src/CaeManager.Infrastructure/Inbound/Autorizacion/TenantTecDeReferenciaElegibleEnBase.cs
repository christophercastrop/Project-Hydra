using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ITenantTecDeReferenciaElegible" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tenant_tec_elegible_para_contrato</c> de la migración
/// <c>AnadeVinculoContratoPorCifInbound</c> (redefinida por <c>AcotaLecturasYReferenciaInbound</c>, que exige una referencia
/// sin estado final) y no por EF: el Tenant TEC de la referencia no es legible bajo la RLS del Tenant
/// TCE, y la aplicación no lo necesita. Solo pasa el contrato de referencia; el Tenant TCE lo toma la función del contexto
/// firmado. Es una lectura sin traza ni contador, así que puede ir dentro o fuera de una transacción.
/// <para>
/// Traduce a «no elegible» solo el 42501 que lanza la propia función (sin contexto firmado o sin la línea Inbound vigente):
/// falla cerrada y el atajo no vincula. Ese 42501 se reconoce por su contexto de PL/pgSQL (<see cref="PostgresException.Where"/>
/// nombra la función), no por el texto del mensaje. El 42501 de «permission denied for function» (al runtime le falta el
/// <c>EXECUTE</c>, un despliegue mal hecho) no lleva ese contexto y se propaga, como cualquier otro error: tragárselo haría
/// que el atajo respondiera «sin coincidencia» para siempre sin que nadie lo viera.
/// </para>
/// </remarks>
public class TenantTecDeReferenciaElegibleEnBase(CaeManagerDbContext dbContext) : ITenantTecDeReferenciaElegible
{
    private const string SinPermiso = "42501";
    private const string Funcion = "app_inbound_tenant_tec_elegible_para_contrato";

    public async Task<bool> EsElegibleAsync(Guid contratoReferenciaId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await dbContext.Database
                .SqlQuery<bool>($"SELECT app_inbound_tenant_tec_elegible_para_contrato({contratoReferenciaId}) AS \"Value\"")
                .SingleAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == SinPermiso && LaNiegaLaFuncion(ex))
        {
            return false;
        }
    }

    // «PL/pgSQL function [public.]app_inbound_tenant_tec_elegible_para_contrato(uuid) line N at RAISE»: con search_path fijo
    // en la función, PostgreSQL puede calificar el nombre con el esquema, así que se busca el nombre y no la línea entera.
    private static bool LaNiegaLaFuncion(PostgresException ex) =>
        ex.Where is { } donde
        && donde.Contains("PL/pgSQL function", StringComparison.Ordinal)
        && donde.Contains($"{Funcion}(", StringComparison.Ordinal);
}
