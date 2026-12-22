using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Visitas.Eventos;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.3/§ 16.7 — el evento de dominio se traduce en una entrada del timeline.</summary>
public class RegistrarEventoVisitaCreadaHandlerTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Registra_el_evento_de_visita_creada_en_la_conversacion()
    {
        var conversacion = new Conversacion("Solicitud de visita");
        var conversacionId = conversacion.Id;
        var visitaId = Guid.NewGuid();
        await using (var siembra = CrearContexto())
        {
            siembra.Conversaciones.Add(conversacion);
            await siembra.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var handler = new RegistrarEventoVisitaCreadaHandler(
                new ConversacionRepository(contexto), new EventoConversacionRepository(contexto), contexto, NullLogger<RegistrarEventoVisitaCreadaHandler>.Instance, contexto);

            await handler.Handle(new VisitaCreadaEvent(conversacionId, visitaId, conversacion.Version), CancellationToken.None);
        }

        await using var lectura = CrearContexto();
        var evento = await lectura.EventosConversacion.SingleAsync(e => e.ConversacionId == conversacionId);

        evento.Tipo.Should().Be(TipoEventoConversacion.VisitaCreada);
        evento.ReferenciaId.Should().Be(visitaId);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == conversacionId)).Version.Should().Be(
            conversacion.Version, "la versión se compara, no se renueva");
    }

    [Fact]
    public async Task No_registra_el_evento_si_la_conversacion_tiene_otra_version_que_la_autorizada()
    {
        var conversacion = new Conversacion("Solicitud de visita");
        await using var contexto = CrearContexto();
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        await new RegistrarEventoVisitaCreadaHandler(
                new ConversacionRepository(contexto), new EventoConversacionRepository(contexto), contexto,
                NullLogger<RegistrarEventoVisitaCreadaHandler>.Instance, contexto)
            .Handle(new VisitaCreadaEvent(conversacion.Id, Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);

        await using var lectura = CrearContexto();
        (await lectura.EventosConversacion.CountAsync(e => e.ConversacionId == conversacion.Id)).Should().Be(0);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor())
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
