using CaeManager.Application.Centros.Commands.MarcarCanalGestionPrincipal;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Centros;

public class MarcarCanalGestionPrincipalTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenant = new() { TenantId = Guid.NewGuid() };

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private CaeManagerDbContext CrearContexto(PerdidaDeRespuestaDelCommit? perdida = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null) npgsql.EnableRetryOnFailure();
            });
        // Como en la aplicación: la auditoría va delante del sellado, que pone su Tenant.
        if (perdida is not null)
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(Guid.NewGuid()))));
        opciones.AddInterceptors(new TenantSelladoInterceptor(_tenant));
        if (perdida is not null)
            opciones.AddInterceptors(perdida);
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), _tenant);
    }

    [Fact]
    public async Task El_centro_puede_alternar_su_acceso_principal_en_ambos_sentidos()
    {
        var (centroId, canales) = await SembrarAccesosAsync("Acceso A", "Acceso B");

        foreach (var elegido in new[] { canales[1], canales[0] })
        {
            await using var contexto = CrearContexto();
            var resultado = await MarcarAsync(contexto, elegido);

            resultado.EsExitoso.Should().BeTrue();
            (await PrincipalesAsync(centroId)).Should().Equal(elegido);
        }
    }

    /// <summary>
    /// PostgreSQL confirma el cambio al segundo acceso y la respuesta no llega. Antes de que se repita, otra persona elige el
    /// tercero: el reintento reconoce lo ya confirmado y no deshace esa elección.
    /// </summary>
    [Fact]
    public async Task Si_se_pierde_la_respuesta_del_COMMIT_no_se_deshace_lo_que_otra_persona_eligio_despues()
    {
        var (centroId, canales) = await SembrarAccesosAsync("Acceso A", "Acceso B", "Acceso C");
        IReadOnlyList<Guid> confirmados = [];
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            confirmados = await PrincipalesAsync(centroId);
            await using var otra = CrearContexto();
            (await MarcarAsync(otra, canales[2])).EsExitoso.Should().BeTrue();
        });
        await using var contexto = CrearContexto(perdida);

        var resultado = await MarcarAsync(contexto, canales[1]);

        confirmados.Should().Equal([canales[1]], "control: el primer cambio se confirmó");
        perdida.IntercaladaTerminada.Should().BeTrue("control: la otra elección terminó antes de perder la respuesta");
        perdida.IntentosDeConfirmacion.Should().Be(1, "lo confirmado no se repite");
        resultado.EsExitoso.Should().BeTrue();
        (await PrincipalesAsync(centroId)).Should().Equal(canales[2]);
    }

    private static Task<Result> MarcarAsync(CaeManagerDbContext contexto, Guid canalId) =>
        new MarcarCanalGestionPrincipalCommandHandler(
                new CanalGestionDocumentalRepository(contexto), new AlcanceDatosServiceFalso(), contexto,
                new TransaccionDeComando(contexto))
            .Handle(new MarcarCanalGestionPrincipalCommand(canalId), default);

    private async Task<IReadOnlyList<Guid>> PrincipalesAsync(Guid centroId)
    {
        await using var lectura = CrearContexto();
        return await lectura.CanalesGestionDocumental
            .Where(c => c.CentroId == centroId && c.EsPrincipal).Select(c => c.Id).ToListAsync();
    }

    /// <summary>Un Centro con esos accesos, en orden de Id; el primero es el principal.</summary>
    private async Task<(Guid CentroId, Guid[] CanalIds)> SembrarAccesosAsync(params string[] propositos)
    {
        await using var siembra = CrearContexto();
        var titular = Empresa.CrearComoCliente("Empresa titular de prueba", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa de prueba", "B87654323");
        siembra.Empresas.AddRange(titular, empresa);
        await siembra.SaveChangesAsync();
        var centro = new Centro(titular.Id, empresa.Id, "Planta de prueba");
        siembra.Centros.Add(centro);
        await siembra.SaveChangesAsync();
        var canales = propositos
            .Select((p, i) => CanalGestionDocumental.PorEmail(centro.Id, p, $"acceso{i}@example.test", null))
            .OrderBy(c => c.Id).ToArray();
        canales[0].MarcarComoPrincipal();
        siembra.CanalesGestionDocumental.AddRange(canales);
        await siembra.SaveChangesAsync();
        return (centro.Id, canales.Select(c => c.Id).ToArray());
    }
}
