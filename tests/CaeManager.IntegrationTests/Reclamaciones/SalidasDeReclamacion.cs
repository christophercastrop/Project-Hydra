using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Reclamaciones;

internal static class SalidasDeReclamacion
{
    public static RegistroSalidaAceptada Crear(CaeManagerDbContext contexto) =>
        new(new RegistroAccesoDatoSensibleRepository(contexto, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance),
            new ActorAuditoriaFijoFalso(), new TenantDelContexto(contexto));

    private sealed class TenantDelContexto(CaeManagerDbContext contexto) : ITenantActual
    {
        public Guid? TenantId => contexto.TenantPropietarioId;
    }
}
