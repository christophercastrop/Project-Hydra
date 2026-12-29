using CaeManager.Application.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Outbound.FileStorage;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.IntegrationTests.Archivos;

public class ReparacionAdjuntosTemporalesPostgresTests
{
    [Fact]
    public async Task La_reparacion_guarda_las_referencias_de_cada_Tenant_propietario_en_su_propio_ambito()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        var raiz = Directory.CreateTempSubdirectory("cae-adjuntos-");
        try
        {
            var a = await SembrarAsync(arnes.Servicios, raiz.FullName, "contenido A");
            var b = await SembrarAsync(arnes.Servicios, raiz.FullName, "contenido B");
            var previo = Guid.NewGuid();
            using (AmbitoTenantExplicito.Establecer(previo))
            {
                await using var scope = arnes.Servicios.CreateAsyncScope();
                var fabrica = scope.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>();
                await using var db = fabrica.Crear(reintentar: false);
                var ambitos = new List<Guid?>();
                db.SavingChanges += (_, _) => ambitos.Add(AmbitoTenantExplicito.TenantIdActual);

                var reparacion = new ReparacionAdjuntosTemporales(db, [new ReferenciasArchivoOutbound()]);
                var cambios = await reparacion.EjecutarAsync(raiz.FullName, aplicar: true);

                ambitos.Should().BeEquivalentTo(new Guid?[] { a.TenantId, b.TenantId });
                cambios.Select(c => (c.RutaAnterior, c.RutaNueva)).Should().BeEquivalentTo(
                    new[] { (a.Temporal, a.Definitiva), (b.Temporal, b.Definitiva) });
            }

            await ComprobarAsync(arnes.Servicios, raiz.FullName, a);
            await ComprobarAsync(arnes.Servicios, raiz.FullName, b);
        }
        finally
        {
            raiz.Delete(recursive: true);
        }
    }

    private sealed record Grupo(Guid TenantId, Guid[] Compartidos, Guid Estable, string Contenido,
        string Temporal, string Definitiva, string OtraRuta);

    private static async Task<Grupo> SembrarAsync(IServiceProvider servicios, string raiz, string contenido)
    {
        var tenant = Guid.NewGuid();
        using var ambito = AmbitoTenantExplicito.Establecer(tenant);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var conversacion = new Conversacion("Adjuntos de prueba");
        db.Conversaciones.Add(conversacion);
        await db.SaveChangesAsync();
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
            "prueba@example.test", "Adjuntos");
        await db.SaveChangesAsync();

        var definitiva = $"{tenant:N}/adjunto.pdf";
        var temporal = $"{definitiva}.tmp-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var otraRuta = $"{tenant:N}/otro.pdf";
        AdjuntoMensaje Adjunto(string ruta) => new(mensaje.Id, "adjunto.pdf", "application/pdf", 10, ruta);
        var primero = Adjunto(temporal);
        var segundo = Adjunto(temporal);
        var estable = Adjunto(otraRuta);
        db.AdjuntosMensaje.AddRange(primero, segundo, estable);
        await db.SaveChangesAsync();

        Directory.CreateDirectory(Path.Combine(raiz, tenant.ToString("N")));
        await File.WriteAllTextAsync(Path.Combine(raiz, temporal), contenido);
        await File.WriteAllTextAsync(Path.Combine(raiz, otraRuta), "estable " + contenido);
        return new(tenant, [primero.Id, segundo.Id], estable.Id, contenido, temporal, definitiva, otraRuta);
    }

    private static async Task ComprobarAsync(IServiceProvider servicios, string raiz, Grupo grupo)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(grupo.TenantId);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var referencias = await db.AdjuntosMensaje.AsNoTracking().ToListAsync();
        referencias.Should().HaveCount(3).And.OnlyContain(a => a.TenantId == grupo.TenantId);
        referencias.Where(a => a.ArchivoUrl == grupo.Definitiva).Select(a => a.Id)
            .Should().BeEquivalentTo(grupo.Compartidos);
        referencias.Single(a => a.Id == grupo.Estable).ArchivoUrl.Should().Be(grupo.OtraRuta);
        File.Exists(Path.Combine(raiz, grupo.Temporal)).Should().BeFalse();
        (await File.ReadAllTextAsync(Path.Combine(raiz, grupo.Definitiva))).Should().Be(grupo.Contenido);
        (await File.ReadAllTextAsync(Path.Combine(raiz, grupo.OtraRuta))).Should().Be("estable " + grupo.Contenido);
    }
}
