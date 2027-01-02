using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Trabajadores.Commands.EliminarTrabajador;
using CaeManager.Application.Common;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Asignaciones;

/// <summary>
/// El cierre de asignaciones al borrar un Centro o un Trabajador,
/// <b>contra PostgreSQL de verdad</b>.
///
/// <para>
/// Los tests de Application prueban que el handler llama al cierre, pero lo
/// hacen contra un repositorio falso que <b>reimplementa</b> el filtro: si el
/// LINQ real perdiera el <c>FechaBaja == null</c> o filtrase por el centro
/// equivocado, aquéllos seguirían verdes. Esa propiedad —la consulta y la
/// persistencia— solo la puede demostrar esta capa (CLAUDE.md §4: ninguna
/// capa presta evidencia a otra).
/// </para>
/// </summary>
public class CierreDeAsignacionesAlEliminarTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    private Guid _centroId;
    private Guid _otroCentroId;
    private Guid _trabajadorId;
    private Guid _otroTrabajadorId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Titular del Cierre S.A.", "B12345674", false, null, null);
        var empresa = new Empresa("Contratas del Cierre S.L.", "B87654323");
        contexto.Empresas.AddRange(cliente, empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro que se borra");
        var otroCentro = new Centro(cliente.Id, empresa.Id, "Centro que sigue vivo");
        contexto.Centros.AddRange(centro, otroCentro);

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "77189989B");
        var otroTrabajador = Trabajador.DeEmpresa(empresa.Id, "Luis", "Pérez", "12345678Z");
        contexto.Trabajadores.AddRange(trabajador, otroTrabajador);
        await contexto.SaveChangesAsync();

        _centroId = centro.Id;
        _otroCentroId = otroCentro.Id;
        _trabajadorId = trabajador.Id;
        _otroTrabajadorId = otroTrabajador.Id;

        contexto.Asignaciones.AddRange(
            new Asignacion(_trabajadorId, _centroId, new DateOnly(2026, 1, 15)),
            new Asignacion(_otroTrabajadorId, _centroId, new DateOnly(2026, 1, 15)),
            new Asignacion(_trabajadorId, _otroCentroId, new DateOnly(2026, 1, 15)));
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Borrar_el_centro_deja_sus_asignaciones_cerradas_en_la_base()
    {
        await using (var contexto = CrearContexto())
        {
            var handler = new EliminarCentroCommandHandler(
                new CentroRepository(contexto), new AsignacionRepository(contexto),
                new AlcanceDatosServiceFalso(), contexto, new CurrentUserServiceFalso(Guid.NewGuid()),
                new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte());

            var resultado = await handler.Handle(
                new EliminarCentroCommand(_centroId), CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        // Contexto nuevo: se lee lo que quedó escrito, no el ChangeTracker.
        await using var verificacion = CrearContexto();

        var activasDelCentroBorrado = await verificacion.Asignaciones
            .Where(a => a.CentroId == _centroId && a.FechaBaja == null)
            .CountAsync();
        activasDelCentroBorrado.Should().Be(0, "el centro ya no existe y nadie puede seguir asignado a él");

        var activasDelOtroCentro = await verificacion.Asignaciones
            .Where(a => a.CentroId == _otroCentroId && a.FechaBaja == null)
            .CountAsync();
        activasDelOtroCentro.Should().Be(1, "el borrado de un centro no toca las asignaciones de otro");
    }

    [Fact]
    public async Task Borrar_el_trabajador_deja_sus_asignaciones_cerradas_en_la_base()
    {
        await using (var contexto = CrearContexto())
        {
            var handler = new EliminarTrabajadorCommandHandler(
                new TrabajadorRepository(contexto), new AsignacionRepository(contexto), new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepository(contexto)),
                new AlcanceDatosServiceFalso(), contexto, new CurrentUserServiceFalso(Guid.NewGuid()),
                new TransaccionDeComando(contexto), new CandadoTrabajador(contexto));

            var resultado = await handler.Handle(
                new EliminarTrabajadorCommand(_trabajadorId), CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();

        var activasDelBorrado = await verificacion.Asignaciones
            .Where(a => a.TrabajadorId == _trabajadorId && a.FechaBaja == null)
            .CountAsync();
        activasDelBorrado.Should().Be(0, "sus dos asignaciones, en centros distintos, se cierran las dos");

        var activasDelOtro = await verificacion.Asignaciones
            .Where(a => a.TrabajadorId == _otroTrabajadorId && a.FechaBaja == null)
            .CountAsync();
        activasDelOtro.Should().Be(1, "el borrado de un trabajador no toca las asignaciones de otro");
    }

    [Fact]
    public async Task Borrar_el_trabajador_le_da_de_baja_como_tecnico_en_todos_sus_proyectos()
    {
        using var reloj = RelojDePrueba.FijarDia();
        await using (var contexto = CrearContexto())
        {
            var clienteId = await contexto.Centros.Where(c => c.Id == _centroId).Select(c => c.ClienteId).SingleAsync();
            var alta = DiaDeNegocio.Hoy().AddDays(-5);
            foreach (var nombre in new[] { "Obra de la nave", "Obra del muelle" })
            {
                var proyecto = Proyecto.Crear(clienteId, _centroId, nombre, alta, null, null);
                contexto.Proyectos.Add(proyecto);
                contexto.ProyectosTecnicos.AddRange(
                    TecnicoConBaja(proyecto.Id, _trabajadorId, alta, nombre == "Obra del muelle" ? DiaDeNegocio.Hoy().AddDays(60) : null), new ProyectoTecnico(proyecto.Id, _otroTrabajadorId, alta));
            }

            (await contexto.Asignaciones.FirstAsync(a => a.TrabajadorId == _trabajadorId)).DarDeBaja(DiaDeNegocio.Hoy().AddDays(60));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = CrearContexto())
        {
            var resultado = await new EliminarTrabajadorCommandHandler(
                    new TrabajadorRepository(contexto), new AsignacionRepository(contexto), new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepository(contexto)),
                    new AlcanceDatosServiceFalso(), contexto, new CurrentUserServiceFalso(Guid.NewGuid()),
                    new TransaccionDeComando(contexto), new CandadoTrabajador(contexto))
                .Handle(new EliminarTrabajadorCommand(_trabajadorId), CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        var tecnicos = await verificacion.ProyectosTecnicos.AsNoTracking().ToListAsync();
        tecnicos.Where(t => t.TrabajadorId == _trabajadorId).Should().HaveCount(2)
            .And.OnlyContain(t => t.FechaBaja == DiaDeNegocio.Hoy() && t.MotivoBaja == MotivoBajaProyectoTecnico.Desasignado);
        tecnicos.Where(t => t.TrabajadorId == _otroTrabajadorId).Should().HaveCount(2).And.OnlyContain(t => t.FechaBaja == null);
        (await verificacion.Asignaciones.Where(a => a.TrabajadorId == _trabajadorId).ToListAsync())
            .Should().OnlyContain(a => a.FechaBaja == DiaDeNegocio.Hoy(), "también la que tenía una baja futura");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Se_cierra_la_asignacion_que_el_contexto_recordaba_cerrada_y_otra_sesion_reabrio(bool eliminarCentro)
    {
        using var reloj = RelojDePrueba.FijarDia();
        await using (var contexto = CrearContexto())
        {
            (await contexto.Asignaciones.SingleAsync(a => a.TrabajadorId == _trabajadorId && a.CentroId == _centroId)).DarDeBaja(new DateOnly(2026, 2, 1));
            (await contexto.Asignaciones.SingleAsync(a => a.TrabajadorId == _otroTrabajadorId)).DarDeBaja(DiaDeNegocio.Hoy().AddDays(60));
            await contexto.SaveChangesAsync();
        }

        await using (var pantalla = CrearContexto())
        {
            await pantalla.Asignaciones.LoadAsync();
            await using (var otraSesion = CrearContexto())
            {
                (await otraSesion.Asignaciones.SingleAsync(a => a.TrabajadorId == _trabajadorId && a.CentroId == _centroId)).ReactivarAlta();
                await otraSesion.SaveChangesAsync();
            }

            var resultado = eliminarCentro
                ? await new EliminarCentroCommandHandler(
                        new CentroRepository(pantalla), new AsignacionRepository(pantalla),
                        new AlcanceDatosServiceFalso(), pantalla, new CurrentUserServiceFalso(Guid.NewGuid()),
                        new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte())
                    .Handle(new EliminarCentroCommand(_centroId), CancellationToken.None)
                : await new EliminarTrabajadorCommandHandler(
                        new TrabajadorRepository(pantalla), new AsignacionRepository(pantalla), new BajaDeTecnicosDeTrabajador(new ProyectoTecnicoRepository(pantalla)),
                        new AlcanceDatosServiceFalso(), pantalla, new CurrentUserServiceFalso(Guid.NewGuid()),
                        new TransaccionDeComando(pantalla), new CandadoTrabajador(pantalla))
                    .Handle(new EliminarTrabajadorCommand(_trabajadorId), CancellationToken.None);
            resultado.EsExitoso.Should().BeTrue();
        }

        await using var verificacion = CrearContexto();
        var delCentro = await verificacion.Asignaciones.Where(a => a.CentroId == _centroId).ToListAsync();
        delCentro.Single(a => a.TrabajadorId == _trabajadorId).FechaBaja.Should().Be(DiaDeNegocio.Hoy());
        delCentro.Single(a => a.TrabajadorId == _otroTrabajadorId).FechaBaja.Should().Be(
            DiaDeNegocio.Hoy().AddDays(eliminarCentro ? 0 : 60), "la baja futura solo se adelanta al eliminar su Centro");
    }

    private static ProyectoTecnico TecnicoConBaja(Guid proyectoId, Guid trabajadorId, DateOnly alta, DateOnly? baja)
    {
        var tecnico = new ProyectoTecnico(proyectoId, trabajadorId, alta);
        if (baja is { } fecha) tecnico.DarDeBajaPorCierre(fecha, MotivoBajaProyectoTecnico.CierreDelProyecto);
        return tecnico;
    }

    [Fact]
    public async Task La_asignacion_cerrada_conserva_su_historial()
    {
        await using (var contexto = CrearContexto())
        {
            var handler = new EliminarCentroCommandHandler(
                new CentroRepository(contexto), new AsignacionRepository(contexto),
                new AlcanceDatosServiceFalso(), contexto, new CurrentUserServiceFalso(Guid.NewGuid()),
                new SerializacionAltasSinBloqueo(), new InvalidadorAlcanceInerte());

            await handler.Handle(new EliminarCentroCommand(_centroId), CancellationToken.None);
        }

        await using var verificacion = CrearContexto();

        // Cerrar no es borrar: la fila sigue ahí con su fecha de alta, que es
        // lo que Asignacion existe para conservar (ver DarDeBajaAsignacion).
        var cerradas = await verificacion.Asignaciones
            .Where(a => a.CentroId == _centroId)
            .ToListAsync();

        cerradas.Should().HaveCount(2);
        cerradas.Should().OnlyContain(a => a.FechaAlta == new DateOnly(2026, 1, 15));
        cerradas.Should().OnlyContain(a => a.FechaBaja != null);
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
