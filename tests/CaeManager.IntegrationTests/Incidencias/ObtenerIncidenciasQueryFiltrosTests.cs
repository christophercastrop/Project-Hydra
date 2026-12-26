using CaeManager.Application.Incidencias.Queries.ObtenerIncidencias;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Incidencias;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Incidencias;

/// <summary>
/// Filtros Tipo, Gravedad y Centro de ObtenerIncidenciasQuery contra PostgreSQL real: se aplican en SQL dentro de los
/// Centros visibles para quien mira, y el total es el del resultado ya filtrado.
/// </summary>
public class ObtenerIncidenciasQueryFiltrosTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _centroVisible;
    private Guid _centroFuera;
    private Guid _accidenteGrave;
    private Guid _incumplimientoLeve;
    private Guid _accidenteLeve;

    public async Task InitializeAsync()
    {
        await using var c = CrearContexto();
        await c.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Cliente Filtros S.L.", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa Filtros S.L.", "B87654323");
        c.Empresas.AddRange(cliente, empresa);
        await c.SaveChangesAsync();

        var visible = new Centro(cliente.Id, empresa.Id, "Centro visible");
        var fuera = new Centro(cliente.Id, empresa.Id, "Centro fuera");
        c.Centros.AddRange(visible, fuera);
        await c.SaveChangesAsync();

        Incidencia Nueva(Guid centro, TipoIncidencia tipo, GravedadIncidencia gravedad, int dia) =>
            new(centro, null, tipo, gravedad, new DateOnly(2026, 9, dia), "Descripción");

        var accidenteGrave = Nueva(visible.Id, TipoIncidencia.Accidente, GravedadIncidencia.Grave, 3);
        var incumplimientoLeve = Nueva(visible.Id, TipoIncidencia.Incumplimiento, GravedadIncidencia.Leve, 2);
        var accidenteLeve = Nueva(visible.Id, TipoIncidencia.Accidente, GravedadIncidencia.Leve, 1);
        // Mismo tipo y gravedad que la primera, en un Centro que quien mira no ve.
        var accidenteGraveFuera = Nueva(fuera.Id, TipoIncidencia.Accidente, GravedadIncidencia.Grave, 4);
        c.Incidencias.AddRange(accidenteGrave, incumplimientoLeve, accidenteLeve, accidenteGraveFuera);
        await c.SaveChangesAsync();

        (_centroVisible, _centroFuera) = (visible.Id, fuera.Id);
        (_accidenteGrave, _incumplimientoLeve, _accidenteLeve) = (accidenteGrave.Id, incumplimientoLeve.Id, accidenteLeve.Id);
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private async Task<(List<Guid> Ids, int Total)> LeerAsync(
        TipoIncidencia? tipo = null, GravedadIncidencia? gravedad = null, Guid? centroId = null)
    {
        await using var lectura = CrearContexto();
        var alcance = new AlcanceDatosServiceFalso(centroIds: [_centroVisible]);
        var r = await new ObtenerIncidenciasQueryHandler(lectura, lectura, lectura, alcance, new TenantActualAmbiental { TenantId = _tenant })
            .Handle(new ObtenerIncidenciasQuery(null, SoloSinResolver: false, Tipo: tipo, Gravedad: gravedad, CentroId: centroId),
                CancellationToken.None);
        return (r.Elementos.Select(i => i.Id).ToList(), r.TotalElementos);
    }

    [Fact]
    public async Task Tipo_filtra_dentro_del_alcance()
    {
        var r = await LeerAsync(tipo: TipoIncidencia.Accidente);

        r.Ids.Should().Equal(_accidenteGrave, _accidenteLeve);
        r.Total.Should().Be(2);
    }

    [Fact]
    public async Task Gravedad_filtra_dentro_del_alcance()
    {
        var r = await LeerAsync(gravedad: GravedadIncidencia.Leve);

        r.Ids.Should().Equal(_incumplimientoLeve, _accidenteLeve);
        r.Total.Should().Be(2);
    }

    [Fact]
    public async Task Los_filtros_se_combinan()
    {
        var r = await LeerAsync(TipoIncidencia.Accidente, GravedadIncidencia.Grave, _centroVisible);

        r.Ids.Should().Equal(_accidenteGrave);
        r.Total.Should().Be(1);
    }

    [Fact]
    public async Task Pedir_un_Centro_fuera_del_alcance_no_devuelve_nada()
    {
        var r = await LeerAsync(centroId: _centroFuera);

        r.Ids.Should().BeEmpty();
        r.Total.Should().Be(0);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
