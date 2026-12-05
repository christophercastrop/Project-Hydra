using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Inbound.Autorizacion;

/// <inheritdoc cref="ITenantTecDeReferenciaElegible" />
/// <remarks>
/// Por la función <c>SECURITY DEFINER</c> <c>app_inbound_tenant_tec_elegible_para_contrato</c> de la migración
/// <c>AnadeVinculoContratoPorCifInbound</c> y no por EF: el Tenant TEC de la referencia no es legible bajo la RLS del Tenant
/// TCE, y la aplicación no lo necesita. Solo pasa el contrato de referencia; el Tenant TCE lo toma la función del contexto
/// firmado. Es una lectura sin traza ni contador, así que puede ir dentro o fuera de una transacción. Traduce 42501 (sin
/// contexto firmado o sin la línea Inbound vigente) a «no elegible»: falla cerrada y el atajo no vincula. Cualquier otro error
/// se propaga.
/// </remarks>
public class TenantTecDeReferenciaElegibleEnBase(CaeManagerDbContext dbContext) : ITenantTecDeReferenciaElegible
{
    private const string SinPermiso = "42501";

    public async Task<bool> EsElegibleAsync(Guid contratoReferenciaId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await dbContext.Database
                .SqlQuery<bool>($"SELECT app_inbound_tenant_tec_elegible_para_contrato({contratoReferenciaId}) AS \"Value\"")
                .SingleAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == SinPermiso)
        {
            return false;
        }
    }
}
